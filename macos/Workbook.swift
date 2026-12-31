import Foundation

private let workbookParts = regex(#"^(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:core|app)\.xml|xl/(?:workbook\.xml|styles\.xml|sharedStrings\.xml|calcChain\.xml|_rels/workbook\.xml\.rels|worksheets/sheet[0-9]+\.xml|theme/theme[0-9]+\.xml))$"#)
private let excelEscape = regex(#"(?i)_x[0-9a-f]{4}_"#)
private let externalFormula = regex(#"(?i)\b(?:HYPERLINK|WEBSERVICE|RTD|DDE|STOCKHISTORY|IMAGE)\s*\(|\[[^\]]+\][^!]*!|\|"#)
private let cellRef = regex(#"^[A-Z]{1,3}[1-9][0-9]{0,6}$"#)

private func changeText(_ element: XMLElement, redactor: Redactor, field: String?, verify: Bool) throws {
    let nodes = element.named("t") + element.named("r").flatMap { $0.named("t") }
    let source = nodes.compactMap(\.stringValue).joined()
    let clean = try redactor.process(source, field: field, verify: verify)
    guard clean != source, let first = nodes.first else { return }
    // Keep the rich-text runs and their formatting elements. Changed text takes the first run's style.
    first.stringValue = clean
    for node in nodes.dropFirst() { node.stringValue = "" }
}

private let skippedElements: Set<String> = [
    "extLst", "AlternateContent", "oleObjects", "oleObject", "controls", "legacyDrawing",
    "legacyDrawingHF", "picture", "drawing", "externalReferences", "hyperlink",
    "tableParts", "pivotParts", "dataValidation", "conditionalFormatting"
]

private func remainingMatch(_ value: String, redactor: Redactor) -> Bool {
    excelEscape.firstMatch(in: value, range: NSRange(value.startIndex..., in: value)) != nil
        || redactor.hasMatch(value)
}

private func formulaMustStay(_ element: XMLElement, redactor: Redactor) -> Bool {
    let text = element.stringValue ?? ""
    return externalFormula.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) != nil
        || remainingMatch(text, redactor: redactor)
}

private func sheetCells(_ root: XMLElement) -> [[XMLElement]] {
    root.named("sheetData").flatMap { $0.named("row") }.map { $0.named("c") }
}

private func cellColumn(_ cell: XMLElement) throws -> String {
    guard let reference = cell.attribute("r"),
          cellRef.firstMatch(in: reference, range: NSRange(reference.startIndex..., in: reference)) != nil
    else { throw Problem("Некорректный или отсутствующий адрес ячейки XLSX.") }
    return String(reference.prefix(while: \.isLetter))
}

private func sharedIndex(_ cell: XMLElement, count: Int) throws -> Int {
    guard let value = cell.named("v").first?.stringValue,
          let index = Int(value), index >= 0, index < count
    else { throw Problem("Некорректный индекс общей строки XLSX.") }
    return index
}

func workbook(_ input: URL, redactor: Redactor, header: Bool) throws -> ProcessedFile {
    let package = try OfficePackage(input)
    let parts = package.parts.filter { workbookParts.firstMatch(in: $0, range: NSRange($0.startIndex..., in: $0)) != nil }
    var remaining = 32 * 1024 * 1024
    var documents: [String: XMLDocument] = [:]
    for part in parts {
        let bytes = try package.read(part, limit: min(8 * 1024 * 1024, remaining))
        remaining -= bytes.count
        documents[part] = try packageXML(bytes)
    }
    guard documents["[Content_Types].xml"]?.rootElement()?.localName == "Types",
          documents["_rels/.rels"]?.rootElement()?.localName == "Relationships",
          let book = documents["xl/workbook.xml"]?.rootElement(), book.localName == "workbook",
          let relations = documents["xl/_rels/workbook.xml.rels"]?.rootElement(),
          relations.localName == "Relationships" else {
        throw Problem("Некорректная структура книги XLSX.")
    }
    if let strings = documents["xl/sharedStrings.xml"], strings.rootElement()?.localName != "sst" {
        throw Problem("Некорректная таблица общих строк XLSX.")
    }
    let shared = documents["xl/sharedStrings.xml"]?.rootElement()?.named("si") ?? []
    let declarations = book.named("sheets").flatMap { $0.named("sheet") }
    let links = relations.named("Relationship")
    var sheets: [(number: Int, path: String)] = []
    var linked: Set<String> = []
    var report = WorkbookReport()
    for (index, sheet) in declarations.enumerated() {
        let number = index + 1
        guard let id = relationID(sheet),
              let link = links.first(where: { $0.attribute("Id") == id }),
              let target = link.attribute("Target"), let path = package.resolve(target, relativeTo: "xl/workbook.xml"),
              package.parts.contains(path), linked.insert(path).inserted else {
            throw Problem("Некорректная ссылка на лист XLSX.")
        }
        guard documents[path]?.rootElement()?.localName == "worksheet" else {
            report.add(number, reason: "неподдерживаемый тип листа")
            continue
        }
        sheets.append((number, path))
    }
    guard !declarations.isEmpty else { throw Problem("В книге отсутствуют листы.") }

    let extra = package.parts.filter { !parts.contains($0) }
    if !extra.isEmpty {
        report.add(nil, reason: "оставлены дополнительные части книги (\(extra.count)), включая возможные вложения и данные связей")
    }
    if documents.values.contains(where: { $0.rootElement()?.named("Relationship").contains(where: {
        $0.attribute("TargetMode")?.lowercased() == "external"
    }) == true }) {
        report.add(nil, reason: "внешняя связь в свойствах книги")
    }

    var leftFormula = false
    var sharedFields: [Int: String] = [:]
    var sharedUses: [Int: [(Int, String?)]] = [:]
    for (number, path) in sheets {
        try redactor.control?.check()
        guard let root = documents[path]?.rootElement() else { continue }
        try recordSheetLinks(package, path: path, number: number, root: root, report: &report)
        var headings: [String: String] = [:]
        for (row, cells) in sheetCells(root).enumerated() {
            for cell in cells {
                let reference = cell.attribute("r")
                guard let column = try? cellColumn(cell) else {
                    report.add(number, reason: "ячейка без корректного адреса")
                    continue
                }
                if cell.elements.contains(where: { !["f", "v", "is", "extLst"].contains($0.localName ?? "") }) {
                    report.add(number, ref: reference, reason: "неподдерживаемая ячейка оставлена без изменений")
                    continue
                }
                let type = cell.attribute("t") ?? "n"
                let field = headings[column]
                let sharedID = type == "s" ? try? sharedIndex(cell, count: shared.count) : nil
                if type == "s", sharedID == nil {
                    report.add(number, ref: reference, reason: "неизвестный индекс общей строки")
                    continue
                }
                let container = sharedID.map { shared[$0] } ?? cell.named("is").first
                if row == 0 && header, let container {
                    let heading = stringNodes(container).compactMap(\.stringValue).joined()
                    if Redactor.sensitiveField(heading) { headings[column] = heading }
                }
                if let formula = cell.named("f").first {
                    if field != nil || formulaMustStay(formula, redactor: redactor) {
                        leftFormula = true
                        report.add(number, ref: formula.attribute("ref") ?? reference, reason: "формула оставлена без изменений")
                    } else {
                        for cache in cell.named("v") { cache.detach() }
                    }
                    continue
                }
                if let sharedID {
                    if let field { sharedFields[sharedID] = field }
                    sharedUses[sharedID, default: []].append((number, reference))
                } else if type == "inlineStr", let container {
                    if containsExcelEscape(container) {
                        report.add(number, ref: reference, reason: "специальное кодирование Excel")
                    } else {
                        try changeText(container, redactor: redactor, field: field, verify: false)
                        try changeText(container, redactor: redactor, field: field, verify: true)
                    }
                } else if let value = cell.named("v").first {
                    let raw = value.stringValue ?? ""
                    guard ["n", "str", "b", "e", "d"].contains(type), !hasExcelEscape(raw) else {
                        report.add(number, ref: reference, reason: "неподдерживаемое значение ячейки")
                        continue
                    }
                    let clean = try redactor.process(raw, field: field)
                    if clean != raw {
                        _ = try redactor.process(clean, field: field, verify: true)
                        value.detach()
                        cell.removeAttribute(forName: "t")
                        cell.addAttribute(XMLNode.attribute(withName: "t", stringValue: "inlineStr") as! XMLNode)
                        let prefix = cell.prefix.map { $0.isEmpty ? "" : $0 + ":" } ?? ""
                        let inline = XMLElement(name: prefix + "is")
                        inline.addChild(XMLElement(name: prefix + "t", stringValue: clean))
                        cell.addChild(inline)
                    }
                }
            }
        }
    }
    for (index, item) in shared.enumerated() {
        if containsExcelEscape(item) {
            for (sheet, ref) in sharedUses[index] ?? [] {
                report.add(sheet, ref: ref, reason: "специальное кодирование Excel")
            }
            if sharedUses[index] == nil { report.add(nil, reason: "специальное кодирование в общих строках") }
            continue
        }
        try changeText(item, redactor: redactor, field: sharedFields[index], verify: false)
        try changeText(item, redactor: redactor, field: sharedFields[index], verify: true)
    }
    if !leftFormula, report.lines.isEmpty, let calculation = book.named("calcPr").first {
        calculation.removeAttribute(forName: "fullCalcOnLoad")
        calculation.addAttribute(XMLNode.attribute(withName: "fullCalcOnLoad", stringValue: "1") as! XMLNode)
    }
    var updates: [String: Data] = [:]
    for (part, document) in documents {
        guard let root = document.rootElement() else { throw Problem("В книге есть пустая часть XML.") }
        if part == "docProps/core.xml" || part == "docProps/app.xml" { try cleanOfficeProperties(root, redactor: redactor) }
        if !["[Content_Types].xml", "_rels/.rels", "xl/_rels/workbook.xml.rels"].contains(part) {
            let sheet = sheets.first { $0.path == part }?.number
            scanWorkbookXML(root, sheet: sheet, reference: nil, redactor: redactor, report: &report)
        }
        if document.children?.contains(where: { ($0.kind == .comment || $0.kind == .processingInstruction)
            && remainingMatch($0.stringValue ?? "", redactor: redactor) }) == true {
            report.add(sheets.first { $0.path == part }?.number, reason: "необработанные метаданные XML")
        }
        updates[part] = try officeXMLWithDisplayLabels(document, redactor: redactor)
    }
    return ProcessedFile(data: try package.repack(updates, extension: "xlsx"), unverified: report.lines)
}

private func hasExcelEscape(_ value: String) -> Bool {
    excelEscape.firstMatch(in: value, range: NSRange(value.startIndex..., in: value)) != nil
}

private func stringNodes(_ element: XMLElement) -> [XMLElement] {
    element.named("t") + element.named("r").flatMap { $0.named("t") }
}

func restoreWorkbook(_ input: URL, restorer: LabelRestorer) throws -> Data {
    try restoreOffice(input, extension: "xlsx", mainPart: "xl/workbook.xml", rootName: "workbook",
                      parts: workbookParts, restorer: restorer) { root, part in
        if part == "xl/sharedStrings.xml" {
            for item in root.named("si") { try editOfficeRuns(stringNodes(item), edits: restorer.edits(in:)) }
        } else if root.localName == "worksheet", part.hasPrefix("xl/worksheets/") {
            for row in sheetCells(root) {
                for cell in row where cell.named("f").isEmpty {
                    if let inline = cell.named("is").first, cell.attribute("t") == "inlineStr" {
                        try editOfficeRuns(stringNodes(inline), edits: restorer.edits(in:))
                    } else if cell.attribute("t") == "str", let value = cell.named("v").first {
                        try restoreOfficeValue(value, restorer: restorer)
                    }
                }
            }
        } else if part.hasPrefix("docProps/") {
            for property in root.elements where property.elements.isEmpty {
                try restoreOfficeValue(property, restorer: restorer)
            }
        }
    }
}

private func containsExcelEscape(_ element: XMLElement) -> Bool {
    stringNodes(element).contains { hasExcelEscape($0.stringValue ?? "") }
}

private func scanWorkbookXML(_ node: XMLElement, sheet: Int?, reference: String?, redactor: Redactor,
                             report: inout WorkbookReport) {
    let name = node.localName ?? ""
    let ref = name == "c" || name == "row" ? node.attribute("r") : reference
    let namespace = node.uri ?? ""
    let foreignSheetElement = sheet != nil && !namespace.isEmpty
        && namespace != "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
        && namespace != "http://purl.oclc.org/ooxml/spreadsheetml/main"
    if skippedElements.contains(name) || foreignSheetElement {
        let reason = name == "hyperlink" ? "ссылка оставлена без изменений" : "неподдерживаемый элемент оставлен без изменений"
        if let direct = node.attribute("ref") ?? node.attribute("sqref") ?? ref {
            report.add(sheet, ref: direct, reason: reason)
        } else if !["drawing", "legacyDrawing", "legacyDrawingHF"].contains(name) {
            report.add(sheet, reason: reason)
        }
        return
    }
    if ["f", "definedName", "formula", "formula1", "formula2"].contains(name), formulaMustStay(node, redactor: redactor) {
        report.add(sheet, ref: node.attribute("ref") ?? ref, reason: "формула оставлена без изменений")
        return
    }
    if node.attributes?.contains(where: { remainingMatch($0.stringValue ?? "", redactor: redactor) }) == true
        || node.children?.contains(where: { !($0 is XMLElement) && remainingMatch($0.stringValue ?? "", redactor: redactor) }) == true {
        report.add(sheet, ref: ref, reason: "остаточные данные в неизменяемом элементе")
    }
    for child in node.elements {
        scanWorkbookXML(child, sheet: sheet, reference: ref, redactor: redactor, report: &report)
    }
}

private struct WorkbookReport {
    private var issues: [String: Set<String>] = [:]

    mutating func add(_ sheet: Int?, ref: String? = nil, reason: String) {
        let scope = sheet.map { "лист №\($0)" } ?? "книга"
        let key = "\(scope) — \(reason)"
        if let ref {
            let rowRefs = ref.split(whereSeparator: \.isWhitespace).compactMap { address -> String? in
                let fields = address.split(separator: ":")
                guard (1...2).contains(fields.count) else { return nil }
                let rows = fields.compactMap { cell -> Int? in
                    let plain = cell.replacingOccurrences(of: "$", with: "")
                    guard regexRowRef.firstMatch(in: plain, range: NSRange(plain.startIndex..., in: plain)) != nil,
                          let row = Int(plain.drop(while: \.isLetter)), (1...1_048_576).contains(row) else { return nil }
                    return row
                }
                guard rows.count == fields.count, let first = rows.first, let last = rows.last else { return nil }
                return first == last ? String(first) : "\(first)–\(last)"
            }
            issues[key, default: []].formUnion(rowRefs.isEmpty ? [""] : rowRefs)
        } else {
            issues[key, default: []].insert("")
        }
    }

    var lines: [String] {
        issues.keys.sorted().map { key in
            let values = issues[key, default: []]
            let rows = values.filter { !$0.isEmpty }.sorted { $0.compare($1, options: .numeric) == .orderedAscending }
            let position = rows.isEmpty ? "" : ", строки " + rows.joined(separator: ", ")
            let unknown = values.contains("") ? (rows.isEmpty ? ", без привязки к строке" : "; часть без привязки к строке") : ""
            return key + position + unknown + "."
        }
    }
}

private let regexRowRef = regex(#"^[A-Z]{0,3}[1-9][0-9]{0,6}$"#)

private func recordSheetLinks(_ package: OfficePackage, path: String, number: Int, root: XMLElement,
                              report: inout WorkbookReport) throws {
    let url = URL(fileURLWithPath: "/" + path)
    let relations = String(url.deletingLastPathComponent().path.dropFirst()) + "/_rels/" + url.lastPathComponent + ".rels"
    guard package.parts.contains(relations) else {
        if root.elements.contains(where: { ["drawing", "legacyDrawing", "legacyDrawingHF"].contains($0.localName ?? "") }) {
            report.add(number, reason: "неподдерживаемый объект листа")
        }
        return
    }
    guard let document = try? packageXML(package.read(relations, limit: 512 * 1024)), let relationships = document.rootElement() else {
        report.add(number, reason: "часть связей листа не удалось прочитать")
        return
    }
    let hyperlinks = root.named("hyperlinks").flatMap { $0.named("hyperlink") }
    for relationship in relationships.named("Relationship") {
        let type = relationship.attribute("Type")?.split(separator: "/").last ?? ""
        if type == "hyperlink" {
            let associated = hyperlinks.filter { relationID($0) == relationship.attribute("Id") }
            if associated.isEmpty { report.add(number, reason: "внешняя ссылка оставлена без изменений") }
            for link in associated {
                report.add(number, ref: link.attribute("ref"), reason: "внешняя ссылка оставлена без изменений")
            }
            continue
        }
        if let target = relationship.attribute("Target"), let part = package.resolve(target, relativeTo: path),
           ["comments", "drawing", "table"].contains(type), package.parts.contains(part),
           let xml = try? packageXML(package.read(part, limit: 2 * 1024 * 1024)), let object = xml.rootElement() {
            switch type {
            case "comments":
                let comments = object.named("commentList").flatMap { $0.named("comment") }
                if comments.isEmpty { report.add(number, reason: "комментарии оставлены без изменений") }
                for comment in comments {
                    report.add(number, ref: comment.attribute("ref"), reason: "комментарий оставлен без изменений")
                }
            case "drawing":
                if object.elements.isEmpty { report.add(number, reason: "вложенный рисунок или объект оставлен без изменений") }
                for anchor in object.elements {
                    let first = anchor.named("from").first?.named("row").first?.stringValue.flatMap(Int.init)
                    let last = anchor.named("to").first?.named("row").first?.stringValue.flatMap(Int.init)
                    let ref = first.flatMap { start -> String? in
                        let end = last ?? start
                        guard (0..<1_048_576).contains(start), (0..<1_048_576).contains(end) else { return nil }
                        return "\(start + 1):\(end + 1)"
                    }
                    report.add(number, ref: ref, reason: "вложенный рисунок или объект оставлен без изменений")
                }
            default:
                report.add(number, ref: object.attribute("ref"), reason: "дополнительные свойства таблицы оставлены без изменений")
            }
        } else {
            report.add(number, reason: "неподдерживаемая связь или вложение оставлены без изменений")
        }
    }
}

import Foundation

private let wordPart = regex(#"^(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:core|app|custom)\.xml|word/(?:document|styles|stylesWithEffects|settings|webSettings|numbering|fontTable|footnotes|endnotes|comments|header[0-9]+|footer[0-9]+|theme/theme[0-9]+)\.xml|word/_rels/[A-Za-z0-9]+\.xml\.rels)$"#)

private let wordTextNames: Set<String> = ["t", "delText"]

func word(_ input: URL, legacy: Bool, redactor: Redactor) throws -> ProcessedFile {
    if legacy {
        let directory = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: directory) }
        let converted = directory.appendingPathComponent("converted.docx")
        let bytes = try localCommand("textutil", ["-convert", "docx", "-noload", "-nostore", "-strip", "-stdout", "--", input.path],
                                     limit: 16 * 1024 * 1024)
        try bytes.write(to: converted)
        var result = try word(converted, legacy: false, redactor: redactor)
        result.notes.append("Исходный DOC преобразован в DOCX. Вёрстка и возможности старого формата могут отличаться.")
        return result
    }

    let package = try OfficePackage(input)
    guard package.parts.contains("word/document.xml"), package.parts.contains("[Content_Types].xml"),
          package.parts.contains("_rels/.rels") else {
        throw Problem("В архиве отсутствуют обязательные части Word.")
    }
    let removed = Set(package.parts.filter {
        $0.hasPrefix("customXml/") || $0.hasPrefix("docProps/thumbnail")
            || ["docProps/custom.xml", "docProps/meta.xml"].contains($0)
    })
    var remaining = 32 * 1024 * 1024
    var updates: [String: Data] = [:]
    var issues: Set<String> = []
    var replacedLinks = 0
    for part in package.parts where !removed.contains(part) {
        try redactor.control?.check()
        if part.hasPrefix("word/media/") {
            issues.insert("Рисунки оставлены без изменений. Текст внутри рисунков не проверен.")
            continue
        }
        guard wordPart.firstMatch(in: part, range: NSRange(part.startIndex..., in: part)) != nil else {
            throw Problem("Word содержит вложение или неподдерживаемую часть.")
        }
        let original = try package.read(part, limit: min(8 * 1024 * 1024, remaining))
        remaining -= original.count
        let document = try packageXML(original)
        guard let root = document.rootElement(), part != "word/document.xml" || root.localName == "document" else {
            throw Problem("Некорректная структура документа Word.")
        }
        if part.hasSuffix(".rels") {
            let sourcePart = part == "_rels/.rels" ? "" : "word/" + part.dropFirst("word/_rels/".count).dropLast(".rels".count)
            for link in root.named("Relationship") {
                if link.attribute("TargetMode")?.lowercased() == "external" {
                    guard link.attribute("Type")?.hasSuffix("/hyperlink") == true else {
                        throw Problem("Word содержит внешний шаблон или другой внешний ресурс.")
                    }
                    link.attribute(forName: "Target")?.stringValue = "https://example.invalid/"
                    replacedLinks += 1
                } else if let target = link.attribute("Target"), let resolved = package.resolve(target, relativeTo: sourcePart),
                          removed.contains(resolved) {
                    link.detach()
                }
            }
        } else if part.hasPrefix("docProps/") {
            try cleanOfficeProperties(root, redactor: redactor)
            for property in root.elements where redactor.hasMatch(property.stringValue ?? "") {
                property.stringValue = try redactor.process(property.stringValue ?? "")
            }
        } else if part == "[Content_Types].xml" {
            for item in root.named("Override") {
                if let target = item.attribute("PartName"), let path = package.resolve(target, relativeTo: ""), removed.contains(path) {
                    item.detach()
                }
            }
        } else {
            try cleanWordElement(root, redactor: redactor, issues: &issues)
        }
        updates[part] = try officeXMLWithDisplayLabels(document, redactor: redactor)
    }
    var notes = replacedLinks > 0 ? ["Внешние адреса Word заменены безопасным адресом (\(replacedLinks))."] : []
    if !removed.isEmpty { notes.append("Миниатюры, пользовательские свойства и дополнительные данные Word удалены, если они были в исходнике.") }
    return ProcessedFile(data: try package.repack(updates, removing: removed, extension: "docx"), unverified: issues.sorted(), notes: notes)
}

private func cleanWordElement(_ root: XMLElement, redactor: Redactor, issues: inout Set<String>) throws {
    let paragraph = root.localName == "p"
    if paragraph {
        var groups: [[XMLElement]] = [[]]
        collectWordRuns(root, groups: &groups)
        for group in groups where !group.isEmpty {
            try cleanWordRuns(group, redactor: redactor)
        }
    }
    try scanWordElement(root, insideParagraph: paragraph, redactor: redactor, issues: &issues)
}

private func collectWordRuns(_ parent: XMLElement, groups: inout [[XMLElement]]) {
    for element in parent.elements {
        let name = element.localName ?? ""
        if wordTextNames.contains(name) {
            groups[groups.count - 1].append(element)
        } else if ["br", "cr", "tab", "fldChar", "instrText", "p", "drawing", "pict", "object"].contains(name) {
            groups.append([])
        } else {
            collectWordRuns(element, groups: &groups)
        }
    }
}

private func cleanWordRuns(_ elements: [XMLElement], redactor: Redactor) throws {
    try editOfficeRuns(elements, edits: { redactor.edits(in: $0) },
                       verify: { _ = try redactor.process($0, verify: true) })
}

func editOfficeRuns(_ elements: [XMLElement], edits: (String) throws -> [(NSRange, String)],
                    verify: (String) throws -> Void = { _ in }) throws {
    let values = elements.map { $0.stringValue ?? "" }
    let source = values.joined()
    let changes = try edits(source)
    guard !changes.isEmpty else { return }
    let buffers = values.map(NSMutableString.init(string:))
    var offset = 0
    var ranges: [NSRange] = []
    for buffer in buffers {
        ranges.append(NSRange(location: offset, length: buffer.length))
        offset += buffer.length
    }
    var lastRun = ranges.count - 1
    for (range, replacement) in changes.reversed() {
        while lastRun > 0, ranges[lastRun].location >= NSMaxRange(range) { lastRun -= 1 }
        var run = lastRun
        while run >= 0, NSMaxRange(ranges[run]) > range.location {
            let intersection = NSIntersectionRange(ranges[run], range)
            if intersection.length > 0 {
                let local = NSRange(location: intersection.location - ranges[run].location, length: intersection.length)
                buffers[run].replaceCharacters(in: local, with: intersection.location == range.location ? replacement : "")
            }
            run -= 1
        }
    }
    let verified = buffers.map { $0 as String }.joined()
    try verify(verified)
    for (index, element) in elements.enumerated() where (buffers[index] as String) != values[index] {
        let value = buffers[index] as String
        element.stringValue = value
        if value.first?.isWhitespace == true || value.last?.isWhitespace == true {
            element.removeAttribute(forName: "xml:space")
            element.addAttribute(XMLNode.attribute(withName: "xml:space", stringValue: "preserve") as! XMLNode)
        }
    }
}

func restoreWord(_ input: URL, restorer: LabelRestorer) throws -> Data {
    try restoreOffice(input, extension: "docx", mainPart: "word/document.xml", rootName: "document",
                      parts: wordPart, restorer: restorer) { root, part in
        if part.hasPrefix("docProps/") {
            for property in root.elements where property.elements.isEmpty {
                try restoreOfficeValue(property, restorer: restorer)
            }
        } else if part.hasPrefix("word/"), !part.hasSuffix(".rels") {
            func walk(_ element: XMLElement, insideParagraph: Bool) throws {
                let name = element.localName ?? ""
                if name == "p" {
                    var groups: [[XMLElement]] = [[]]
                    collectWordRuns(element, groups: &groups)
                    for group in groups { try editOfficeRuns(group, edits: restorer.edits(in:)) }
                } else if !insideParagraph && wordTextNames.contains(name) {
                    try restoreOfficeValue(element, restorer: restorer)
                }
                for attribute in element.attributes ?? [] where ["author", "initials", "descr", "title", "tooltip"].contains(attribute.localName ?? "") {
                    try restoreOfficeValue(attribute, restorer: restorer)
                }
                if !wordTextNames.contains(name) && name != "instrText" && name != "delInstrText" {
                    for node in element.children ?? [] where node.kind == .text {
                        try restoreOfficeValue(node, restorer: restorer)
                    }
                }
                for child in element.elements { try walk(child, insideParagraph: insideParagraph || name == "p") }
            }
            try walk(root, insideParagraph: false)
        }
    }
}

private func scanWordElement(_ root: XMLElement, insideParagraph: Bool, redactor: Redactor,
                             issues: inout Set<String>) throws {
    let name = root.localName ?? ""
    if ["object", "altChunk", "control", "subDoc"].contains(name) {
        throw Problem("Word содержит неподдерживаемый встроенный объект.")
    }
    if name == "dataBinding" {
        // Keep the already redacted displayed value. The backing custom XML is omitted.
        root.detach()
        return
    }
    if name == "drawing" || name == "pict" {
        issues.insert("Графические элементы Word требуют ручной проверки.")
    }
    if wordTextNames.contains(name) {
        if !insideParagraph { try cleanWordRuns([root], redactor: redactor) }
    } else if name == "instrText" || name == "delInstrText" {
        if redactor.hasMatch(root.stringValue ?? "") {
            issues.insert("Поле Word с совпадением оставлено без изменений.")
        }
    } else {
        for node in root.children ?? [] where !(node is XMLElement) {
            if let value = node.stringValue, redactor.hasMatch(value) {
                if node.kind == .text {
                    node.stringValue = try redactor.process(value)
                    _ = try redactor.process(node.stringValue ?? "", verify: true)
                } else {
                    issues.insert("Метаданные XML с совпадением оставлены без изменений.")
                }
            }
        }
    }
    for attr in root.attributes ?? [] {
        guard let value = attr.stringValue else { continue }
        if name == "compatSetting", attr.localName == "uri", value == "http://schemas.microsoft.com/office/word" { continue }
        let field = ["author", "initials"].contains(attr.localName ?? "") ? "organization" : nil
        if field != nil || ["descr", "title", "tooltip"].contains(attr.localName ?? "") {
            attr.stringValue = try redactor.process(value, field: field)
            _ = try redactor.process(attr.stringValue ?? "", field: field, verify: true)
        } else if redactor.hasMatch(value) {
            issues.insert("Атрибут Word с совпадением оставлен без изменений.")
        }
    }
    for child in root.elements {
        if child.localName == "p" {
            try cleanWordElement(child, redactor: redactor, issues: &issues)
        } else {
            try scanWordElement(child, insideParagraph: insideParagraph, redactor: redactor, issues: &issues)
        }
    }
}

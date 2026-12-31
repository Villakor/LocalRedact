import Foundation

let maxInputBytes = 16 * 1024 * 1024

struct TextRedaction: Sendable {
    let text: String
    let count: Int
}

func redactPastedText(_ input: String, literals: [String]) throws -> TextRedaction {
    guard input.utf8.count <= maxInputBytes else { throw Problem("Размер текста превышает 16 МиБ.") }
    let redactor = try Redactor(literals: literals)
    redactor.entityContext = entityContext(in: [input])
    let output = try plain(input, redactor: redactor, verify: false)
    _ = try plain(output, redactor: redactor, verify: true)
    return TextRedaction(text: redactor.displayLabels(in: output), count: redactor.counts.values.reduce(0, +))
}

private let jsonTokens = regex(#""(?:[^"\\\x00-\x1f]|\\.)*"|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?|true|false|null|[{}\[\]:,]"#)

func restoreJSON(_ input: String, restorer: LabelRestorer) throws -> String {
    do { _ = try JSONSerialization.jsonObject(with: Data(input.utf8), options: [.fragmentsAllowed]) }
    catch { throw Problem("Некорректный или слишком глубоко вложенный JSON.") }
    let source = input as NSString
    let output = NSMutableString(string: input)
    let tokens = jsonTokens.matches(in: input, range: NSRange(location: 0, length: source.length))
    for (index, token) in tokens.enumerated().reversed() {
        let raw = source.substring(with: token.range)
        guard raw.hasPrefix("\""),
              index + 1 == tokens.count || source.substring(with: tokens[index + 1].range) != ":" else { continue }
        let value = try JSONDecoder().decode(String.self, from: Data(raw.utf8))
        let restored = try restorer.text(value)
        if restored != value {
            output.replaceCharacters(in: token.range, with: String(decoding: try JSONEncoder().encode(restored), as: UTF8.self))
        }
    }
    return output as String
}

func json(_ input: String, redactor: Redactor, verify: Bool) throws -> String {
    do { _ = try JSONSerialization.jsonObject(with: Data(input.utf8), options: [.fragmentsAllowed]) }
    catch { throw Problem("Некорректный или слишком глубоко вложенный JSON.") }

    let source = input as NSString
    let output = NSMutableString()
    let tokens = jsonTokens.matches(in: input, range: NSRange(location: 0, length: source.length))
    var cursor = 0
    var field: String?
    for (index, token) in tokens.enumerated() {
        let raw = source.substring(with: token.range)
        output.append(source.substring(with: NSRange(location: cursor, length: token.range.location - cursor)))
        cursor = NSMaxRange(token.range)
        if raw.hasPrefix("\"") {
            let value = try JSONDecoder().decode(String.self, from: Data(raw.utf8))
            let isKey = index + 1 < tokens.count && source.substring(with: tokens[index + 1].range) == ":"
            if isKey {
                do { _ = try redactor.process(value, verify: true) }
                catch { throw Problem("В ключе JSON обнаружены конфиденциальные данные.") }
                field = value
                output.append(raw)
            } else {
                let clean = try redactor.process(value, field: field, verify: verify)
                output.append(clean == value ? raw : String(decoding: try JSONEncoder().encode(clean), as: UTF8.self))
                field = nil
            }
        } else if raw == ":" {
            output.append(raw)
        } else if raw == "[" || raw == "{" {
            if let field, Redactor.sensitiveField(field) {
                throw Problem("В конфиденциальном поле JSON обнаружен массив или объект.")
            }
            field = nil
            output.append(raw)
        } else {
            if raw != "null", let field, Redactor.sensitiveField(field) {
                let clean = try redactor.process(raw, field: field, verify: verify)
                output.append(String(decoding: try JSONEncoder().encode(clean), as: UTF8.self))
            } else {
                if raw.first?.isNumber == true || raw.hasPrefix("-") {
                    let clean = try redactor.process(raw, verify: verify)
                    output.append(clean == raw ? raw : String(decoding: try JSONEncoder().encode(clean), as: UTF8.self))
                } else {
                    output.append(raw)
                }
            }
            field = nil
        }
    }
    output.append(source.substring(from: cursor))
    return output as String
}

enum CSVDelimiter: String, CaseIterable, Identifiable {
    case comma = ",", semicolon = ";", tab = "\t"
    var id: String { rawValue }
    var title: String {
        switch self {
        case .comma: return "Запятая"
        case .semicolon: return "Точка с запятой"
        case .tab: return "Табуляция"
        }
    }
}

func forEachCSVField(in input: String, delimiter: CSVDelimiter,
                     _ visit: (Int, Int, String, String, String) throws -> Void) throws {
    let separator = NSRegularExpression.escapedPattern(for: delimiter.rawValue)
    let pattern = regex("(\"(?:[^\"\\r\\n]|\\r|\\n|\"\")*\"|[^\"\\r\\n" + separator + "]*)(\\r\\n|[\\r\\n" + separator + "]|$)")
    let source = input as NSString
    var cursor = 0
    var row = 0
    var column = 0
    var trailingField = false
    while cursor < source.length || trailingField {
        guard let match = pattern.firstMatch(in: input, options: [.anchored, .withoutAnchoringBounds],
                                             range: NSRange(location: cursor, length: source.length - cursor))
        else { throw Problem("Некорректное экранирование CSV или выбран неверный разделитель.") }
        let raw = source.substring(with: match.range(at: 1))
        let suffix = source.substring(with: match.range(at: 2))
        let quoted = raw.hasPrefix("\"")
        let value = quoted ? String(raw.dropFirst().dropLast()).replacingOccurrences(of: "\"\"", with: "\"") : raw
        try visit(row, column, raw, value, suffix)
        cursor = NSMaxRange(match.range)
        trailingField = suffix == delimiter.rawValue
        if trailingField {
            column += 1
        } else {
            row += 1
            column = 0
        }
    }
}

func csv(_ input: String, delimiter: CSVDelimiter, header: Bool, redactor: Redactor, verify: Bool) throws -> String {
    let output = NSMutableString()
    var headings: [String] = []
    try forEachCSVField(in: input, delimiter: delimiter) { row, column, raw, value, suffix in
        if row == 0 && header {
            headings.append(value)
            do { _ = try redactor.process(value, verify: true) }
            catch { throw Problem("В заголовке CSV обнаружены конфиденциальные данные.") }
            output.append(raw)
        } else {
            let field = column < headings.count ? headings[column] : nil
            let clean = try redactor.process(value, field: field, verify: verify)
            output.append(csvField(raw, original: value, updated: clean, delimiter: delimiter))
        }
        output.append(suffix)
    }
    return output as String
}

func restoreCSV(_ input: String, delimiter: CSVDelimiter, restorer: LabelRestorer) throws -> String {
    let output = NSMutableString()
    try forEachCSVField(in: input, delimiter: delimiter) { _, _, raw, value, suffix in
        let restored = try restorer.text(value)
        output.append(csvField(raw, original: value, updated: restored, delimiter: delimiter))
        output.append(suffix)
    }
    return output as String
}

func csvField(_ raw: String, original: String, updated: String, delimiter: CSVDelimiter) -> String {
    guard updated != original else { return raw }
    if raw.hasPrefix("\"") || updated.contains(delimiter.rawValue) || updated.contains("\"") || updated.contains(where: \.isNewline) {
        return "\"" + updated.replacingOccurrences(of: "\"", with: "\"\"") + "\""
    }
    return updated
}

func plain(_ input: String, redactor: Redactor, field: String? = nil, verify: Bool) throws -> String {
    // Character iteration treats CRLF as a single line ending.
    var output = ""
    output.reserveCapacity(input.utf8.count)
    var start = input.startIndex
    while let end = input[start...].firstIndex(where: \.isNewline) {
        output += try redactor.process(String(input[start..<end]), field: field, verify: verify)
        output.append(input[end])
        start = input.index(after: end)
    }
    output += try redactor.process(String(input[start...]), field: field, verify: verify)
    return output
}

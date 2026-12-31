import Foundation

// Curated company names. This is a redaction vocabulary, not an ownership register.
// Qualified names need a legal form or a company field to avoid ordinary-word matches.
enum OrganizationDictionary {
    struct Entry: Decodable {
        let key: String
        let names: [String]
        let qualified: [String]
    }

    static var expression: NSRegularExpression { (try? RulePackage.active.get().expression) ?? regex("(?!)") }
    static func identity(_ value: String) -> String? {
        try? RulePackage.active.get().identities[normalized(value)]
    }

    private static let space = #"[ \t\u00a0\u202f]"#
    private static let gap = space + #"{1,8}"#
    private static let legal = #"(?:общество с ограниченной ответственностью|публичное акционерное общество|открытое акционерное общество|закрытое акционерное общество|акционерное общество|ооо|пао|оао|зао|ао)"#
    private static let management = #"(?:(?:управляющая компания|ук)"# + gap + #")?"#
    private static let left = #"(?<![\p{L}\p{N}_])"#
    private static let right = #"(?![\p{L}\p{N}_])"#

    private static func literal(_ value: String) -> String {
        if value.hasPrefix("ИЦ ") {
            return "ИЦ" + gap + openQuote + literal(String(value.dropFirst(3)))
        }
        let parts = value.components(separatedBy: CharacterSet.whitespaces.union(CharacterSet(charactersIn: "-‐‑–—−")))
            .filter { !$0.isEmpty }
        return parts.map { part in
            NSRegularExpression.escapedPattern(for: part)
                .replacingOccurrences(of: #"\."#, with: #"\.[ \t\u00a0\u202f]{0,4}"#)
        }.joined(separator: #"[-‐‑–—− \t\u00a0\u202f]{1,8}"#)
    }

    private static func alternatives(_ values: [String]) -> String {
        Set(values).sorted { $0.utf16.count == $1.utf16.count ? $0 < $1 : $0.utf16.count > $1.utf16.count }
            .map(literal).joined(separator: "|")
    }

    private static let openQuote = #"[«“„\"'‘]?"#
    private static let closeQuote = #"[»”\"'’]{0,2}"#
    private static let suffix = #"(?:"# + space + #"{0,8}\((?:ао|пао|оао|зао|акционерное общество)\))?"#
    static func build(_ entries: [Entry]) throws -> NSRegularExpression {
        let allNames = alternatives(entries.flatMap { $0.names + $0.qualified })
        let standaloneNames = alternatives(entries.flatMap(\.names))
        let names = standaloneNames.isEmpty ? "(?!)" : standaloneNames
        let parts = [
            legal + gap + management + openQuote + "(?:" + allNames + ")" + closeQuote + suffix,
            #"банк(?:а|у|ом|е)?"# + gap + openQuote + "(?:" + allNames + ")" + closeQuote + suffix,
            "(?:" + names + ")" + suffix
        ]
        return try NSRegularExpression(pattern: "(?i)" + left + "(?:" + parts.joined(separator: "|") + ")" + right)
    }

    static func normalized(_ value: String) -> String {
        var text = value.lowercased().replacingOccurrences(of: "ё", with: "е")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        text = text.replacingOccurrences(of: "^" + legal + gap + management, with: "", options: .regularExpression)
        text = text.replacingOccurrences(of: #"^банк(?:а|у|ом|е)?"# + gap, with: "", options: .regularExpression)
        text = text.replacingOccurrences(of: #"\((?:ао|пао|оао|зао|акционерное общество)\)$"#, with: "", options: .regularExpression)
        return text.filter { $0.isLetter || $0.isNumber }
    }

}

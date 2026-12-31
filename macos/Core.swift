import Foundation
import CryptoKit
import Darwin

struct Problem: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

func regex(_ pattern: String) -> NSRegularExpression {
    // Only called with static patterns or escaped literal values.
    try! NSRegularExpression(pattern: pattern)
}

final class Redactor {
    private struct Rule {
        let kind: String
        let expression: NSRegularExpression
        var group = 0
    }

    private static let phoneStart = #"(?<![\p{L}\p{N}_+.])"#
    private static let phoneEnd = #"(?![\p{L}\p{N}_]|[.\-‐‑–—−][0-9])"#
    private static let phoneSpace = #"[ \t\u00a0\u202f]"#
    private static let phoneSeparator = #"[-‐‑–—− \t\u00a0\u202f]"#
    private static let areaCode = #"[3489][0-9]{2}"#
    private static let phoneGap = phoneSeparator + #"{0,3}"#
    private static let localPhone = #"[0-9]{3}"# + phoneGap + #"[0-9]{2}"# + phoneGap + #"[0-9]{2}"#
    private static let codedPhone = #"(?:\("# + areaCode + #"\)|"# + areaCode + #")"# + phoneGap + localPhone
    private static let extensionNumber = #"(?:"# + phoneSpace + #"{0,4}[,;]?"# + phoneSpace + #"{0,4}(?:доб(?:авочный)?\.?|ext\.?|extension|доп\.?|[xх#])"# + phoneSpace + #"{0,3}[:=]?"# + phoneSpace + #"{0,3}[0-9]{1,6})?"#
    static let irreversible: Set<String> = ["SECRET","TOKEN","COOKIE","PIN","CVV","TRACK","KEYWORD","HOLDER","EXPIRY","SERVICE","BLOCKKEY"]
    private static let rules = [
        Rule(kind: "CVV", expression: regex(#"(?i)(?<![\p{L}\p{N}_])(?:cvv2?|cvc2?|cav2|cid)[ \t]*[:=][ \t]*["']?([0-9]{3,4})(?![0-9])"#), group: 1),
        Rule(kind: "PIN", expression: regex(#"(?i)(?<![\p{L}\p{N}_])(?:pin|пин)(?:[ -]?(?:block|блок))?[ \t]*[:=][ \t]*["']?([0-9a-f]{4,32})(?![0-9a-f])"#), group: 1),
        Rule(kind: "SECRET", expression: regex(#"(?i)(?<![\p{L}\p{N}_])(?:authorization|proxy-authorization|cookie|set-cookie)[ \t]*[:=][ \t]*([^\r\n]+)"#), group: 1),
        Rule(kind: "EMAIL", expression: regex(#"(?i)(?<![\w.+-])[\w.!#$%&'*+/=?^\x60{|}~-]+@[a-z0-9-]+(?:\.[a-z0-9-]+)+(?![\w-])"#)),
        Rule(kind: "MAC", expression: regex(#"(?i)(?<![\w:])(?:[0-9a-f]{2}([:-]))(?:[0-9a-f]{2}\1){4}[0-9a-f]{2}(?![\w:])"#)),
        Rule(kind: "IP", expression: regex(#"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?!\w|\.[\w.])"#)),
        Rule(kind: "IP", expression: regex(#"(?i)(?<![\w:])(?:[0-9a-f]{0,4}:){2,7}(?:[0-9]{1,3}(?:\.[0-9]{1,3}){3}|[0-9a-f]{0,4})(?:%[\w.-]+)?(?![\w:])"#)),
        Rule(kind: "URL", expression: regex(#"(?i)\b(?:https?|ftp)://((?:\[[0-9a-f:.%\w-]+\][^\s<>"'\[\],;]*|[^\s<>"'\[\],;]+))"#), group: 1),
        Rule(kind: "PHONE", expression: regex(#"(?i)(?<![\w+])\+[1-9](?:[-‐‑–—− ()\u00a0\u202f]{0,3}[0-9]){9,14}"# + extensionNumber + phoneEnd)),
        Rule(kind: "DOMAIN", expression: regex(#"(?i)(?<![\w.-])(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:[a-z]{2,63})(?![\w-])"#)),
        Rule(kind: "MEDICAL", expression: regex(#"(?i)(?<![\p{L}\p{N}_])(?:диагноз|diagnosis|код[ \t]+мкб|icd[ _-]?code|группа[ \t]+крови|blood[ _-]?type)[ \t]*[:=][ \t]*([^;|\t\r\n]+)"#), group: 1),
        Rule(kind: "JOB", expression: regex(#"(?i)(?<![\p{L}\p{N}_])(?:должность|профессия|profession|job[ _-]?title)[ \t]*[:=][ \t]*([^;|\t\r\n]+)"#), group: 1),
        Rule(kind: "VALUE", expression: regex(#"(?i)\b(user(?:name)?|login|account(?:_id)?|tenant(?:_id)?|hostname|host|server|password|passwd|secret|token|api[_-]?key|organization|project|client[_-]?id)\s*[:=][ \t]*(?:"([^"\r\n]+)"|'([^'\r\n]+)'|([^\s<>"',;|\]}]+))"#), group: 2),
        Rule(kind: "PHONE", expression: regex(#"(?i)"# + phoneStart + #"(?:\+?7|8)"# + phoneGap + codedPhone + extensionNumber + phoneEnd)),
        Rule(kind: "PHONE", expression: regex(#"(?i)(?<![\p{L}\p{N}_])(?:тел(?:ефон)?\.?|телефонный"# + phoneSpace + #"+номер|phone|mobile|моб\.?)"# + phoneSpace + #"{0,8}[:=]"# + phoneSpace + #"{0,8}("# + codedPhone + extensionNumber + #")"# + phoneEnd), group: 1),
        Rule(kind: "PHONE", expression: regex(#"(?i)"# + phoneStart + #"(?:\("# + areaCode + #"\)"# + phoneGap + #"|"# + areaCode + phoneSeparator + #"{1,3})"# + localPhone + extensionNumber + phoneEnd)),
        Rule(kind: "ORG", expression: OrganizationDictionary.expression),
        Rule(kind: "ORG", expression: regex(#"(?i)(?<![\p{L}\p{N}_])(?:публичное акционерное общество|открытое акционерное общество|закрытое акционерное общество|акционерное общество|общество с ограниченной ответственностью|пао|оао|зао|ао|ооо)[ \t\u00a0\u202f]{1,8}(?:«[^»\r\n]{1,120}»|“[^”\r\n]{1,120}”|"[^"\r\n]{1,120}")"#)),
    ]
    let batchID: String?
    private let namespace = UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(12).lowercased()
    private lazy var markerBody = "REDACTED_" + namespace + "_([A-Z]+_[1-9][0-9]*(?:_V[1-9][0-9]*)?)"
    private lazy var marker = regex("<" + markerBody + ">")
    private lazy var markerForDisplay = regex(markerBody)
    private static let sensitiveFields: Set<String> = [
        "email", "emailaddress", "phone", "phonenumber", "mobile", "mobilephone", "телефонныйномер", "номертелефона", "мобильныйтелефон", "user", "username", "login",
        "fullname", "firstname", "lastname", "фио", "имя", "фамилия", "отчество", "middlename", "patronymic", "телефон", "почта",
        "hostname", "host", "server", "domain", "ip", "ipaddress", "mac", "macaddress",
        "organization", "company", "организация", "companyname", "названиеорганизации", "project", "tenant", "tenantid", "account",
        "accountid", "clientid", "password", "passwd", "secret", "token", "apikey", "contractnumber"
    ]
    private let key = SymmetricKey(size: .bits256)
    private let dictionary: NSRegularExpression?
    private let reservedLabels: Set<String>
    private var sequence = LabelSequence()
    var entityContext = EntityContext()
    private var originals: [String: String] = [:]
    private var currentLabels: Set<String> = []
    private var currentCounts: [String: Int] = [:]
    private var currentContexts: [String: String] = [:]
    private(set) var savedOriginals: [String: String] = [:]
    private(set) var counts: [String: Int] = [:]
    var control: WorkControl?
    var excludedValues: Set<String> = []
    var observe: ((String, NSRange, String) -> Void)?
    private var extraDictionary: NSRegularExpression?

    func configureReview(excluded: Set<String>, added: [String]) throws {
        excludedValues = excluded
        try Self.validateDictionary(Set(added))
        extraDictionary = added.isEmpty ? nil : try NSRegularExpression(
            pattern: added.sorted { $0.utf16.count > $1.utf16.count }
                .map(NSRegularExpression.escapedPattern(for:)).joined(separator: "|"))
    }

    static let dictionaryLimit = 500

    static func validateDictionary(_ values: Set<String>) throws {
        guard values.count <= dictionaryLimit,
              values.allSatisfy({ $0.utf8.count <= 512 && !$0.contains(where: \.isNewline) }) else {
            throw Problem("Словарь поддерживает до 500 однострочных значений длиной до 512 байт.")
        }
    }

    init(literals: [String], batchID: String? = nil) throws {
        try DataClassifier.validate()
        _ = try RulePackage.active.get()
        self.batchID = batchID
        let values = Set(literals.filter { !$0.isEmpty })
        try Self.validateDictionary(values)
        let escaped = values.sorted { $0.count == $1.count ? $0 < $1 : $0.count > $1.count }
            .map(NSRegularExpression.escapedPattern(for:))
        dictionary = escaped.isEmpty ? nil : try NSRegularExpression(pattern: "(?:" + escaped.joined(separator: "|") + ")")
        reservedLabels = values.filter { $0.hasPrefix("<") && $0.hasSuffix(">") }
    }

    static func fieldKind(_ field: String?) -> String {
        guard let field else { return "VALUE" }
        if let numeric = SensitiveNumbers.kind(for: field) { return numeric }
        let name = SensitiveNumbers.normalizedField(field)
        if let kind = DataClassifier.field(name) { return kind }
        if ["fullname", "фио"].contains(name) { return "NAME" }
        if ["organization", "company", "организация", "companyname", "названиеорганизации"].contains(name) { return "ORG" }
        return "VALUE"
    }

    static func sensitiveField(_ name: String) -> Bool {
        DataClassifier.field(SensitiveNumbers.normalizedField(name)) != nil || SensitiveNumbers.kind(for: name) != nil || sensitiveFields.contains(SensitiveNumbers.normalizedField(name))
    }

    private static func validIP(_ value: String) -> Bool {
        let address = String(value.prefix { $0 != "%" })
        if address.contains(":") {
            var parsed = in6_addr()
            return address.withCString { inet_pton(AF_INET6, $0, &parsed) } == 1
        }
        let segments = address.split(separator: ".", omittingEmptySubsequences: false)
        return segments.count == 4 && segments.allSatisfy { Int($0).map { $0 <= 255 } ?? false }
    }

    private func matches(_ input: String, field: String?) -> [(NSRange, String)] {
        let source = input as NSString
        let full = NSRange(location: 0, length: source.length)
        let markers = marker.matches(in: input, range: full).map(\.range)
        var candidates: [(NSRange, String, Int)] = []
        if let field, Self.sensitiveField(field), !input.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
           input.rangeOfCharacter(from: .newlines) == nil {
            candidates.append((full, Self.fieldKind(field), 8))
        }
        if let dictionary {
            candidates += dictionary.matches(in: input, range: full).map { ($0.range, "CUSTOM", 1) }
        }
        if let extraDictionary {
            candidates += extraDictionary.matches(in: input, range: full).map { ($0.range, "CUSTOM", 0) }
        }
        for (priority, rule) in Self.rules.enumerated() {
            for match in rule.expression.matches(in: input, range: full) {
                let range: NSRange
                if rule.group == 2 {
                    guard let value = (2...4).map({ match.range(at: $0) }).first(where: { $0.location != NSNotFound })
                    else { continue }
                    range = value
                } else {
                    range = match.range(at: rule.group)
                }
                if rule.kind == "IP", !Self.validIP(source.substring(with: range)) { continue }
                if rule.kind == "DOMAIN" {
                    let value = source.substring(with: range).lowercased()
                    if ["log", "txt", "csv", "json", "xlsx", "exe", "dll", "conf", "xml"].contains(value.split(separator: ".").last.map(String.init) ?? "") { continue }
                }
                let kind = rule.group == 2 ? Self.fieldKind(source.substring(with: match.range(at: 1))) : rule.kind
                candidates.append((range, kind, priority + 2))
            }
        }

        candidates += SensitiveNumbers.find(in: input, field: field).map { ($0.range, $0.kind, 0) }

        candidates += RussianPersonNames.ranges(in: input, source: source, full: full).map { ($0, "NAME", 7) }

        var accepted: [(NSRange, String)] = []
        var coveredUntil = 0
        var markerIndex = 0
        let sorted = candidates.sorted {
            if $0.0.location != $1.0.location { return $0.0.location < $1.0.location }
            if $0.0.length != $1.0.length { return $0.0.length > $1.0.length }
            return $0.2 < $1.2
        }
        // Merge overlaps with protected fields before choosing the display type.
        // A longer dictionary match must not make an embedded secret recoverable.
        var protected: [(NSRange, String, Int)] = []
        for candidate in sorted {
            if let last = protected.last, NSMaxRange(last.0) > candidate.0.location,
               Self.irreversible.contains(last.1) || Self.irreversible.contains(candidate.1) {
                protected[protected.count-1] = (NSUnionRange(last.0,candidate.0),
                    Self.irreversible.contains(last.1) ? last.1 : candidate.1, 0)
            } else if let last = protected.last, NSMaxRange(last.0) > candidate.0.location {
                continue
            } else { protected.append(candidate) }
        }
        for (range, kind, _) in protected where range.length > 0 && range.location >= coveredUntil {
            while markerIndex < markers.count, NSMaxRange(markers[markerIndex]) <= range.location {
                markerIndex += 1
            }
            if markerIndex < markers.count, NSIntersectionRange(range, markers[markerIndex]).length > 0 { continue }
            accepted.append((range, kind))
            coveredUntil = NSMaxRange(range)
        }
        return accepted.filter { !excludedValues.contains(source.substring(with: $0.0)) }
    }

    func hasMatch(_ input: String) -> Bool {
        !matches(input, field: nil).isEmpty
    }

    func ranges(in input: String) -> [NSRange] {
        matches(input, field: nil).map {
            observe?(input, $0.0, $0.1)
            return $0.0
        }
    }

    func findings(in input: String, field: String? = nil) -> [(NSRange, String)] {
        matches(input, field: field)
    }

    func edits(in input: String, field: String? = nil) -> [(NSRange, String)] {
        let source = input as NSString
        return matches(input, field: field).map { range, kind in
            observe?(input, range, kind)
            let value = source.substring(with: range)
            counts[kind, default: 0] += 1
            if Self.irreversible.contains(kind) {
                return (range, "<REDACTED_\(namespace)_REMOVED_1>")
            }
            let label = label(for: value, kind: kind)
            if batchID != nil {
                currentLabels.insert(label)
                currentCounts[label, default: 0] += 1
                if currentContexts[label] == nil { currentContexts[label] = DataClassifier.description(kind) + " · [скрыто]" }
            }
            return (range, "<REDACTED_\(namespace)_\(label)>")
        }
    }

    func beginFile() {
        currentLabels.removeAll(keepingCapacity: true)
        currentCounts.removeAll(keepingCapacity: true)
        currentContexts.removeAll(keepingCapacity: true)
    }

    func manifest(path: String) -> RestoreManifest {
        RestoreManifest(path: path, counts: currentCounts, contexts: currentContexts)
    }

    func recordSavedFile() {
        for label in currentLabels { savedOriginals[label] = originals[label] }
    }

    private func label(for value: String, kind: String) -> String {
        let digest = Data(HMAC<SHA256>.authenticationCode(for: Data(value.utf8), using: key).prefix(12))
        let entity = entityContext.match(value, kind: kind).key
        let label = sequence.label(valueKey: digest.base64EncodedString(), kind: kind, entity: entity) {
            value == "<\($0)>" || reservedLabels.contains("<\($0)>")
        }
        if batchID != nil { originals[label] = value }
        return label
    }

    // Keep run-specific markers through verification, then render their public labels.
    // Replacing the body also works in XML, where the angle brackets are escaped.
    func displayLabels(in text: String) -> String {
        guard text.contains(namespace) else { return text }
        let safe = text.replacingOccurrences(of: "REDACTED_\(namespace)_REMOVED_1", with: "REMOVED")
        return markerForDisplay.stringByReplacingMatches(in: safe, range: NSRange(safe.startIndex..., in: safe),
                                                         withTemplate: batchID.map { "$1_" + $0 } ?? "$1")
    }

    func countMasks(_ count: Int) {
        if count > 0 { counts["PDF", default: 0] += count }
    }

    func process(_ input: String, field: String? = nil, verify: Bool = false) throws -> String {
        try control?.check()
        if let field, Self.sensitiveField(field), input.contains(where: \.isNewline) {
            return try plain(input, redactor: self, field: field, verify: verify)
        }
        if verify {
            guard matches(input, field: field).isEmpty else { throw Problem("Повторная проверка обнаружила остаточное совпадение.") }
            return input
        }
        let changes = edits(in: input, field: field)
        guard !changes.isEmpty else { return input }
        let output = NSMutableString(string: input)
        for (range, replacement) in changes.reversed() {
            output.replaceCharacters(in: range, with: replacement)
        }
        return output as String
    }
}

struct TextFile {
    let text: String
    let encoding: String.Encoding
    let prefix: Data

    init(_ data: Data) throws {
        let formats: [(Data, String.Encoding)] = [
            (Data([0xef, 0xbb, 0xbf]), .utf8),
            (Data([0xff, 0xfe]), .utf16LittleEndian),
            (Data([0xfe, 0xff]), .utf16BigEndian)
        ]
        let format = formats.first { data.starts(with: $0.0) }
        prefix = format?.0 ?? Data()
        encoding = format?.1 ?? .utf8
        guard let decoded = String(data: data.dropFirst(prefix.count), encoding: encoding), !decoded.contains("\0")
        else { throw Problem("Поддерживаются UTF-8 и UTF-16 с BOM.") }
        text = decoded
    }

    func encode(_ output: String) throws -> Data {
        guard let bytes = output.data(using: encoding) else { throw Problem("Не удалось сохранить кодировку.") }
        return prefix + bytes
    }
}

import Foundation

struct NumberFinding {
    let range: NSRange
    let kind: String
    let reason: String
}

enum SensitiveNumbers {
    private static let start = #"(?<![\p{L}\p{N}_+])"#
    private static let end = #"(?![\p{L}\p{N}_])"#
    private static let gap = #"[ \u00a0\u202f-]?"#
    private static let patterns: [(String, NSRegularExpression)] = [
        ("INN", regex(start + #"(?:[0-9]{12}|[0-9]{10})"# + end)),
        ("SNILS", regex(start + #"(?:[0-9]{3}"# + gap + #"){2}[0-9]{3}"# + gap + #"[0-9]{2}"# + end)),
        ("PASSPORT", regex(start + #"(?:[0-9]{2}[ \u00a0\u202f]?[0-9]{2}[ \u00a0\u202f№:-]{1,4}(?:номер[ \u00a0\u202f№:-]{0,4})?[0-9]{6}|[0-9]{10})"# + end)),
        ("CARD", regex(start + #"[2-6](?:[0-9]"# + gap + #"){11,17}[0-9]"# + end)),
        ("BANKACCOUNT", regex(start + #"[0-9](?:[0-9]"# + gap + #"){18}[0-9]"# + end))
    ]
    private static let labels: [(String, NSRegularExpression)] = [
        ("INN", regex(#"(?i)(?<![\p{L}\p{N}_])(?:инн|inn|tax[ _-]?id)[ \t:№=«"-]{0,12}$"#)),
        ("SNILS", regex(#"(?i)(?<![\p{L}\p{N}_])(?:снилс|snils)[ \t:№=«"-]{0,12}$"#)),
        ("PASSPORT", regex(#"(?i)(?<![\p{L}\p{N}_])(?:паспорт(?:а|ные данные)?|passport)(?:[ \t:№=«"-]|серия|номер|рф){0,25}$"#)),
        ("CARD", regex(#"(?i)(?<![\p{L}\p{N}_])(?:карт(?:а|ы|е|у)|номер карты|card(?:number)?|pan)[ \t:№=«"-]{0,12}$"#)),
        ("BANKACCOUNT", regex(#"(?i)(?<![\p{L}\p{N}_])(?:[рк]\s*/\s*с|сч[её]т(?:а)?|расч[её]тный сч[её]т|корр(?:еспондентский)?[ .]*сч[её]т|bank[ _-]?account|accountnumber|iban)[ \t:№=«"-]{0,12}$"#))
    ]
    private static let bik = regex(#"(?i)(?<![\p{L}\p{N}_])бик[ \t:№=]{0,8}(04[0-9]{7})(?![0-9])"#)

    static func normalizedField(_ field: String) -> String {
        field.lowercased().filter { $0.isLetter || $0.isNumber }
    }

    static func kind(for field: String?) -> String? {
        guard let field else { return nil }
        switch normalizedField(field) {
        case "инн", "inn", "taxid", "иннфизическоголица", "иннюридическоголица": return "INN"
        case "снилс", "snils": return "SNILS"
        case "паспорт", "серияпаспорта", "паспортныеданные", "серияиномерпаспорта", "номерпаспорта", "passport", "passportnumber": return "PASSPORT"
        case "карта", "номеркарты", "card", "cardnumber", "pan": return "CARD"
        case "расчетныйсчет", "расчётныйсчёт", "рс", "кс", "банковскийсчет", "банковскийсчёт", "корреспондентскийсчет", "bankaccount", "accountnumber": return "BANKACCOUNT"
        default: return nil
        }
    }

    static func digits(_ value: String) -> [Int] {
        value.utf8.compactMap { (48...57).contains($0) ? Int($0 - 48) : nil }
    }

    static func validINN(_ digits: [Int]) -> Bool {
        guard Set(digits).count > 1 else { return false }
        func checksum(_ weights: [Int]) -> Int {
            zip(digits, weights).reduce(0) { $0 + $1.0 * $1.1 } % 11 % 10
        }
        switch digits.count {
        case 10: return checksum([2,4,10,3,5,9,4,6,8]) == digits[9]
        case 12: return checksum([7,2,4,10,3,5,9,4,6,8]) == digits[10] &&
            checksum([3,7,2,4,10,3,5,9,4,6,8]) == digits[11]
        default: return false
        }
    }

    static func validSNILS(_ digits: [Int]) -> Bool {
        guard digits.count == 11, Set(digits).count > 1,
              digits.prefix(9).reduce(0, { $0 * 10 + $1 }) > 1_001_998 else { return false }
        let sum = zip(digits.prefix(9), (1...9).reversed()).reduce(0) { $0 + $1.0 * $1.1 }
        let check = sum % 101 == 100 ? 0 : sum % 101
        return check == digits[9] * 10 + digits[10]
    }

    static func validCard(_ digits: [Int]) -> Bool {
        guard (13...19).contains(digits.count), Set(digits).count > 1 else { return false }
        return digits.reversed().enumerated().reduce(0) { sum, item in
            let value = item.offset % 2 == 1 ? item.element * 2 : item.element
            return sum + (value > 9 ? value - 9 : value)
        } % 10 == 0
    }

    static func validAccount(_ account: [Int], bik: [Int], correspondent: Bool) -> Bool {
        guard account.count == 20, bik.count == 9 else { return false }
        let prefix = correspondent ? [0, bik[4], bik[5]] : Array(bik.suffix(3))
        let weights = [7, 1, 3]
        return (prefix + account).enumerated().reduce(0) { $0 + $1.element * weights[$1.offset % 3] } % 10 == 0
    }

    static func find(in input: String, field: String?) -> [NumberFinding] {
        let text = input as NSString
        let full = NSRange(location: 0, length: text.length)
        let fieldKind = kind(for: field)
        var findings: [NumberFinding] = []
        if let fieldKind, !input.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            findings.append(NumberFinding(range: full, kind: fieldKind,
                reason: "Чувствительное поле «\(field ?? "")». " + validationReason(fieldKind, value: input)))
        }
        for (kind, pattern) in patterns {
            for match in pattern.matches(in: input, range: full) {
                let value = text.substring(with: match.range)
                let digits = digits(value)
                let before = text.substring(with: NSRange(location: max(0, match.range.location - 100),
                                                           length: min(100, match.range.location)))
                let contextKind = labels.first {
                    $0.1.firstMatch(in: before, range: NSRange(before.startIndex..., in: before)) != nil
                }?.0
                let labeled = contextKind == kind || fieldKind == kind
                let valid: Bool
                switch kind {
                case "INN": valid = validINN(digits)
                case "SNILS": valid = validSNILS(digits)
                case "CARD": valid = validCard(digits)
                default: valid = false
                }
                // Explicit labels take precedence over a coincidental numeric checksum.
                guard contextKind == nil || labeled else { continue }
                guard labeled || valid else { continue }
                if kind == "PASSPORT", digits.count != 10 { continue }
                var reason = labeled ? "Подпись или поле. " : ""
                reason += validationReason(kind, value: value)
                if kind == "BANKACCOUNT" {
                    let line = text.substring(with: text.lineRange(for: match.range))
                    let codes = bik.matches(in: line, range: NSRange(line.startIndex..., in: line))
                    if codes.count == 1 {
                        let code = (line as NSString).substring(with: codes[0].range(at: 1))
                        let correspondent = before.range(of: #"(?i)(?:к\s*/\s*с|корр)"#, options: .regularExpression) != nil
                        reason = validAccount(digits, bik: self.digits(code), correspondent: correspondent)
                            ? "Счёт и БИК. Контрольный ключ совпадает."
                            : "Подпись счёта. Контрольный ключ с указанным БИК не совпадает."
                    }
                }
                findings.append(NumberFinding(range: match.range, kind: kind, reason: reason))
            }
        }
        return findings
    }

    static func validationReason(_ kind: String, value: String) -> String {
        let numbers = digits(value)
        switch kind {
        case "INN": return validINN(numbers) ? "Контрольные цифры ИНН совпадают." : "Контрольные цифры ИНН не совпадают."
        case "SNILS":
            return validSNILS(numbers) ? "Контрольное число СНИЛС совпадает." : "Контрольное число СНИЛС не подтверждено."
        case "CARD": return validCard(numbers) ? "Проверка Луна пройдена." : "Проверка Луна не пройдена."
        case "PASSPORT": return "Серия и номер паспорта РФ. Проверка по формату."
        default: return "Подпись банковского счёта. Для проверки ключа нужен БИК."
        }
    }
}

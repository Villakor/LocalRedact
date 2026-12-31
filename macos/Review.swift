import Foundation
import CryptoKit

struct ReviewFinding: Identifiable, Sendable {
    let id: Int
    let range: NSRange
    let value: String
    let kind: String
    let context: String
    var entity: String? = nil
    var detail: String? = nil

    var reason: String {
        if let detail { return detail }
        switch kind {
        case "INN", "SNILS", "PASSPORT", "CARD", "BANKACCOUNT": return SensitiveNumbers.validationReason(kind, value: value)
        case "EMAIL": return "Формат электронной почты"
        case "PHONE": return "Формат телефона"
        case "NAME": return "Имя, ФИО или инициалы"
        case "ORG":
            return value.range(of: #"(?i)^(?:ООО|АО|ПАО|ОАО|ЗАО|общество|акционерное|публичное|открытое|закрытое)"#, options: .regularExpression) == nil
                ? "Название из пакета организаций" : "Юридическая форма и название организации"
        case "IP": return "Формат IP-адреса"
        case "MAC": return "Формат MAC-адреса"
        case "URL", "DOMAIN": return "Адрес сайта или домен"
        case "CUSTOM": return "Пользовательский словарь или ручная отметка"
        default: return "Чувствительное поле"
        }
    }
}

func reviewContext(_ text: String, range: NSRange) -> String {
    let source = text as NSString
    let start = max(0, range.location - 55)
    let end = min(source.length, NSMaxRange(range) + 55)
    return source.substring(with: NSRange(location: start, length: end - start))
}

func textFindings(_ text: String, literals: [String]) throws -> [ReviewFinding] {
    guard text.utf8.count <= maxInputBytes else { throw Problem("Размер текста превышает 16 МиБ.") }
    let engine = try Redactor(literals: literals)
    engine.entityContext = entityContext(in: [text])
    let source = text as NSString
    let numbers = SensitiveNumbers.find(in: text, field: nil)
    return engine.findings(in: text).enumerated().map { index, match in
        let value = source.substring(with: match.0)
        let entity = engine.entityContext.match(value, kind: match.1)
        let reason = numbers.first { $0.range == match.0 && $0.kind == match.1 }?.reason ?? entity.note
        return ReviewFinding(id: index, range: match.0, value: value,
                      kind: match.1, context: reviewContext(text, range: match.0), entity: entity.key, detail: reason)
    }
}

func reviewedText(_ input: String, findings: [ReviewFinding], excluded: Set<Int>) -> TextRedaction {
    let output = NSMutableString(string: input)
    var sequence = LabelSequence()
    var edits: [(NSRange, String)] = []
    for finding in findings where !excluded.contains(finding.id) {
        if Redactor.irreversible.contains(finding.kind) {
            edits.append((finding.range, "<REMOVED>"))
            continue
        }
        let label = sequence.label(valueKey: finding.value, kind: finding.kind, entity: finding.entity) { input.contains("<" + $0 + ">") }
        edits.append((finding.range, "<" + label + ">"))
    }
    for (range, label) in edits.reversed() { output.replaceCharacters(in: range, with: label) }
    return TextRedaction(text: output as String, count: edits.count)
}

struct FileReviewDecision: Sendable {
    let fingerprint: String
    var excluded: Set<String> = []
    var added: [String] = []
}

struct FileReview: Sendable {
    let url: URL
    let fingerprint: String
    let findings: [ReviewFinding]
    let issues: [String]
}

func readReviewInput(_ url: URL) throws -> Data {
    let handle = try FileHandle(forReadingFrom: url)
    defer { try? handle.close() }
    let bytes = try handle.read(upToCount: maxInputBytes + 1) ?? Data()
    guard bytes.count <= maxInputBytes else { throw Problem("Размер файла превышает 16 МиБ.") }
    return bytes
}

func reviewFingerprint(_ data: Data) -> String {
    SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
}

func reviewFile(_ url: URL, options: Options, added: [String], control: WorkControl? = nil) throws -> FileReview {
    let ext = url.pathExtension.lowercased()
    guard ["txt", "log", "csv", "json", "xlsx", "doc", "docx", "pdf"].contains(ext) else {
        throw Problem("Формат файла не поддерживается.")
    }
    let redactor = try Redactor(literals: options.literals)
    try redactor.configureReview(excluded: [], added: added)
    redactor.control = control
    var findings: [ReviewFinding] = []
    var values: Set<String> = []
    redactor.observe = { [weak redactor] text, range, kind in
        let value = (text as NSString).substring(with: range)
        guard values.insert(value).inserted else { return }
        let entity = redactor?.entityContext.match(value, kind: kind) ?? EntityMatch(key: nil, note: nil)
        let numberReason = ["INN", "SNILS", "CARD", "PASSPORT", "BANKACCOUNT"].contains(kind)
            ? SensitiveNumbers.find(in: text, field: nil).first { $0.range == range && $0.kind == kind }?.reason : nil
        findings.append(ReviewFinding(id: findings.count, range: range, value: value,
                                      kind: kind, context: reviewContext(text, range: range), entity: entity.key,
                                      detail: numberReason ?? entity.note))
    }
    if ["txt", "log", "csv"].contains(ext) {
        let directory = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: directory) }
        let output = directory.appendingPathComponent("preview." + ext)
        let fingerprint = try streamRedact(url, output: output, ext: ext, redactor: redactor,
                                          options: options, decision: nil, control: control)
        return FileReview(url: url, fingerprint: fingerprint, findings: findings, issues: [])
    }
    try control?.report("Подготовка просмотра " + ext.uppercased(), force: true)
    let bytes = try readReviewInput(url)
    let processed = try processFileBytes(bytes, extension: ext, redactor: redactor, options: options)
    return FileReview(url: url, fingerprint: reviewFingerprint(bytes),
                      findings: findings, issues: processed.unverified + processed.notes)
}

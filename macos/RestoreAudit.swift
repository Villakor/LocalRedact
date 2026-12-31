import Foundation

struct MissingMarker: Identifiable, Sendable {
    var id: String { label }
    let label: String
    let count: Int
    let context: String
}

struct RestoreAudit: Sendable {
    let fingerprint: String
    let batchID: String
    let baseline: String?
    let baselines: [String]
    let known: Int
    let unknown: [String]
    let damaged: [String]
    let missing: [MissingMarker]
    let foreignBatches: Bool
    let baselineRequired: Bool
    let legacyMap: Bool

    var mayRestore: Bool { known > 0 && !foreignBatches && !baselineRequired }
}

private final class MarkerScanner {
    private static let loose = regex(#"(?<![\p{L}\p{N}_])(?:[<＜\[][ \t]*)?(?:\#(DataClassifier.all.flatMap(\.items).flatMap(\.kinds).map { NSRegularExpression.escapedPattern(for: $0) }.joined(separator: "|")))_[0-9][^>＞\]\r\n]{0,150}[>＞\]]?"#)
    var counts: [String: Int] = [:]
    var damaged: Set<String> = []
    var batches: Set<String> = []

    func inspect(_ text: String) {
        let source = text as NSString
        let full = NSRange(location: 0, length: source.length)
        let complete = LabelRestorer.token.matches(in: text, range: full)
        for match in complete {
            let token = source.substring(with: match.range)
            counts[token, default: 0] += 1
            batches.insert(source.substring(with: match.range(at: 2)))
        }
        for match in Self.loose.matches(in: text, range: full) {
            if complete.contains(where: { NSIntersectionRange(match.range, $0.range).length > 0 }) { continue }
            damaged.insert(source.substring(with: match.range))
        }
    }
}

func inspectRestore(_ source: URL, delimiter: CSVDelimiter, password: String,
                    batchID selectedID: String? = nil, baseline: String? = nil,
                    control: WorkControl? = nil) throws -> RestoreAudit {
    let ext = source.pathExtension.lowercased()
    guard restoreExtensions.contains(ext) else { throw Problem("Выберите TXT, LOG, CSV, JSON, DOCX или XLSX.") }
    try RestoreStore.validatePassword(password)
    let scanner = MarkerScanner()
    let inspector = LabelRestorer { _ in [:] }
    inspector.inspectOnly = true
    inspector.inspect = scanner.inspect
    inspector.control = control
    let fingerprint: String
    if ["txt", "log", "csv"].contains(ext) {
        let parser = CSVRecordTransformer(delimiter: delimiter, header: false)
        let summary = try streamRecords(source, csv: ext == "csv", control: control, stage: "Проверка меток") { value, _ in
            if ext == "csv" { _ = try parser.transform(value) { value, _ in try inspector.text(value) } }
            else { _ = try inspector.text(value) }
        }
        fingerprint = summary.fingerprint
    } else {
        try control?.report("Чтение документа и проверка меток", force: true)
        let data = try readReviewInput(source)
        fingerprint = reviewFingerprint(data)
        if ext == "json" { _ = try restoreJSON(TextFile(data).text, restorer: inspector) }
        else {
            let directory = try temporaryFolder()
            defer { try? FileManager.default.removeItem(at: directory) }
            let input = directory.appendingPathComponent("source." + ext)
            try data.write(to: input)
            if ext == "docx" { _ = try restoreWord(input, restorer: inspector) }
            else { _ = try restoreWorkbook(input, restorer: inspector) }
        }
    }
    try control?.check()
    let id: String
    if let selectedID, !selectedID.isEmpty { id = selectedID }
    else if scanner.batches.count == 1 { id = scanner.batches.first! }
    else if scanner.batches.isEmpty { throw Problem("Целые метки не найдены. Выберите карту запуска, чтобы проверить исчезнувшие метки.") }
    else { throw Problem("В файле метки нескольких запусков. Выберите карту для проверки.") }
    let archive = try RestoreStore.loadArchive(id: id, password: password)
    var seen: [String: Int] = [:]
    var unknown: [String] = []
    for (token, count) in scanner.counts {
        guard let match = LabelRestorer.token.firstMatch(in: token, range: NSRange(token.startIndex..., in: token)) else { continue }
        let name = (token as NSString).substring(with: match.range(at: 1))
        let run = (token as NSString).substring(with: match.range(at: 2))
        if run == id && archive.originals[name] != nil { seen[name, default: 0] += count }
        else { unknown.append(token) }
    }
    let manifest: RestoreManifest?
    if let baseline {
        manifest = archive.files.first { $0.path == baseline }
        guard manifest != nil else { throw Problem("Выбранный исходный файл отсутствует в карте.") }
    } else if archive.files.count == 1 { manifest = archive.files.first }
    else {
        let ranked = archive.files.map { file in
            (file, seen.reduce(0) { $0 + min($1.value, file.counts[$1.key, default: 0]) })
        }.sorted { $0.1 > $1.1 }
        manifest = ranked.count > 1 && ranked[0].1 > ranked[1].1 && ranked[0].1 > 0 ? ranked[0].0 : nil
    }
    let missing = manifest?.counts.compactMap { name, count -> MissingMarker? in
        let removed = count - seen[name, default: 0]
        return removed > 0 ? MissingMarker(label: name, count: removed, context: manifest?.contexts[name] ?? "") : nil
    }.sorted { $0.label < $1.label } ?? []
    return RestoreAudit(fingerprint: fingerprint, batchID: id, baseline: manifest?.path,
                        baselines: archive.files.map(\.path), known: seen.values.reduce(0, +),
                        unknown: unknown.sorted(), damaged: scanner.damaged.sorted(), missing: missing,
                        foreignBatches: scanner.batches.contains { $0 != id },
                        baselineRequired: !archive.files.isEmpty && manifest == nil,
                        legacyMap: archive.files.isEmpty)
}

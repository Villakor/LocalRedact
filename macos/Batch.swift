import Foundation
import CryptoKit

struct Options: Sendable {
    let literals: [String]
    let delimiter: CSVDelimiter
    let header: Bool
    var restorePassword: String?
    var reviews: [String: FileReviewDecision] = [:]
}

struct BatchResult {
    let folder: URL
    let summary: String
    let report: String
}

private let supported = Set(["txt", "log", "csv", "json", "xlsx", "doc", "docx", "pdf"])
private let properties: Set<URLResourceKey> = [.isSymbolicLinkKey, .isAliasFileKey, .isDirectoryKey, .isRegularFileKey, .fileSizeKey]

func processBatch(_ sources: [URL], destination: URL, options: Options, control: WorkControl? = nil) throws -> BatchResult {
    guard !sources.isEmpty else { throw Problem("Выберите файлы или папки.") }
    let fm = FileManager.default
    let target = destination.resolvingSymlinksInPath().standardizedFileURL
    let password = options.restorePassword
    if let password { try RestoreStore.validatePassword(password) }
    let redactor = try Redactor(literals: options.literals, batchID: password == nil ? nil : RestoreStore.newID())
    redactor.control = control
    for source in sources {
        let url = source.resolvingSymlinksInPath().standardizedFileURL
        if (try url.resourceValues(forKeys: [.isDirectoryKey])).isDirectory == true,
           target.pathComponents.starts(with: url.pathComponents) {
            throw Problem("Выберите папку сохранения за пределами исходных папок.")
        }
    }

    let name = "LocalRedact-" + UUID().uuidString
    let finalFolder = target.appendingPathComponent(name, isDirectory: true)
    let folder = target.appendingPathComponent("." + name, isDirectory: true)
    try fm.createDirectory(at: folder, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
    var finished = false
    var createdMap: URL?
    defer {
        if !finished {
            try? fm.removeItem(at: folder)
            if let createdMap { try? fm.removeItem(at: createdMap) }
        }
    }
    control?.setSavedFiles(0)
    var index = 0
    var directories = 0
    var skipped = 0
    var successful = 0
    var partial = 0
    var failures = 0
    var lines: [String] = []
    var totals: [String:Int] = [:]
    var manifests: [RestoreManifest] = []

    func visit(_ source: URL, into parent: URL, depth: Int) throws {
        do {
            try control?.check()
            let values = try source.resourceValues(forKeys: properties)
            guard values.isSymbolicLink != true, values.isAliasFile != true else { skipped += 1; return }
            if values.isDirectory == true {
                guard depth < 64 else { throw Problem("Глубина вложенности превышает 64 папки.") }
                let items = try fm.contentsOfDirectory(at: source, includingPropertiesForKeys: Array(properties))
                directories += 1
                let childFolder = parent.appendingPathComponent(String(format: "folder-%04d", directories), isDirectory: true)
                try fm.createDirectory(at: childFolder, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
                for item in items.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
                    try visit(item, into: childFolder, depth: depth + 1)
                }
                return
            }
            let ext = source.pathExtension.lowercased()
            guard values.isRegularFile == true, supported.contains(ext) else { skipped += 1; return }
            index += 1
            let label = String(format: "file-%04d", index) + "." + (ext == "doc" ? "docx" : ext)
            if password != nil && ext == "pdf" {
                skipped += 1
                lines.append("\(label) — пропущен. Для PDF используйте обычное обезличивание: оно закрывает данные на изображении страницы.")
                return
            }
            let output = parent.appendingPathComponent(label)
            do {
                guard let size = values.fileSize else { throw Problem("Не удалось определить размер файла.") }
                if !["txt", "log", "csv"].contains(ext) && size > maxInputBytes {
                    throw Problem("Формат \(ext.uppercased()) поддерживает файлы до 16 МиБ. TXT, LOG и CSV обрабатываются потоком.")
                }
                let before = redactor.counts
                redactor.beginFile()
                let decision = options.reviews[source.standardizedFileURL.path]
                try redactor.configureReview(excluded: decision?.excluded ?? [], added: decision?.added ?? [])
                let result: ProcessedFile
                if ["txt", "log", "csv"].contains(ext) {
                    try streamRedact(source, output: output, ext: ext, redactor: redactor,
                                     options: options, decision: decision, control: control)
                    result = ProcessedFile(data: Data())
                } else {
                    try control?.report("Обработка \(ext.uppercased()) · \(source.lastPathComponent)", force: true)
                    let bytes = try readReviewInput(source)
                    if let decision, decision.fingerprint != reviewFingerprint(bytes) {
                        throw Problem("Файл изменился после просмотра. Выполните просмотр повторно.")
                    }
                    result = try processFileBytes(bytes, extension: ext, redactor: redactor, options: options)
                    try control?.check()
                    try result.data.write(to: output, options: .atomic)
                }
                redactor.recordSavedFile()
                successful += 1
                control?.setSavedFiles(successful)
                let delta = redactor.counts.keys.sorted().compactMap { kind -> String? in
                    let count = redactor.counts[kind, default: 0] - before[kind, default: 0]
                    if count > 0, kind != "PDF" { totals[DataClassifier.group(kind), default: 0] += count }
                    return count > 0 ? "\(DataClassifier.description(kind)) (\(kind)) — \(count)" : nil
                }
                let path = output.pathComponents.dropFirst(folder.pathComponents.count).joined(separator: "/")
                if password != nil { manifests.append(redactor.manifest(path: path)) }
                let details = delta.isEmpty ? "совпадений по правилам нет" : "обработано по типам — " + delta.joined(separator: ", ")
                if result.unverified.isEmpty {
                    lines.append("\(path) — проверено, \(details).")
                } else {
                    partial += 1
                    lines.append("\(path) — частично проверено, \(details). Оставленные элементы могут содержать исходные данные.")
                    lines += result.unverified.map { "  • " + $0 }
                }
                if let decision {
                    lines.append("  • Решения просмотра применены. Оставлено значений — \(decision.excluded.count). Ручных правил — \(decision.added.count).")
                }
                lines += result.notes.map { "  • " + $0 }
            } catch is WorkCancelled { throw WorkCancelled() }
            catch {
                failures += 1
                let reason = (error as? Problem)?.message ?? "Ошибка чтения, проверки или записи."
                lines.append("\(label) — файл не сохранён. \(reason)")
            }
        } catch is WorkCancelled { throw WorkCancelled() }
        catch {
            failures += 1
            let reason = (error as? Problem)?.message ?? "Ошибка доступа к исходному элементу."
            lines.append("Элемент не обработан. \(reason)")
        }
    }

    for source in sources { try visit(source, into: folder, depth: 0) }
    try control?.report("Сохранение карты и отчёта", force: true)
    var mapNote: [String] = []
    if !Redactor.irreversible.isDisjoint(with: redactor.counts.keys) {
        mapNote.append("Метки <REMOVED> заменяют защищённые поля необратимо.")
    }
    if let id = redactor.batchID, let password {
        if !redactor.savedOriginals.isEmpty {
            createdMap = try RestoreStore.save(redactor.savedOriginals, id: id, password: password, files: manifests)
            mapNote += ["Карта восстановления сохранена на этом Mac отдельно от файлов. Сохраняйте метки при внешнем редактировании."]
        } else {
            mapNote += ["Карта восстановления не создана: для сохранённых файлов нет замен."]
        }
    }
    let summary = "Сохранено файлов — \(successful) · частично проверено — \(partial) · ошибок — \(failures) · пропущено элементов — \(skipped)"
    let groups = DataClassifier.all.compactMap { group -> String? in
        guard let count = totals[group.code] else { return nil }
        return "\(group.name) (\(group.code)) · обработано \(count)"
    }
    let report = ([summary, "Проверка охватывает включённые правила и словарь."] + groups + mapNote + [""] + lines).joined(separator: "\n")
    var finalSummary = summary
    do { try Data(report.utf8).write(to: folder.appendingPathComponent("report.txt"), options: .atomic) }
    catch { finalSummary += " · отчёт доступен только в окне" }
    try control?.report("Завершение и сохранение результатов", force: true)
    try control?.check()
    try fm.moveItem(at: folder, to: finalFolder)
    finished = true
    return BatchResult(folder: finalFolder, summary: finalSummary, report: report)
}


func processFileBytes(_ bytes: Data, extension ext: String, redactor: Redactor, options: Options) throws -> ProcessedFile {
    try redactor.control?.check()
    redactor.entityContext = try fileEntityContext(bytes, extension: ext)
    try redactor.control?.check()
    if ["xlsx", "doc", "docx", "pdf"].contains(ext) {
        let directory = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: directory) }
        let source = directory.appendingPathComponent("source." + ext)
        try bytes.write(to: source)
        switch ext {
        case "xlsx": return try workbook(source, redactor: redactor, header: options.header)
        case "doc", "docx": return try word(source, legacy: ext == "doc", redactor: redactor)
        default: return try pdf(source, redactor: redactor)
        }
    }
    let text = try TextFile(bytes)
    func transform(_ input: String, verify: Bool) throws -> String {
        switch ext {
        case "json": return try json(input, redactor: redactor, verify: verify)
        case "csv": return try csv(input, delimiter: options.delimiter, header: options.header, redactor: redactor, verify: verify)
        default: return try plain(input, redactor: redactor, verify: verify)
        }
    }
    let data = try text.encode(transform(text.text, verify: false))
    let roundTrip = try TextFile(data)
    _ = try transform(roundTrip.text, verify: true)
    return ProcessedFile(data: try text.encode(redactor.displayLabels(in: roundTrip.text)))
}

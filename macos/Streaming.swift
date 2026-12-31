import Foundation
import CryptoKit

struct StreamSummary {
    let fingerprint: String
    let bytes: Int64
}

struct StreamTextFormat {
    let encoding: String.Encoding
    let prefix: Data
    let width: Int
    let littleEndian: Bool

    init(_ start: Data) {
        if start.starts(with: [0xff, 0xfe]) {
            encoding = .utf16LittleEndian; prefix = Data([0xff, 0xfe]); width = 2; littleEndian = true
        } else if start.starts(with: [0xfe, 0xff]) {
            encoding = .utf16BigEndian; prefix = Data([0xfe, 0xff]); width = 2; littleEndian = false
        } else {
            encoding = .utf8; prefix = start.starts(with: [0xef, 0xbb, 0xbf]) ? Data([0xef, 0xbb, 0xbf]) : Data()
            width = 1; littleEndian = true
        }
    }

    func encode(_ value: String) throws -> Data {
        guard let data = value.data(using: encoding) else { throw Problem("Не удалось сохранить кодировку.") }
        return data
    }
}

// Records are complete text lines or CSV records. The scanner preserves CRLF,
// escaped quotes and UTF-16 code units across chunk boundaries.
@discardableResult
func streamRecords(_ url: URL, csv: Bool, control: WorkControl?, stage: String,
                   start: (StreamTextFormat) throws -> Void = { _ in },
                   record: (String, StreamTextFormat) throws -> Void) throws -> StreamSummary {
    let attributes = try url.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey])
    guard attributes.isRegularFile == true else { throw Problem("Выберите обычный текстовый файл.") }
    let total = attributes.fileSize ?? 0
    let input = try FileHandle(forReadingFrom: url)
    defer { try? input.close() }
    var sha = SHA256()
    var consumed: Int64 = 0
    var format: StreamTextFormat?
    var pending = Data()
    var line = Data()
    var quoted = false
    var pendingCR = false
    while true {
        try control?.check()
        let chunk = try input.read(upToCount: 65_536) ?? Data()
        if chunk.isEmpty { break }
        sha.update(data: chunk)
        consumed += Int64(chunk.count)
        pending.append(chunk)
        if format == nil {
            let detected = StreamTextFormat(pending)
            format = detected
            pending.removeFirst(detected.prefix.count)
            try start(detected)
        }
        let format = format!
        let bytes = [UInt8](pending)
        let usable = bytes.count - bytes.count % format.width
        var cursor = 0
        func emit() throws {
            guard let value = String(data: line, encoding: format.encoding), !value.contains("\0") else {
                throw Problem("Поддерживаются UTF-8 и UTF-16 с BOM. В файле обнаружена некорректная кодировка.")
            }
            try record(value, format)
            line.removeAll(keepingCapacity: true)
        }
        while cursor < usable {
            let unit: UInt16
            if format.width == 1 { unit = UInt16(bytes[cursor]) }
            else {
                unit = format.littleEndian ? UInt16(bytes[cursor]) | UInt16(bytes[cursor + 1]) << 8
                    : UInt16(bytes[cursor]) << 8 | UInt16(bytes[cursor + 1])
            }
            if pendingCR {
                pendingCR = false
                if unit == 10 {
                    line.append(contentsOf: bytes[cursor..<(cursor + format.width)])
                    cursor += format.width
                    try emit()
                    continue
                }
                try emit()
            }
            line.append(contentsOf: bytes[cursor..<(cursor + format.width)])
            cursor += format.width
            if line.count > maxInputBytes {
                throw Problem("Одна строка или запись CSV превышает 16 МиБ. Разделите эту запись на меньшие части.")
            }
            if csv && unit == 34 { quoted.toggle() }
            let unicodeEnding = !csv && (
                unit == 11 || unit == 12 ||
                (format.width == 2 && [0x85, 0x2028, 0x2029].contains(unit)) ||
                (format.width == 1 &&
                    ((unit == 0x85 && line.suffix(2) == Data([0xc2, 0x85])) ||
                     ([0xa8, 0xa9].contains(unit) && line.suffix(3) == Data([0xe2, 0x80, UInt8(unit)])))))
            if !quoted && unit == 13 { pendingCR = true }
            else if !quoted && (unit == 10 || unicodeEnding) { try emit() }
        }
        pending = Data(bytes[usable...])
        try control?.report(stage, completed: consumed, total: Int64(total))
    }
    let formatAtEnd = format ?? StreamTextFormat(Data())
    if format == nil { try start(formatAtEnd) }
    guard pending.isEmpty else { throw Problem("Файл заканчивается неполным символом UTF-16.") }
    guard !quoted else { throw Problem("В CSV не закрыты кавычки.") }
    if !line.isEmpty {
        guard let value = String(data: line, encoding: formatAtEnd.encoding), !value.contains("\0") else {
            throw Problem("В последней записи некорректная кодировка.")
        }
        try record(value, formatAtEnd)
    }
    try control?.report(stage, completed: consumed, total: Int64(total), force: true)
    return StreamSummary(fingerprint: sha.finalize().map { String(format: "%02x", $0) }.joined(), bytes: consumed)
}

final class CSVRecordTransformer {
    private var headings: [String] = []
    private var first = true
    let delimiter: CSVDelimiter
    let header: Bool

    init(delimiter: CSVDelimiter, header: Bool) { self.delimiter = delimiter; self.header = header }

    func transform(_ input: String, _ change: (String, String?) throws -> String) throws -> String {
        var output = ""
        try forEachCSVField(in: input, delimiter: delimiter) { _, column, raw, value, suffix in
            if first && header {
                headings.append(value)
                _ = try change(value, "__csv_header__")
                output += raw
            } else {
                let result = try change(value, column < headings.count ? headings[column] : nil)
                output += csvField(raw, original: value, updated: result, delimiter: delimiter)
            }
            output += suffix
        }
        first = false
        return output
    }
}

@discardableResult
func streamRedact(_ source: URL, output: URL, ext: String, redactor: Redactor,
                  options: Options, decision: FileReviewDecision?, control: WorkControl?) throws -> String {
    var names: Set<String> = []
    let isCSV = ext == "csv"
    let before = try streamRecords(source, csv: isCSV, control: control, stage: "Чтение контекста · " + source.lastPathComponent) { value, _ in
        let text = value as NSString
        for range in RussianPersonNames.ranges(in: value, source: text, full: NSRange(location: 0, length: text.length)) {
            names.insert(text.substring(with: range))
        }
    }
    if let decision, decision.fingerprint != before.fingerprint {
        throw Problem("Файл изменился после просмотра. Выполните просмотр повторно.")
    }
    redactor.entityContext = EntityContext(values: Array(names))
    let temp = output.appendingPathExtension("tmp")
    guard FileManager.default.createFile(atPath: temp.path, contents: nil) else { throw Problem("Не удалось создать копию файла.") }
    defer { try? FileManager.default.removeItem(at: temp) }
    let writer = try FileHandle(forWritingTo: temp)
    defer { try? writer.close() }
    let csv = CSVRecordTransformer(delimiter: options.delimiter, header: options.header)
    let after = try streamRecords(source, csv: isCSV, control: control, stage: "Обезличивание · " + source.lastPathComponent,
                                 start: { try writer.write(contentsOf: $0.prefix) }) { value, format in
        let cleaned: String
        if isCSV {
            cleaned = try csv.transform(value) { text, field in
                if field == "__csv_header__" {
                    _ = try redactor.process(text, verify: true)
                    return text
                }
                let result = try redactor.process(text, field: field)
                _ = try redactor.process(result, field: field, verify: true)
                return result
            }
        } else {
            cleaned = try plain(value, redactor: redactor, verify: false)
            _ = try plain(cleaned, redactor: redactor, verify: true)
        }
        try writer.write(contentsOf: format.encode(redactor.displayLabels(in: cleaned)))
    }
    guard before.fingerprint == after.fingerprint else { throw Problem("Исходный файл изменился во время обработки. Повторите запуск.") }
    try control?.check()
    try writer.synchronize()
    try FileManager.default.moveItem(at: temp, to: output)
    return before.fingerprint
}

func streamRestore(_ source: URL, destination: URL, delimiter: CSVDelimiter, restorer: LabelRestorer,
                   expectedFingerprint: String?, control: WorkControl?) throws -> RestoreResult {
    let folder = destination.appendingPathComponent("LocalRedact-Restored-" + UUID().uuidString, isDirectory: true)
    let staging = destination.appendingPathComponent("." + folder.lastPathComponent, isDirectory: true)
    let fm = FileManager.default
    try fm.createDirectory(at: staging, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
    var committed = false
    defer { if !committed { try? fm.removeItem(at: staging) } }
    let output = staging.appendingPathComponent("restored." + source.pathExtension.lowercased())
    guard fm.createFile(atPath: output.path, contents: nil) else { throw Problem("Не удалось создать восстановленную копию.") }
    let handle = try FileHandle(forWritingTo: output)
    defer { try? handle.close() }
    let isCSV = source.pathExtension.lowercased() == "csv"
    let parser = CSVRecordTransformer(delimiter: delimiter, header: false)
    let summary = try streamRecords(source, csv: isCSV, control: control, stage: "Восстановление · " + source.lastPathComponent,
                                    start: { try handle.write(contentsOf: $0.prefix) }) { value, format in
        let restored = try isCSV ? parser.transform(value) { value, _ in try restorer.text(value) } : restorer.text(value)
        try handle.write(contentsOf: format.encode(restored))
    }
    if let expectedFingerprint, summary.fingerprint != expectedFingerprint {
        throw Problem("Файл изменился после проверки меток. Выполните проверку повторно.")
    }
    guard restorer.replaced > 0 else { throw Problem("Восстанавливаемые метки не найдены.") }
    try control?.check()
    try handle.synchronize()
    try fm.moveItem(at: staging, to: folder)
    committed = true
    return RestoreResult(url: folder.appendingPathComponent(output.lastPathComponent), replaced: restorer.replaced, unknown: restorer.unknown)
}

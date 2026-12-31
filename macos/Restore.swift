import Foundation
import CryptoKit
import CommonCrypto

struct RestoreManifest: Codable, Sendable {
    let path: String
    let counts: [String: Int]
    let contexts: [String: String]
}

struct RestoreArchive: Codable, Sendable {
    var version = 2
    let originals: [String: String]
    var files: [RestoreManifest] = []
}

struct RestoreSession: Identifiable, Sendable {
    let id: String
    let date: Date
}

enum RestoreStore {
    private static let maxMapBytes = 64 * 1024 * 1024

    static func newID() -> String {
        UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
    }

    private static func key(password: String, salt: Data) throws -> SymmetricKey {
        var bytes = Data(count: 32)
        let status = bytes.withUnsafeMutableBytes { output in
            salt.withUnsafeBytes { input in
                password.withCString { text in
                    CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), text, password.utf8.count,
                                          input.bindMemory(to: UInt8.self).baseAddress, salt.count,
                                          CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), 600_000,
                                          output.bindMemory(to: UInt8.self).baseAddress, output.count)
                }
            }
        }
        guard status == kCCSuccess else { throw Problem("Не удалось получить ключ из пароля.") }
        return SymmetricKey(data: bytes)
    }

    static func validatePassword(_ password: String) throws {
        guard password.count >= 8, password.utf8.count <= 1024 else {
            throw Problem("Введите пароль восстановления длиной от 8 символов.")
        }
    }

    private static func folder() throws -> URL {
        let support = try FileManager.default.url(for: .applicationSupportDirectory, in: .userDomainMask,
                                                  appropriateFor: nil, create: false)
        return support.appendingPathComponent("LocalRedactCommunity/Restore-v1", isDirectory: true)
    }

    @discardableResult
    static func save(_ originals: [String: String], id: String, password: String,
                     directory: URL? = nil, files: [RestoreManifest] = []) throws -> URL {
        try validatePassword(password)
        guard id.utf8.count == 32, id.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else {
            throw Problem("Некорректный идентификатор карты восстановления.")
        }
        let directory = try directory ?? folder()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        let bytes = try JSONEncoder().encode(RestoreArchive(originals: originals, files: files))
        guard bytes.count <= maxMapBytes else { throw Problem("Карта восстановления превышает 64 МиБ. Обработайте меньше файлов за один раз.") }
        let salt = SymmetricKey(size: .bits128).withUnsafeBytes { Data($0) }
        let sealed = try AES.GCM.seal(bytes, using: key(password: password, salt: salt), authenticating: Data(id.utf8))
        guard let combined = sealed.combined else { throw Problem("Не удалось зашифровать карту восстановления.") }
        let output = directory.appendingPathComponent(id + ".map")
        try PrivateStorage.write(salt + combined, to: output)
        return output
    }

    static func load(id: String, password: String, directory: URL? = nil) throws -> [String: String] {
        try loadArchive(id: id, password: password, directory: directory).originals
    }

    static func sessions() -> [RestoreSession] {
        guard let directory = try? folder(),
              let urls = try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: [.contentModificationDateKey]) else { return [] }
        return urls.compactMap { url in
            let id = url.deletingPathExtension().lastPathComponent
            guard url.pathExtension == "map", id.count == 32 else { return nil }
            return RestoreSession(id: id, date: (try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast)
        }.sorted { $0.date > $1.date }
    }

    static func loadArchive(id: String, password: String, directory: URL? = nil) throws -> RestoreArchive {
        try validatePassword(password)
        guard id.utf8.count == 32, id.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else {
            throw Problem("Некорректный идентификатор карты восстановления.")
        }
        let url = try (directory ?? folder()).appendingPathComponent(id + ".map")
        let handle: FileHandle
        do { handle = try FileHandle(forReadingFrom: url) }
        catch { throw Problem("Карта для этих меток не найдена на этом Mac. Выберите файл из режима «Сохранить возможность восстановления».") }
        defer { try? handle.close() }
        do {
            let bytes = try handle.read(upToCount: maxMapBytes + 45) ?? Data()
            guard (44...(maxMapBytes + 44)).contains(bytes.count) else { throw Problem("Некорректный размер карты.") }
            let sealed = try AES.GCM.SealedBox(combined: Data(bytes.dropFirst(16)))
            let decoded = try AES.GCM.open(sealed, using: key(password: password, salt: bytes.prefix(16)),
                                           authenticating: Data(id.utf8))
            if let archive = try? JSONDecoder().decode(RestoreArchive.self, from: decoded) {
                guard archive.version == 2 else { throw Problem("Версия карты не поддерживается.") }
                return archive
            }
            return RestoreArchive(originals: try JSONDecoder().decode([String: String].self, from: decoded))
        } catch {
            throw Problem("Не удалось открыть карту. Проверьте пароль восстановления. Карта также могла быть повреждена.")
        }
    }

}

final class LabelRestorer {
    static let token = regex(#"<([A-Z]+_[1-9][0-9]*(?:_V[1-9][0-9]*)?)_([0-9a-f]{32})>"#)
    private let load: (String) throws -> [String: String]
    private var batchID: String?
    private var originals: [String: String] = [:]
    private(set) var replaced = 0
    private(set) var unknown = 0
    var inspectOnly = false
    var inspect: ((String) -> Void)?
    var control: WorkControl?

    init(load: @escaping (String) throws -> [String: String]) {
        self.load = load
    }

    func edits(in text: String) throws -> [(NSRange, String)] {
        try control?.check()
        inspect?(text)
        if inspectOnly { return [] }
        let source = text as NSString
        var edits: [(NSRange, String)] = []
        for match in Self.token.matches(in: text, range: NSRange(location: 0, length: source.length)) {
            let id = source.substring(with: match.range(at: 2))
            if let batchID {
                guard batchID == id else { throw Problem("В файле есть метки из разных запусков. Восстанавливайте каждый набор отдельно.") }
            } else {
                originals = try load(id)
                batchID = id
            }
            if let original = originals[source.substring(with: match.range(at: 1))] {
                edits.append((match.range, original))
                replaced += 1
            } else {
                unknown += 1
            }
        }
        return edits
    }

    func text(_ input: String) throws -> String {
        let changes = try edits(in: input)
        guard !changes.isEmpty else { return input }
        let output = NSMutableString(string: input)
        for (range, value) in changes.reversed() { output.replaceCharacters(in: range, with: value) }
        return output as String
    }
}

struct RestoreResult {
    let url: URL
    let replaced: Int
    let unknown: Int
}

let restoreExtensions: Set<String> = ["txt", "log", "csv", "json", "docx", "xlsx"]

func restoreFile(_ source: URL, to destination: URL, delimiter: CSVDelimiter,
                 restorer: LabelRestorer, expectedFingerprint: String? = nil, control: WorkControl? = nil) throws -> RestoreResult {
    let ext = source.pathExtension.lowercased()
    guard restoreExtensions.contains(ext) else {
        throw Problem("Для восстановления подходят TXT, LOG, CSV, JSON, DOCX и XLSX. Старые DOC после обработки становятся DOCX.")
    }
    restorer.control = control
    if ["txt", "log", "csv"].contains(ext) {
        return try streamRestore(source, destination: destination, delimiter: delimiter, restorer: restorer,
                                 expectedFingerprint: expectedFingerprint, control: control)
    }
    try control?.report("Чтение и восстановление " + ext.uppercased(), force: true)
    let values = try source.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey])
    guard values.isRegularFile == true, let size = values.fileSize, size <= maxInputBytes else {
        throw Problem("Выберите обычный файл размером до 16 МиБ.")
    }
    let snapshot = try readReviewInput(source)
    if let expectedFingerprint, reviewFingerprint(snapshot) != expectedFingerprint {
        throw Problem("Файл изменился после проверки меток. Выполните проверку повторно.")
    }
    let directory = try temporaryFolder()
    defer { try? FileManager.default.removeItem(at: directory) }
    let immutable = directory.appendingPathComponent("source." + ext)
    try snapshot.write(to: immutable)
    let result: Data
    switch ext {
    case "docx": result = try restoreWord(immutable, restorer: restorer)
    case "xlsx": result = try restoreWorkbook(immutable, restorer: restorer)
    default:
        let input = try TextFile(snapshot)
        let output: String
        switch ext {
        case "json": output = try restoreJSON(input.text, restorer: restorer)
        case "csv": output = try restoreCSV(input.text, delimiter: delimiter, restorer: restorer)
        default: output = try restorer.text(input.text)
        }
        result = try input.encode(output)
    }
    try control?.check()
    guard restorer.replaced > 0 else {
        throw Problem("Восстанавливаемые метки не найдены. Проверьте, что файл был обезличен с картой и метки сохранились целиком.")
    }
    let fm = FileManager.default
    let folder = destination.appendingPathComponent("LocalRedact-Restored-" + UUID().uuidString, isDirectory: true)
    try fm.createDirectory(at: folder, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
    let output = folder.appendingPathComponent("restored." + ext)
    do {
        try result.write(to: output, options: .atomic)
        try control?.check()
    }
    catch {
        try? fm.removeItem(at: folder)
        throw error
    }
    return RestoreResult(url: output, replaced: restorer.replaced, unknown: restorer.unknown)
}

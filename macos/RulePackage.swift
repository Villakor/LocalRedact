import Foundation

enum RulePackage {
    struct Payload: Decodable {
        let schemaVersion: Int
        let organizations: [OrganizationDictionary.Entry]
        // Windows report metadata is ignored. Never load code or regexes from a package.
    }
    struct Loaded {
        let entries: [OrganizationDictionary.Entry]
        let expression: NSRegularExpression
        let identities: [String:String]
    }
    #if PACKAGE_TESTS
    static let directory = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
    #else
    static let directory = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("LocalRedactCommunity", isDirectory: true)
    #endif
    static let file = directory.appendingPathComponent("organization.json")
    static let active = Result { try load(file) }
    static var status: String {
        guard let package = try? active.get() else { return "Ошибка пакета" }
        return package.entries.isEmpty ? "Без пакета" : "Организаций в пакете — \(package.entries.count)"
    }
    static func load(_ url: URL) throws -> Loaded {
        do { return try decode(read(url)) }
        catch CocoaError.fileReadNoSuchFile, CocoaError.fileNoSuchFile {
            return Loaded(entries: [], expression: regex("(?!)"), identities: [:])
        }
    }
    private static func read(_ url: URL) throws -> Data {
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        guard try handle.seekToEnd() <= 1048576 else { throw Problem("Слишком большой пакет.") }
        try handle.seek(toOffset: 0)
        return try handle.read(upToCount: 1048577) ?? Data()
    }
    static func decode(_ data: Data) throws -> Loaded {
        let error = Problem("Проверьте версию, названия и уникальность вариантов в пакете.")
        guard data.count <= 1048576,
              let object = try JSONSerialization.jsonObject(with: data) as? [String:Any],
              Set(object.keys).isSubset(of: ["schemaVersion","organizations","windowsPolicy"]),
              let rows = object["organizations"] as? [[String:Any]],
              rows.allSatisfy({ Set($0.keys) == ["key","names","qualified"] }) else { throw error }
        let payload = try JSONDecoder().decode(Payload.self, from: data)
        guard payload.schemaVersion == 1, (1...500).contains(payload.organizations.count) else { throw error }
        var keys = Set<String>(), identities = [String:String]()
        var count = 0, length = 0
        for entry in payload.organizations {
            guard entry.key.range(of: #"\A[a-z0-9][a-z0-9_-]{0,63}\z"#, options: .regularExpression) != nil,
                  keys.insert(entry.key).inserted, !entry.names.isEmpty || !entry.qualified.isEmpty else { throw error }
            for name in entry.names + entry.qualified {
                count += 1
                length += name.utf16.count
                guard count <= 1500, length <= 40000, name.utf16.count <= 160,
                      name.rangeOfCharacter(from: .controlCharacters) == nil else { throw error }
                let id = OrganizationDictionary.normalized(name)
                guard !id.isEmpty, identities[id] == nil || identities[id] == entry.key else { throw error }
                identities[id] = entry.key
            }
        }
        let pattern = try OrganizationDictionary.build(payload.organizations)
        return Loaded(entries: payload.organizations, expression: pattern, identities: identities)
    }
    static func install(_ url: URL) throws {
        let data = try read(url)
        _ = try decode(data)
        try PrivateStorage.write(data, to: file)
    }
}

// Only for application-owned state. A private staging directory protects bytes before rename.
enum PrivateStorage {
    static func write(_ data: Data, to target: URL) throws {
        let fm = FileManager.default
        let parent = target.deletingLastPathComponent()
        let permissions: [FileAttributeKey: Any] = [.posixPermissions: 0o700]
        try fm.createDirectory(at: parent, withIntermediateDirectories: true, attributes: permissions)
        let stage = parent.appendingPathComponent(".lr-" + UUID().uuidString, isDirectory: true)
        try fm.createDirectory(at: stage, withIntermediateDirectories: false, attributes: permissions)
        defer { try? fm.removeItem(at: stage) }
        let path = stage.appendingPathComponent("payload")
        try data.write(to: path, options: .withoutOverwriting)
        try fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: path.path)
        guard rename(path.path, target.path) == 0 else { throw Problem("Не удалось сохранить данные приложения.") }
    }
}

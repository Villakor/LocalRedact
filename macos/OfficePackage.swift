import Foundation

func localCommand(_ tool: String, _ args: [String], directory: URL? = nil, limit: Int = 0) throws -> Data {
    let process = Process()
    process.executableURL = URL(fileURLWithPath: "/usr/bin/" + tool)
    process.arguments = args
    process.currentDirectoryURL = directory
    let pipe = Pipe()
    process.standardOutput = pipe
    process.standardError = FileHandle.nullDevice
    // Ignore inherited ZIP/UNZIP options.
    process.environment = ["PATH": "/usr/bin:/bin", "LC_ALL": "C"]
    try process.run()
    try pipe.fileHandleForWriting.close()
    var result = Data()
    while let chunk = try pipe.fileHandleForReading.read(upToCount: 65_536), !chunk.isEmpty {
        if chunk.count > limit - result.count {
            process.terminate()
            process.waitUntilExit()
            throw Problem("Превышен допустимый размер данных.")
        }
        result.append(chunk)
    }
    process.waitUntilExit()
    guard process.terminationStatus == 0 else { throw Problem("Не удалось обработать файл системным инструментом.") }
    return result
}

extension XMLElement {
    var elements: [XMLElement] { (children ?? []).compactMap { $0 as? XMLElement } }
    func named(_ name: String) -> [XMLElement] { elements.filter { $0.localName == name } }
    func attribute(_ name: String) -> String? { attribute(forName: name)?.stringValue }
}

func packageXML(_ data: Data) throws -> XMLDocument {
    let text = try TextFile(data).text
    guard !text.localizedCaseInsensitiveContains("<!DOCTYPE"), !text.localizedCaseInsensitiveContains("<!ENTITY")
    else { throw Problem("Документ содержит объявление DTD или XML-сущностей.") }
    do { return try XMLDocument(data: data, options: [.nodeLoadExternalEntitiesNever, .nodePreserveAll]) }
    catch { throw Problem("Некорректный XML в документе.") }
}

struct ProcessedFile {
    let data: Data
    var unverified: [String] = []
    var notes: [String] = []
}

private let partName = regex(#"^(?:\[Content_Types\]\.xml|[A-Za-z0-9_.%+/-]+)$"#)

func temporaryFolder() throws -> URL {
    let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false,
                                            attributes: [.posixPermissions: 0o700])
    return folder
}

struct OfficePackage {
    let input: URL
    let parts: [String]

    init(_ input: URL) throws {
        self.input = input
        let listing = try localCommand("unzip", ["-Z", "-1", input.path], limit: 131_072)
        guard let names = String(data: listing, encoding: .utf8) else {
            throw Problem("Некорректные имена частей документа.")
        }
        let entries = names.split(separator: "\n").map(String.init)
        guard entries.count <= 512, Set(entries).count == entries.count,
              entries.allSatisfy({ name in
                  let components = name.split(separator: "/", omittingEmptySubsequences: true)
                  return !name.hasPrefix("/") && !name.contains("//") && !components.isEmpty
                      && !components.contains(".") && !components.contains("..")
                      && partName.firstMatch(in: name, range: NSRange(name.startIndex..., in: name)) != nil
              }) else {
            throw Problem("Архив документа содержит повреждённые или неподдерживаемые имена частей.")
        }
        parts = entries.filter { !$0.hasSuffix("/") }
    }

    func read(_ part: String, limit: Int) throws -> Data {
        guard parts.contains(part) else { throw Problem("В архиве отсутствует часть документа.") }
        let pattern = part.replacingOccurrences(of: "[", with: "[[]")
        return try localCommand("unzip", ["-p", input.path, pattern], limit: limit)
    }

    func resolve(_ target: String, relativeTo part: String) -> String? {
        guard let decoded = target.removingPercentEncoding, !decoded.contains(":"), !decoded.contains("\\"),
              !decoded.contains("#"), !decoded.contains("?") else { return nil }
        var path = decoded.hasPrefix("/") ? [] : part.split(separator: "/").dropLast().map(String.init)
        for component in decoded.split(separator: "/") {
            if component == ".." {
                guard !path.isEmpty else { return nil }
                path.removeLast()
            } else if component != "." {
                path.append(String(component))
            }
        }
        return path.joined(separator: "/")
    }

    func repack(_ updates: [String: Data], removing: Set<String> = [], extension ext: String) throws -> Data {
        let fm = FileManager.default
        let directory = try temporaryFolder()
        defer { try? fm.removeItem(at: directory) }
        let archive = directory.appendingPathComponent("result." + ext)
        try fm.copyItem(at: input, to: archive)
        // A Finder lock or read-only source mode must not prevent updates to our private copy.
        try fm.setAttributes([.posixPermissions: 0o600, .immutable: false], ofItemAtPath: archive.path)
        if !removing.isEmpty {
            _ = try localCommand("zip", ["-q", "-d", archive.path] + removing.sorted())
        }
        for (part, bytes) in updates {
            let target = directory.appendingPathComponent(part)
            try fm.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            try bytes.write(to: target)
        }
        _ = try localCommand("zip", ["-q", "-X", archive.path] + updates.keys.sorted(), directory: directory)
        let result = try OfficePackage(archive)
        guard Set(result.parts) == Set(parts).subtracting(removing) else { throw Problem("После записи изменился состав документа.") }
        for (part, bytes) in updates {
            guard try result.read(part, limit: bytes.count) == bytes else {
                throw Problem("Не удалось подтвердить сохранение изменений в документе.")
            }
        }
        return try Data(contentsOf: archive)
    }
}

func relationID(_ element: XMLElement) -> String? {
    let standard = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
    let strict = "http://purl.oclc.org/ooxml/officeDocument/relationships"
    return (element.attribute(forLocalName: "id", uri: standard)
            ?? element.attribute(forLocalName: "id", uri: strict))?.stringValue
}

func cleanOfficeProperties(_ root: XMLElement, redactor: Redactor) throws {
    let names: Set<String> = ["creator", "lastModifiedBy", "Company", "Manager", "title", "subject",
                              "description", "keywords", "category", "identifier", "HyperlinkBase"]
    for property in root.elements where names.contains(property.localName ?? "") {
        if let value = property.stringValue, !value.isEmpty {
            property.stringValue = try redactor.process(value, field: "organization")
        }
    }
}

func officeXMLWithDisplayLabels(_ document: XMLDocument, redactor: Redactor) throws -> Data {
    let serialized = try TextFile(document.xmlData)
    let data = try serialized.encode(redactor.displayLabels(in: serialized.text))
    _ = try packageXML(data)
    return data
}

func restoreOfficeValue(_ node: XMLNode, restorer: LabelRestorer) throws {
    guard let value = node.stringValue else { return }
    let restored = try restorer.text(value)
    if restored != value { node.stringValue = restored }
}

func restoreOffice(_ input: URL, extension ext: String, mainPart: String, rootName: String,
                   parts: NSRegularExpression, restorer: LabelRestorer,
                   update: (XMLElement, String) throws -> Void) throws -> Data {
    let package = try OfficePackage(input)
    guard [mainPart, "[Content_Types].xml", "_rels/.rels"].allSatisfy(package.parts.contains) else {
        throw Problem("В документе отсутствуют обязательные части.")
    }
    var remaining = 32 * 1024 * 1024
    var updates: [String: Data] = [:]
    for part in package.parts where parts.firstMatch(in: part, range: NSRange(part.startIndex..., in: part)) != nil {
        let original = try package.read(part, limit: min(remaining, 8 * 1024 * 1024))
        remaining -= original.count
        let document = try packageXML(original)
        guard let root = document.rootElement(), part != mainPart || root.localName == rootName else {
            throw Problem("Некорректная структура документа.")
        }
        let before = restorer.replaced
        try update(root, part)
        if restorer.replaced > before {
            let data = document.xmlData
            _ = try packageXML(data)
            updates[part] = data
        }
    }
    guard !updates.isEmpty else { return Data() }
    return try package.repack(updates, extension: ext)
}

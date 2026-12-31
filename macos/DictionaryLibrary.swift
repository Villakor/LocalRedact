import Foundation
import Combine

struct SavedDictionary: Codable, Identifiable, Equatable {
    var id = UUID()
    var name: String
    var text: String
    var enabled = true
}

private struct DictionaryState: Codable {
    var version = 1
    var draft = ""
    var dictionaries: [SavedDictionary] = []
}

final class DictionaryLibrary: ObservableObject {
    @Published var draft = "" { didSet { persist() } }
    @Published private(set) var dictionaries: [SavedDictionary] = []
    @Published private(set) var errorMessage: String?
    private let url: URL
    private var ready = false
    private var loadFailed = false

    init(url: URL? = nil) {
        self.url = url ?? FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("LocalRedactCommunity/Dictionaries-v1.json")
        defer { ready = true }
        guard FileManager.default.fileExists(atPath: self.url.path) else { return }
        do {
            let input = try FileHandle(forReadingFrom: self.url)
            defer { try? input.close() }
            let data = try input.read(upToCount: 2 * 1024 * 1024 + 1) ?? Data()
            guard data.count <= 2 * 1024 * 1024 else { throw Problem("Файл словарей превышает 2 МиБ.") }
            let saved = try JSONDecoder().decode(DictionaryState.self, from: data)
            guard saved.version == 1, saved.dictionaries.count <= 100,
                  Set(saved.dictionaries.map(\.id)).count == saved.dictionaries.count else {
                throw Problem("Формат библиотеки словарей не поддерживается.")
            }
            for item in saved.dictionaries { _ = try textDictionaryValues(item.text) }
            draft = saved.draft
            dictionaries = saved.dictionaries
        } catch {
            errorMessage = "Библиотека словарей не загружена. Исходный файл сохранён для проверки."
            // Keep a failed load from overwriting the stored library.
            loadFailed = true
        }
    }

    func effectiveValues() throws -> [String] {
        var values = Set(try textDictionaryValues(draft))
        for dictionary in dictionaries where dictionary.enabled {
            values.formUnion(try textDictionaryValues(dictionary.text))
        }
        try Redactor.validateDictionary(values)
        return values.sorted()
    }

    func save(id: UUID?, name: String, text: String) throws {
        let title = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !title.isEmpty, title.count <= 80 else { throw Problem("Введите название словаря до 80 символов.") }
        let values = try textDictionaryValues(text)
        guard !values.isEmpty else { throw Problem("Добавьте хотя бы одно значение.") }
        var updated = dictionaries
        if let id, let index = updated.firstIndex(where: { $0.id == id }) {
            updated[index].name = title
            updated[index].text = values.joined(separator: "\n")
        } else {
            guard updated.count < 100 else { throw Problem("Можно сохранить до 100 словарей.") }
            updated.append(SavedDictionary(name: title, text: values.joined(separator: "\n")))
        }
        try commit(updated)
    }

    func enable(_ id: UUID, _ enabled: Bool) throws {
        var updated = dictionaries
        guard let index = updated.firstIndex(where: { $0.id == id }) else { return }
        updated[index].enabled = enabled
        try commit(updated)
    }

    func delete(_ id: UUID) throws { try commit(dictionaries.filter { $0.id != id }) }

    private func commit(_ updated: [SavedDictionary]) throws {
        try write(DictionaryState(draft: draft, dictionaries: updated))
        dictionaries = updated
        errorMessage = nil
    }

    private func write(_ state: DictionaryState) throws {
        guard !loadFailed else { throw Problem("Файл библиотеки повреждён. Сохраните его копию и переместите перед созданием новой библиотеки.") }
        let bytes = try JSONEncoder().encode(state)
        guard bytes.count <= 2 * 1024 * 1024 else { throw Problem("Библиотека словарей превышает 2 МиБ.") }
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        try PrivateStorage.write(bytes, to: url)
    }

    private func persist() {
        guard ready else { return }
        do {
            try write(DictionaryState(draft: draft, dictionaries: dictionaries))
            errorMessage = nil
        } catch { errorMessage = "Не удалось сохранить словари. Проверьте доступ к папке приложения." }
    }
}

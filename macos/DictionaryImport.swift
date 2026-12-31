import Foundation

func loadDictionaryText(_ url: URL) throws -> String {
    let handle = try FileHandle(forReadingFrom: url)
    defer { try? handle.close() }
    let bytes = try handle.read(upToCount: maxInputBytes + 1) ?? Data()
    guard bytes.count <= maxInputBytes else { throw Problem("Размер файла словаря превышает 16 МиБ.") }
    return try TextFile(bytes).text
}

func mergeDictionary(_ current: String, with incoming: [String]) throws -> (text: String, added: Int) {
    var seen = Set(current.split(whereSeparator: \.isNewline).map(String.init))
    let added = incoming.map { $0.trimmingCharacters(in: .whitespaces) }.filter {
        !$0.isEmpty && seen.insert($0).inserted
    }
    try Redactor.validateDictionary(seen)
    guard !added.isEmpty else { return (current, 0) }
    let separator = current.isEmpty || current.last?.isNewline == true ? "" : "\n"
    return (current + separator + added.joined(separator: "\n"), added.count)
}

func textDictionaryValues(_ text: String) throws -> [String] {
    var entries = DictionaryColumn()
    text.enumerateLines { line, stop in
        entries.add(line)
        stop = entries.hasUnsupportedValue || entries.values.count > Redactor.dictionaryLimit
    }
    return try entries.validatedValues(allowEmpty: true)
}

struct DictionaryColumn: Sendable {
    var heading = ""
    private(set) var values: [String] = []
    private var seen: Set<String> = []
    private(set) var hasUnsupportedValue = false

    mutating func add(_ raw: String) {
        let value = raw.trimmingCharacters(in: .whitespaces)
        guard !value.isEmpty, !hasUnsupportedValue, values.count <= Redactor.dictionaryLimit else { return }
        guard value.utf8.count <= 512, !value.contains(where: \.isNewline) else {
            hasUnsupportedValue = true
            return
        }
        if seen.insert(value).inserted { values.append(value) }
    }

    func validatedValues(allowEmpty: Bool = false) throws -> [String] {
        guard !hasUnsupportedValue else {
            throw Problem("В словаре есть многострочное значение или значение длиннее 512 байт.")
        }
        guard allowEmpty || !values.isEmpty else { throw Problem("В столбце нет значений для словаря.") }
        try Redactor.validateDictionary(seen)
        return values
    }
}

func dictionaryColumns(_ text: String, delimiter: CSVDelimiter, header: Bool) throws -> [DictionaryColumn] {
    var columns: [DictionaryColumn] = []
    try forEachCSVField(in: text, delimiter: delimiter) { row, column, _, value, _ in
        guard column < 512 else { throw Problem("В CSV словаря поддерживается до 512 столбцов.") }
        if column == columns.count { columns.append(DictionaryColumn()) }
        if row == 0 && header {
            columns[column].heading = String(value.prefix(80)).replacingOccurrences(of: "\n", with: " ")
        } else {
            columns[column].add(value)
        }
    }
    return columns
}

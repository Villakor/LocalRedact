import AppKit
import SwiftUI

private typealias ViewState<Value> = SwiftUI.State<Value>
import UniformTypeIdentifiers

struct DictionaryLibraryView: View {
    @EnvironmentObject var library: DictionaryLibrary
    @Environment(\.dismiss) private var dismiss
    @ViewState private var selection: UUID?
    @ViewState private var name = ""
    @ViewState private var text = ""
    @ViewState private var query = ""
    @ViewState private var message: String?
    @ViewState private var csv: String?
    @ViewState private var delimiter: CSVDelimiter = .comma
    @ViewState private var header = true
    @ViewState private var columns: [DictionaryColumn] = []
    @ViewState private var column = 0
    @ViewState private var deleting = false
    @ViewState private var pendingSelection: UUID?
    @ViewState private var confirmSwitch = false

    private var dirty: Bool {
        if let item = library.dictionaries.first(where: { $0.id == selection }) {
            return item.name != name || item.text != text
        }
        return !name.isEmpty || !text.isEmpty
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Мои словари").font(.title2.bold())
                Spacer()
                Button("Закрыть") { switchTo(nil, closing: true) }
            }
            Text("Включённые словари и рабочее поле применяются совместно. Общий лимит — 500 уникальных значений.")
                .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HSplitView {
                VStack(alignment: .leading) {
                    TextField("Поиск по названиям и значениям", text: $query)
                    ScrollView {
                        VStack(alignment: .leading) {
                            ForEach(library.dictionaries.filter {
                                query.isEmpty || $0.name.localizedCaseInsensitiveContains(query) || $0.text.localizedCaseInsensitiveContains(query)
                            }) { item in
                                HStack {
                                    Toggle("", isOn: Binding(get: {
                                        library.dictionaries.first(where: { $0.id == item.id })?.enabled ?? false
                                    }, set: { value in attempt { try library.enable(item.id, value) } }))
                                    .labelsHidden().accessibilityLabel("Включить " + item.name)
                                    Button(item.name) { switchTo(item.id) }
                                        .buttonStyle(.borderless)
                                        .fontWeight(selection == item.id ? .bold : .regular)
                                    Spacer()
                                }.padding(5)
                                .background(selection == item.id ? Color.accentColor.opacity(0.12) : Color.clear)
                            }
                        }
                    }
                    Button("Новый словарь") { switchTo(nil) }
                }.frame(minWidth: 230, idealWidth: 260)
                VStack(alignment: .leading, spacing: 10) {
                    TextField("Название словаря", text: $name)
                    TextEditor(text: $text).font(.system(.body, design: .monospaced))
                        .border(Color.secondary.opacity(0.3)).accessibilityLabel("Значения словаря")
                    HStack {
                        Button("Импорт TXT / CSV…") { importFile() }
                        Button("Экспорт TXT…") { exportFile() }.disabled(text.isEmpty)
                    }
                    HStack {
                        Button("Сохранить словарь") {
                            attempt {
                                try library.save(id: selection, name: name, text: text)
                                if selection == nil { selection = library.dictionaries.last?.id }
                                if let item = library.dictionaries.first(where: { $0.id == selection }) { text = item.text }
                                message = "Словарь сохранён"
                            }
                        }.buttonStyle(.borderedProminent)
                        Spacer()
                        Button("Удалить…") { deleting = true }.disabled(selection == nil)
                    }
                }.frame(minWidth: 350)
            }
            if let error = library.errorMessage { Text(error).foregroundStyle(.red) }
            if let message { Text(message).textSelection(.enabled) }
        }.padding(22).frame(minWidth: 760, minHeight: 480)
        .interactiveDismissDisabled(dirty)
        .confirmationDialog("Удалить выбранный словарь?", isPresented: $deleting) {
            Button("Удалить", role: .destructive) {
                if let selection { attempt { try library.delete(selection); load(nil) } }
            }
        }
        .confirmationDialog("Есть несохранённые изменения", isPresented: $confirmSwitch) {
            Button("Сохранить и продолжить") {
                attempt {
                    try library.save(id: selection, name: name, text: text)
                    finishSwitch()
                }
            }
            Button("Отбросить изменения", role: .destructive) { finishSwitch() }
            Button("Продолжить редактирование", role: .cancel) { }
        }
        .sheet(isPresented: Binding(get: { csv != nil }, set: { if !$0 { csv = nil } })) {
            VStack(alignment: .leading, spacing: 14) {
                Text("Импорт столбца CSV").font(.headline)
                Picker("Разделитель", selection: $delimiter) {
                    ForEach(CSVDelimiter.allCases) { Text($0.title).tag($0) }
                }
                Toggle("Первая строка — заголовки", isOn: $header)
                Picker("Столбец", selection: $column) {
                    ForEach(columns.indices, id: \.self) { index in
                        Text(columns[index].heading.isEmpty ? "Столбец \(index + 1)" : columns[index].heading).tag(index)
                    }
                }
                HStack {
                    Button("Добавить в редактор") {
                        attempt {
                            guard columns.indices.contains(column) else { throw Problem("Выберите столбец.") }
                            text = try mergeDictionary(text, with: columns[column].validatedValues()).text
                            csv = nil
                        }
                    }.disabled(!columns.indices.contains(column))
                    Button("Отмена") { csv = nil }
                }
                if let message { Text(message) }
            }.padding(24).frame(width: 440)
            .onAppear { parseCSV() }
            .onChange(of: delimiter) { _ in parseCSV() }
            .onChange(of: header) { _ in parseCSV() }
        }
    }

    @ViewState private var closing = false

    private func switchTo(_ id: UUID?, closing: Bool = false) {
        guard closing || id != selection || selection == nil else { return }
        pendingSelection = id
        self.closing = closing
        if dirty { confirmSwitch = true } else { finishSwitch() }
    }

    private func finishSwitch() {
        if closing { NSApp.keyWindow?.performClose(nil) } else { load(pendingSelection) }
        closing = false
    }

    private func load(_ id: UUID?) {
        selection = id
        let item = library.dictionaries.first { $0.id == id }
        name = item?.name ?? ""
        text = item?.text ?? ""
        message = nil
    }

    private func attempt(_ action: () throws -> Void) {
        do { try action() } catch { message = (error as? Problem)?.message ?? "Не удалось сохранить изменения или прочитать файл." }
    }

    private func parseCSV() {
        columns = []
        column = 0
        attempt { columns = try dictionaryColumns(csv ?? "", delimiter: delimiter, header: header) }
    }

    private func importFile() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.plainText, .commaSeparatedText]
        guard panel.runModal() == .OK, let url = panel.url else { return }
        attempt {
            let incoming = try loadDictionaryText(url)
            if url.pathExtension.lowercased() == "csv" { csv = incoming }
            else { text = try mergeDictionary(text, with: textDictionaryValues(incoming)).text }
        }
    }

    private func exportFile() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.plainText]
        panel.nameFieldStringValue = "dictionary.txt"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        attempt { try Data(try textDictionaryValues(text).joined(separator: "\n").utf8).write(to: url, options: .atomic) }
    }
}

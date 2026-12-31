import AppKit
import SwiftUI
import UniformTypeIdentifiers

private typealias ViewState<Value> = SwiftUI.State<Value>

@main
struct LocalRedactApp: App {
    @StateObject private var settings = DictionaryLibrary()
    private let version = Community.version

    init() {
        do { try DataClassifier.validate() } catch {
            let alert = NSAlert()
            alert.messageText = "Классификатор недоступен. Переустановите приложение."
            alert.runModal()
            exit(1)
        }
        if case .failure = RulePackage.active {
            let alert = NSAlert()
            alert.messageText = "Пакет правил не загружен. Обработка остановлена."
            alert.informativeText = "Исправьте organization.json или отключите пакет и запустите программу снова."
            alert.addButton(withTitle: "Завершить")
            alert.addButton(withTitle: "Отключить пакет")
            if alert.runModal() == .alertSecondButtonReturn {
                do { try FileManager.default.removeItem(at: RulePackage.file) }
                catch { NSAlert(error: error).runModal() }
            }
            exit(1)
        }
    }

    var body: some Scene {
        Window("LocalRedact Community \(version) · \(RulePackage.status)", id: "main") {
            MainView(dictionary: $settings.draft).environmentObject(settings).frame(minWidth: 760, minHeight: 680)
        }
        .defaultSize(width: 850, height: 780)

        Window("Обезличивание текста · LocalRedact Community \(version)", id: "text-redaction") {
            TextReviewView().environmentObject(settings)
                .frame(minWidth: 800, minHeight: 590)
        }
        .defaultSize(width: 980, height: 680)

        Window("Быстрый старт", id: "guide") { CommunityGuide() }
            .defaultSize(width: 620, height: 720)

        Window("Классификатор", id: "classifier") { ClassifierView() }
            .defaultSize(width: 640, height: 560)

        Window("Мои словари · LocalRedact Community \(version)", id: "dictionaries") {
            DictionaryLibraryView().environmentObject(settings)
        }
        .defaultSize(width: 840, height: 560)

        Window("Восстановление данных · LocalRedact Community \(version)", id: "restore") {
            RestoreView().frame(minWidth: 700)
        }
        .defaultSize(width: 780, height: 650)
    }
}

private struct MainView: View {
    @Environment(\.openWindow) private var openWindow
    @Binding var dictionary: String
    @EnvironmentObject private var library: DictionaryLibrary
    @ViewState private var sources: [URL] = []
    @ViewState private var destination: URL?
    @ViewState private var delimiter: CSVDelimiter = .comma
    @ViewState private var header = true
    @ViewState private var reversible = false
    @ViewState private var restorePassword = ""
    @ViewState private var busy = false
    @ViewState private var work: WorkControl?
    @ViewState private var progress = WorkProgress(stage: "Подготовка")
    @ViewState private var operationID = UUID()
    @ViewState private var result: BatchResult?
    @ViewState private var errorMessage: String?
    @ViewState private var showModel = false
    @ViewState private var dictionaryCSV: DictionaryCSVFile?
    @ViewState private var importingDictionary = false
    @ViewState private var dictionaryNotice: String?
    @ViewState private var dictionaryError: String?
    @ViewState private var reviewURL: ReviewSource?
    @ViewState private var reviews: [String: FileReviewDecision] = [:]


    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 4) {
                    HStack {
                        Text("Обезличивание файлов").font(.largeTitle.weight(.semibold))
                        Button("Быстрый старт") { openWindow(id: "guide") }.buttonStyle(.link)
                    }
                    Text("Локальная обработка · TXT, LOG, CSV, JSON, XLSX, DOC, DOCX, PDF")
                        .foregroundStyle(.secondary)
                }
                Spacer()
                VStack(alignment: .trailing, spacing: 8) {
                    Button("Обезличить текст…") { openWindow(id: "text-redaction") }
                    Button("Восстановить данные…") { openWindow(id: "restore") }
                }
            }
            Divider()
            Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 12) {
                GridRow {
                    Button("Выбрать файлы или папки…") { selectSources() }
                    Text(sources.isEmpty ? "Источники не выбраны" : "Выбрано элементов — \(sources.count)")
                        .help(sources.map(\.path).joined(separator: "\n"))
                        .lineLimit(1)
                }
                GridRow {
                    Button("Папка сохранения…") { selectDestination() }
                    Text(destination?.path ?? "Папка не выбрана")
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .help(destination?.path ?? "")
                }
            }
            HStack(spacing: 20) {
                Picker("Разделитель CSV", selection: $delimiter) {
                    ForEach(CSVDelimiter.allCases) { Text($0.title).tag($0) }
                }.fixedSize()
                Toggle("Первая строка CSV и XLSX — заголовки", isOn: $header)
            }
            VStack(alignment: .leading, spacing: 4) {
                Toggle("Сохранить возможность восстановления", isOn: $reversible).disabled(busy)
                if reversible {
                    SecureField("Пароль восстановления (от 8 символов)", text: $restorePassword)
                        .frame(maxWidth: 330).disabled(busy)
                    Text("Карта замен хранится на этом Mac. При внешнем редактировании оставьте метки целиком. PDF в этом режиме пропускаются.")
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            VStack(alignment: .leading, spacing: 7) {
                HStack {
                    Text("Рабочий словарь").font(.headline)
                    Spacer()
                    Button("Классификатор") { openWindow(id: "classifier") }
                    Menu("Пакет") {
                        Text(RulePackage.status)
                        Button("Подключить JSON…") { changePackage(remove: false) }
                        Button("Отключить") { changePackage(remove: true) }
                    }.fixedSize().disabled(busy)
                    Button("Мои словари…") { openWindow(id: "dictionaries") }
                    Button("Импорт словаря…") { selectDictionary() }.disabled(importingDictionary)
                    Button("Локальная модель…") { showModel = true }
                }
                Text("Одно значение на строку. Поле сохраняется между запусками и дополняет включённые словари.")
                    .foregroundStyle(.secondary)
                TextEditor(text: $dictionary)
                    .font(.system(.body, design: .monospaced))
                    .frame(minHeight: 85, maxHeight: 140)
                    .border(Color.secondary.opacity(0.25))
                    .accessibilityLabel("Словарь замен")
                if let dictionaryError {
                    Text(dictionaryError).foregroundStyle(.red).textSelection(.enabled)
                } else if let dictionaryNotice {
                    Text(dictionaryNotice).foregroundStyle(.secondary)
                }
            }
            if let message = library.errorMessage { Text(message).foregroundStyle(.red) }
            HStack {
                Button("Просмотреть файл…") { selectReview() }.disabled(busy)
                Text("Файлов с решениями — \(reviews.count)").foregroundStyle(.secondary)
                if !reviews.isEmpty { Button("Сбросить решения") { reviews = [:] }.disabled(busy) }
            }
            HStack(spacing: 12) {
                Button("Обезличить и проверить") { runBatch() }
                    .keyboardShortcut(.defaultAction)
                    .buttonStyle(.borderedProminent)
                    .disabled(sources.isEmpty || destination == nil || busy || (reversible && restorePassword.count < 8))
                if busy {
                    ProgressView().controlSize(.small)
                    Text("Обработка файлов…").foregroundStyle(.secondary)
                }
                Spacer()
                if let result {
                    Button("Показать результат") { NSWorkspace.shared.activateFileViewerSelecting([result.folder]) }
                }
            }
            if let errorMessage {
                Text(errorMessage).foregroundStyle(.red).textSelection(.enabled)
            }
            if let result {
                ScrollView {
                    Text(result.report)
                        .font(.system(.caption, design: .monospaced))
                        .textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                .frame(minHeight: 70)
            } else {
                Spacer(minLength: 0)
            }
        }
        .disabled(busy)
        .safeAreaInset(edge: .bottom) {
            if busy { ProgressControls(progress: progress) { work?.cancel() }.padding(12) }
        }
        .padding(26)
        .onDisappear { work?.cancel() }
        .onChange(of: dictionary) { _ in reviews = [:] }
        .onChange(of: delimiter) { _ in reviews = [:] }
        .onChange(of: header) { _ in reviews = [:] }
        .onReceive(library.$dictionaries) { _ in reviews = [:] }
        .onChange(of: reversible) { enabled in if !enabled { restorePassword = "" } }
        .sheet(item: $reviewURL) { source in
            FileReviewView(url: source.url, options: source.options,
                           initial: reviews[source.url.standardizedFileURL.path]) { decision in
                guard (try? library.effectiveValues()) == source.options.literals else {
                    errorMessage = "Словари изменились во время просмотра. Откройте просмотр файла повторно."
                    return
                }
                reviews[source.url.standardizedFileURL.path] = decision
                let covered = sources.contains { existing in
                    existing.standardizedFileURL == source.url.standardizedFileURL ||
                    ((try? existing.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true &&
                     source.url.standardizedFileURL.pathComponents.starts(with: existing.standardizedFileURL.pathComponents))
                }
                if !covered { sources.append(source.url) }
            }
        }
        .sheet(item: $dictionaryCSV) { file in
            DictionaryCSVView(file: file, delimiter: delimiter, header: header) { values in
                try addDictionaryValues(values)
                dictionaryCSV = nil
            }
        }
        .sheet(isPresented: $showModel) {
            ModelView { values in
                let existing = Set(dictionary.split(whereSeparator: \.isNewline).map(String.init))
                let added = values.filter { !existing.contains($0) }
                if !added.isEmpty {
                    if !dictionary.isEmpty && dictionary.last?.isNewline != true { dictionary += "\n" }
                    dictionary += added.joined(separator: "\n")
                }
                showModel = false
            }
        }
    }

    private func changePackage(remove: Bool) {
        let notice = NSAlert()
        do {
            if remove {
                try FileManager.default.removeItem(at: RulePackage.file)
            } else {
                let panel = NSOpenPanel()
                panel.allowedContentTypes = [.json]
                guard panel.runModal() == .OK, let url = panel.url else { return }
                try RulePackage.install(url)
            }
            notice.messageText = "Перезапустите программу для применения изменений."
            notice.informativeText = "До перезапуска действуют прежние правила."
        } catch {
            notice.messageText = "Не удалось изменить пакет. Проверьте формат и доступ к файлу."
        }
        notice.runModal()
    }

    private func addDictionaryValues(_ values: [String]) throws {
        let merged = try mergeDictionary(dictionary, with: values)
        dictionary = merged.text
        dictionaryNotice = merged.added == 0 ? "Новых значений для словаря нет." : "Добавлено значений в словарь — \(merged.added)"
    }

    private func selectDictionary() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowedContentTypes = [.plainText, .commaSeparatedText]
        panel.message = "Выберите TXT со значениями по одному на строку или CSV."
        panel.begin { response in
            guard response == .OK, let url = panel.url else { return }
            let fileType = url.pathExtension.lowercased()
            dictionaryNotice = nil
            dictionaryError = nil
            guard ["txt", "csv"].contains(fileType) else {
                dictionaryError = "Выберите словарь в формате TXT или CSV."
                return
            }
            importingDictionary = true
            Task {
                defer { importingDictionary = false }
                do {
                    let text = try await Task.detached(priority: .userInitiated) { try loadDictionaryText(url) }.value
                    if fileType == "csv" {
                        dictionaryCSV = DictionaryCSVFile(text: text)
                    } else {
                        let values = try await Task.detached(priority: .userInitiated) { try textDictionaryValues(text) }.value
                        try addDictionaryValues(values)
                    }
                } catch {
                    dictionaryError = (error as? Problem)?.message ?? "Не удалось открыть словарь."
                }
            }
        }
    }

    private func selectSources() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = true
        panel.resolvesAliases = false
        if panel.runModal() == .OK { sources = panel.urls }
    }

    private func selectDestination() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        if panel.runModal() == .OK { destination = panel.url }
    }

    private func selectReview() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = false
        panel.allowedContentTypes = ["txt", "log", "csv", "json", "xlsx", "doc", "docx", "pdf"].compactMap { UTType(filenameExtension: $0) }
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            reviewURL = ReviewSource(url: url, options: Options(literals: try library.effectiveValues(),
                                                               delimiter: delimiter, header: header))
        } catch { errorMessage = (error as? Problem)?.message ?? "Не удалось прочитать словари." }
    }

    private func runBatch() {
        guard let destination else { return }
        let selected = sources
        let values: [String]
        do { values = try library.effectiveValues() }
        catch { errorMessage = (error as? Problem)?.message ?? "Не удалось прочитать словари."; return }
        let options = Options(literals: values, delimiter: delimiter, header: header,
                              restorePassword: reversible ? restorePassword : nil, reviews: reviews)
        busy = true
        result = nil
        errorMessage = nil
        let id = UUID()
        operationID = id
        let control = WorkControl { update in
            Task { @MainActor in if operationID == id { progress = update } }
        }
        work = control
        Task {
            defer { busy = false; work = nil }
            do {
                result = try await Task.detached(priority: .userInitiated) {
                    try processBatch(selected, destination: destination, options: options, control: control)
                }.value
            } catch is WorkCancelled {
                errorMessage = "Обработка отменена. Подготовленные копии удалены."
            } catch {
                errorMessage = (error as? Problem)?.message ?? "Не удалось создать папку результатов или открыть источник."
            }
        }
    }
}

private struct DictionaryCSVFile: Identifiable {
    let id = UUID()
    let text: String
}

private struct DictionaryCSVView: View {
    private struct Layout: Equatable, Sendable {
        var delimiter: CSVDelimiter
        var header: Bool
    }

    @Environment(\.dismiss) private var dismiss
    let file: DictionaryCSVFile
    let add: ([String]) throws -> Void
    @ViewState private var layout: Layout
    @ViewState private var parsedLayout: Layout?
    @ViewState private var columns: [DictionaryColumn] = []
    @ViewState private var column = 0
    @ViewState private var errorMessage: String?

    init(file: DictionaryCSVFile, delimiter: CSVDelimiter, header: Bool, add: @escaping ([String]) throws -> Void) {
        self.file = file
        self.add = add
        _layout = ViewState(initialValue: Layout(delimiter: delimiter, header: header))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Импорт словаря из CSV").font(.title2.weight(.semibold))
            Picker("Разделитель", selection: $layout.delimiter) {
                ForEach(CSVDelimiter.allCases) { Text($0.title).tag($0) }
            }
            Toggle("Первая строка — заголовки", isOn: $layout.header)
            if parsedLayout != layout {
                ProgressView().controlSize(.small)
            } else if !columns.isEmpty {
                Picker("Столбец со значениями", selection: $column) {
                    ForEach(columns.indices, id: \.self) { index in
                        let name = columns[index].heading
                        Text(name.isEmpty ? "Столбец \(index + 1)" : "\(index + 1). \(name)").tag(index)
                    }
                }
            }
            if let errorMessage {
                Text(errorMessage).foregroundStyle(.red)
            }
            HStack {
                Spacer()
                Button("Отмена") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Добавить в словарь") { addColumn() }
                    .buttonStyle(.borderedProminent)
                    .disabled(parsedLayout != layout || !columns.indices.contains(column))
            }
        }
        .padding(24)
        .frame(width: 475)
        .task(id: layout) { await parse(layout) }
        .onChange(of: column) { _ in errorMessage = nil }
    }

    private func parse(_ layout: Layout) async {
        let text = file.text
        let result = await Task.detached(priority: .userInitiated) {
            Result { try dictionaryColumns(text, delimiter: layout.delimiter, header: layout.header) }
        }.value
        guard !Task.isCancelled else { return }
        switch result {
        case .success(let parsed):
            columns = parsed
            column = 0
            errorMessage = parsed.isEmpty ? "В CSV нет значений." : nil
        case .failure(let error):
            columns = []
            errorMessage = (error as? Problem)?.message ?? "Не удалось разобрать CSV."
        }
        parsedLayout = layout
    }

    private func addColumn() {
        guard parsedLayout == layout, columns.indices.contains(column) else { return }
        do {
            try add(columns[column].validatedValues())
        } catch {
            errorMessage = (error as? Problem)?.message ?? "Не удалось добавить значения в словарь."
        }
    }
}

private struct ModelView: View {
    @Environment(\.dismiss) private var dismiss
    let add: ([String]) -> Void
    @ViewState private var server: ModelServer = .lmStudio
    @ViewState private var model = ""
    @ViewState private var excerpt = ""
    @ViewState private var suggestions: [String] = []
    @ViewState private var selected: Set<String> = []
    @ViewState private var notice = ""
    @ViewState private var busy = false

    var body: some View {
        VStack(alignment: .leading, spacing: 13) {
            Text("Поиск значений локальной моделью").font(.title2.weight(.semibold))
            Text("Запустите локальную модель и отключите облачные функции сервера. Для конфиденциального фрагмента работайте с отключённым интернетом.")
                .foregroundStyle(.secondary)
            HStack {
                Picker("Сервер", selection: $server) {
                    ForEach(ModelServer.allCases) { Text($0.rawValue).tag($0) }
                }
                TextField("Идентификатор модели", text: $model)
            }
            Text("Фрагмент для анализа")
            TextEditor(text: $excerpt)
                .font(.system(.body, design: .monospaced))
                .frame(height: 95)
                .border(Color.secondary.opacity(0.25))
                .accessibilityLabel("Фрагмент для анализа")
            HStack {
                Button("Найти значения на этом Mac") { request() }
                    .disabled(busy || excerpt.isEmpty || model.isEmpty)
                if busy { ProgressView().controlSize(.small) }
                Text(notice).foregroundStyle(.secondary)
            }
            if !suggestions.isEmpty {
                Text("Отметьте значения для словаря").font(.headline)
                ScrollView {
                    VStack(alignment: .leading, spacing: 6) {
                        ForEach(suggestions, id: \.self) { value in
                            Toggle(value, isOn: Binding(get: { selected.contains(value) }, set: { enabled in
                                if enabled { selected.insert(value) } else { selected.remove(value) }
                            }))
                            .toggleStyle(.checkbox)
                        }
                    }.frame(maxWidth: .infinity, alignment: .leading)
                }.frame(height: 105)
            }
            HStack {
                Spacer()
                Button("Закрыть") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Добавить в словарь") { add(selected.sorted()) }
                    .buttonStyle(.borderedProminent)
                    .disabled(selected.isEmpty || busy)
            }
        }
        .padding(24)
        .frame(width: 590)
    }

    private func request() {
        let provider = server
        let id = model.trimmingCharacters(in: .whitespacesAndNewlines)
        let sample = excerpt
        selected = []
        suggestions = []
        busy = true
        notice = ""
        Task {
            defer { busy = false }
            do {
                suggestions = try await Task.detached(priority: .userInitiated) {
                    try modelSuggestions(server: provider, model: id, excerpt: sample)
                }.value
                if suggestions.isEmpty { notice = "Совпадений во фрагменте нет." }
            } catch {
                notice = (error as? Problem)?.message ?? "Не удалось получить ответ локальной модели."
            }
        }
    }
}


private struct ReviewSource: Identifiable {
    let id = UUID()
    let url: URL
    let options: Options
}

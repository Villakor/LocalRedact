import SwiftUI
import AppKit
import UniformTypeIdentifiers

private typealias ViewState<Value> = SwiftUI.State<Value>

struct ProgressControls: View {
    let progress: WorkProgress
    let cancel: () -> Void
    @ViewState private var stopping = false

    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 5) {
                Text(stopping ? "Завершение текущей операции…" : progress.stage).lineLimit(2)
                if let saved = progress.savedFiles { Text("Сохранено файлов — " + String(saved)).font(.caption).foregroundStyle(.secondary) }
                if progress.total > 0 {
                    ProgressView(value: Double(progress.completed), total: Double(max(1, progress.total)))
                    Text("\(ByteCountFormatter.string(fromByteCount: progress.completed, countStyle: .file)) из \(ByteCountFormatter.string(fromByteCount: progress.total, countStyle: .file))")
                        .font(.caption).foregroundStyle(.secondary)
                } else { ProgressView().controlSize(.small) }
            }.frame(maxWidth: .infinity, alignment: .leading)
            Button(stopping ? "Остановка…" : "Отменить") { stopping = true; cancel() }.disabled(stopping)
        }
    }
}

struct RestoreView: View {
    @ViewState private var source: URL?
    @ViewState private var destination: URL?
    @ViewState private var delimiter: CSVDelimiter = .comma
    @ViewState private var password = ""
    @ViewState private var sessions: [RestoreSession] = []
    @ViewState private var selectedSession = ""
    @ViewState private var selectedBaseline = ""
    @ViewState private var audit: RestoreAudit?
    @ViewState private var acknowledged = false
    @ViewState private var busy = false
    @ViewState private var work: WorkControl?
    @ViewState private var progress = WorkProgress(stage: "Подготовка")
    @ViewState private var result: RestoreResult?
    @ViewState private var errorMessage: String?

    private var warnings: Bool {
        guard let audit else { return false }
        return !audit.unknown.isEmpty || !audit.damaged.isEmpty || !audit.missing.isEmpty || audit.legacyMap
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Проверка и восстановление").font(.title.bold())
            Text("Сначала проверьте метки в файле после внешнего редактирования. Сохранившиеся метки можно заменить исходными значениями.")
                .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 12) {
                GridRow {
                    Button("Выбрать файл…") { choose(folder: false) }
                    Text(source?.lastPathComponent ?? "Файл не выбран").lineLimit(1)
                }
                GridRow {
                    Button("Папка сохранения…") { choose(folder: true) }
                    Text(destination?.path ?? "Папка не выбрана").lineLimit(1).truncationMode(.middle)
                }
            }.disabled(busy)
            HStack {
                SecureField("Пароль восстановления", text: $password)
                if source?.pathExtension.lowercased() == "csv" {
                    Picker("Разделитель CSV", selection: $delimiter) {
                        ForEach(CSVDelimiter.allCases) { Text($0.title).tag($0) }
                    }.fixedSize()
                }
            }.disabled(busy)
            Picker("Карта запуска", selection: $selectedSession) {
                Text("Определить по меткам").tag("")
                ForEach(sessions) { session in
                    Text(session.date.formatted(date: .numeric, time: .shortened) + " · " + session.id.suffix(8)).tag(session.id)
                }
            }.disabled(busy)
            if let audit {
                if audit.baselines.count > 1 {
                    Picker("Исходная обезличенная копия", selection: $selectedBaseline) {
                        Text("Определить по меткам").tag("")
                        ForEach(audit.baselines, id: \.self) { Text($0).tag($0) }
                    }.disabled(busy)
                }
                ScrollView {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Сохранившихся известных меток — \(audit.known)")
                        if let baseline = audit.baseline { Text("Сравнение с " + baseline).foregroundStyle(.secondary) }
                        if audit.baselineRequired { Text("Выберите исходную копию и повторите проверку.").foregroundStyle(.orange) }
                        if audit.foreignBatches { Text("Есть метки других запусков. Разделите наборы перед восстановлением.").foregroundStyle(.red) }
                        if audit.unknown.count > 50 || audit.damaged.count > 50 || audit.missing.count > 50 {
                            Text("В каждом списке показаны первые 50 значений. Счётчики учитывают полный файл.").font(.caption)
                        }
                        if audit.legacyMap { Text("У этой карты нет истории меток по файлам. Исчезнувшие метки можно сравнивать для новых запусков версии 0.8.0.").foregroundStyle(.secondary) }
                        if !audit.unknown.isEmpty {
                            Text("Неизвестные метки — \(audit.unknown.count)").font(.headline)
                            ForEach(Array(audit.unknown.prefix(50)), id: \.self) { Text($0).textSelection(.enabled) }
                        }
                        if !audit.damaged.isEmpty {
                            Text("Возможные повреждённые метки — \(audit.damaged.count)").font(.headline)
                            ForEach(Array(audit.damaged.prefix(50)), id: \.self) { Text($0).textSelection(.enabled) }
                        }
                        if !audit.missing.isEmpty {
                            Text("Исчезнувшие вхождения — \(audit.missing.reduce(0) { $0 + $1.count })").font(.headline)
                            Text("Фрагмент мог быть удалён при редактировании. Проверьте контекст перед восстановлением.").foregroundStyle(.secondary)
                            ForEach(Array(audit.missing.prefix(50))) { item in
                                Text(item.label + " · " + String(item.count)).font(.system(.body, design: .monospaced))
                                Text("Пример исходного контекста · " + item.context).font(.caption).textSelection(.enabled)
                            }
                        }
                    }.frame(maxWidth: .infinity, alignment: .leading)
                }.frame(minHeight: 120, maxHeight: 280)
                if warnings {
                    Toggle("Проверил замечания. Восстановить сохранившиеся известные метки.", isOn: $acknowledged).disabled(busy)
                }
            }
            HStack {
                Button("Проверить метки") { inspect() }.disabled(source == nil || password.count < 8 || busy)
                Button("Восстановить и сохранить") { restore() }
                    .buttonStyle(.borderedProminent)
                    .disabled(destination == nil || audit?.mayRestore != true || (warnings && !acknowledged) || busy || password.count < 8 || selectedBaseline != (audit?.baseline ?? ""))
                Spacer()
                if let result {
                    Button("Показать результат") { NSWorkspace.shared.activateFileViewerSelecting([result.url]) }
                }
            }
            if busy { ProgressControls(progress: progress) { work?.cancel() } }
            if let result { Text("Восстановлено меток — \(result.replaced). Неизвестных — \(result.unknown).") }
            if let errorMessage { Text(errorMessage).foregroundStyle(.red).textSelection(.enabled) }
        }.padding(24).frame(minWidth: 700, minHeight: 470)
        .onAppear { sessions = RestoreStore.sessions() }
        .onChange(of: password) { _ in if !busy { invalidate() } }
        .onChange(of: delimiter) { _ in invalidate() }
        .onChange(of: selectedSession) { value in
            if value != audit?.batchID { invalidate() }
        }
        .onChange(of: selectedBaseline) { value in
            if value != (audit?.baseline ?? "") {
                acknowledged = false
                errorMessage = "Исходная копия изменена. Повторите проверку."
            }
        }
        .onDisappear { work?.cancel(); password = "" }
    }

    private func invalidate() { audit = nil; acknowledged = false; result = nil; errorMessage = nil }

    private func choose(folder: Bool) {
        let panel = NSOpenPanel()
        panel.canChooseFiles = !folder
        panel.canChooseDirectories = folder
        panel.canCreateDirectories = folder
        if !folder { panel.allowedContentTypes = restoreExtensions.sorted().compactMap { UTType(filenameExtension: $0) } }
        guard panel.runModal() == .OK else { return }
        if folder { destination = panel.url }
        else { source = panel.url; selectedBaseline = ""; invalidate(); sessions = RestoreStore.sessions() }
    }

    private func control() -> WorkControl {
        let control = WorkControl { update in Task { @MainActor in progress = update } }
        work = control
        return control
    }

    private func inspect() {
        guard let source else { return }
        let secret = password
        let separator = delimiter
        let session = selectedSession.isEmpty ? nil : selectedSession
        let baseline = selectedBaseline.isEmpty ? nil : selectedBaseline
        busy = true; errorMessage = nil; result = nil; acknowledged = false
        let control = control()
        Task {
            defer { busy = false; work = nil }
            do {
                let value = try await Task.detached(priority: .userInitiated) {
                    try inspectRestore(source, delimiter: separator, password: secret,
                                       batchID: session, baseline: baseline, control: control)
                }.value
                audit = value
                selectedSession = value.batchID
                selectedBaseline = value.baseline ?? ""
            } catch { audit = nil; errorMessage = error.localizedDescription }
        }
    }

    private func restore() {
        guard let source, let destination, let audit, audit.mayRestore,
              !warnings || acknowledged, selectedBaseline == (audit.baseline ?? "") else {
            errorMessage = "Повторите проверку меток после выбора исходной копии."
            return
        }
        let secret = password
        let separator = delimiter
        busy = true; errorMessage = nil
        let control = control()
        Task {
            defer { busy = false; work = nil }
            do {
                result = try await Task.detached(priority: .userInitiated) {
                    let restorer = LabelRestorer { try RestoreStore.load(id: $0, password: secret) }
                    return try restoreFile(source, to: destination, delimiter: separator, restorer: restorer,
                                           expectedFingerprint: audit.fingerprint, control: control)
                }.value
            } catch { errorMessage = error.localizedDescription }
        }
    }
}

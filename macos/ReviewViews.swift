import AppKit
import SwiftUI

private typealias ViewState<Value> = SwiftUI.State<Value>

struct HighlightedEditor: NSViewRepresentable {
    @Binding var text: String
    @Binding var selection: NSRange
    let findings: [ReviewFinding]
    let excluded: Set<Int>

    final class Coordinator: NSObject, NSTextViewDelegate {
        var parent: HighlightedEditor
        var updating = false
        init(_ parent: HighlightedEditor) { self.parent = parent }
        func textDidChange(_ notification: Notification) {
            guard !updating, let editor = notification.object as? NSTextView else { return }
            parent.text = editor.string
        }
        func textViewDidChangeSelection(_ notification: Notification) {
            guard !updating, let editor = notification.object as? NSTextView else { return }
            parent.selection = editor.selectedRange()
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    func makeNSView(context: Context) -> NSScrollView {
        let view = NSTextView.scrollableTextView()
        let editor = view.documentView as! NSTextView
        editor.isRichText = false
        editor.allowsUndo = true
        editor.font = .monospacedSystemFont(ofSize: 13, weight: .regular)
        editor.textContainerInset = NSSize(width: 7, height: 8)
        editor.isAutomaticQuoteSubstitutionEnabled = false
        editor.isAutomaticDashSubstitutionEnabled = false
        editor.isAutomaticTextReplacementEnabled = false
        editor.isAutomaticSpellingCorrectionEnabled = false
        editor.delegate = context.coordinator
        editor.setAccessibilityLabel("Исходный текст с подсветкой совпадений")
        return view
    }

    func updateNSView(_ view: NSScrollView, context: Context) {
        let editor = view.documentView as! NSTextView
        context.coordinator.parent = self
        context.coordinator.updating = true
        defer { context.coordinator.updating = false }
        if editor.string != text { editor.string = text }
        let whole = NSRange(location: 0, length: (text as NSString).length)
        editor.textStorage?.removeAttribute(.backgroundColor, range: whole)
        for finding in findings where NSMaxRange(finding.range) <= whole.length {
            editor.textStorage?.addAttribute(.backgroundColor,
                value: excluded.contains(finding.id) ? NSColor.systemGray.withAlphaComponent(0.16)
                    : NSColor.systemOrange.withAlphaComponent(0.3), range: finding.range)
        }
        if selection.location != NSNotFound && NSMaxRange(selection) <= whole.length && editor.selectedRange() != selection {
            editor.setSelectedRange(selection)
            editor.scrollRangeToVisible(selection)
        }
    }
}

struct TextReviewView: View {
    @EnvironmentObject var library: DictionaryLibrary
    @ViewState private var input = ""
    @ViewState private var findings: [ReviewFinding] = []
    @ViewState private var excluded: Set<Int> = []
    @ViewState private var selection = NSRange(location: 0, length: 0)
    @ViewState private var focused: Int?
    @ViewState private var message: String?
    @ViewState private var analyzed = false
    @ViewState private var busy = false
    @ViewState private var result: TextRedaction?
    @ViewState private var revision = UUID()

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HSplitView {
                VStack(alignment: .leading) {
                    Text("Исходный текст").font(.headline).fixedSize()
                    HighlightedEditor(text: Binding(get: { input }, set: {
                        input = $0
                        reset()
                    }), selection: $selection, findings: findings, excluded: excluded)
                        .border(Color.secondary.opacity(0.25)).frame(minHeight: 180)
                    HStack {
                        Button("Отметить выделенное") { mark(all: false) }
                        Button("Отметить все такие") { mark(all: true) }
                    }.disabled(selection.length == 0 || busy)
                }.frame(minWidth: 340)
                VStack(alignment: .leading) {
                    Text("Найденные совпадения").font(.headline).fixedSize()
                    List(selection: $focused) {
                        ForEach(findings) { finding in
                            HStack(alignment: .top) {
                                Toggle("", isOn: Binding(get: { !excluded.contains(finding.id) }, set: {
                                    if $0 { excluded.remove(finding.id) } else { excluded.insert(finding.id) }
                                    result = nil
                                })).labelsHidden().accessibilityLabel("Заменять " + finding.value)
                                VStack(alignment: .leading, spacing: 3) {
                                    Text(finding.value).lineLimit(2)
                                    Text(DataClassifier.description(finding.kind)).font(.caption.bold())
                                    Text(finding.reason).font(.caption).foregroundStyle(.secondary)
                                }
                            }.tag(finding.id)
                        }
                    }.frame(minHeight: 180)
                    if let finding = findings.first(where: { $0.id == focused }) {
                        HStack {
                            Button("Заменять все такие") { setAll(finding.value, replace: true) }
                            Button("Оставить все такие") { setAll(finding.value, replace: false) }
                        }
                    }
                    if analyzed && findings.isEmpty { Text("Совпадений по правилам нет").foregroundStyle(.secondary) }
                }.frame(minWidth: 280)
            }.frame(minHeight: 260)
            HStack {
                Button("Найти совпадения") { analyze() }.keyboardShortcut(.return, modifiers: .command)
                    .disabled(input.isEmpty || busy)
                Button("Обезличить выбранное") {
                    result = reviewedText(input, findings: findings, excluded: excluded)
                    message = nil
                }.disabled(!analyzed || busy)
                Button("Скопировать результат") {
                    guard let result else { return }
                    NSPasteboard.general.clearContents()
                    message = NSPasteboard.general.setString(result.text, forType: .string) ? "Скопировано" : "Не удалось скопировать"
                }.disabled(result == nil)
                Spacer()
                if busy { ProgressView().controlSize(.small) }
                Button("Очистить") { input = ""; selection = NSRange(location: 0, length: 0); reset() }
            }
            if let result {
                Text("Результат · заменено совпадений — \(result.count)").font(.headline)
                ScrollView {
                    Text(result.text).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }.frame(minHeight: 120, maxHeight: 220)
            }
            if let message { Text(message).textSelection(.enabled) }
        }.padding(22).frame(minWidth: 800, minHeight: 490)
        .onChange(of: focused) { id in
            if let finding = findings.first(where: { $0.id == id }) { selection = finding.range }
        }
        .onReceive(library.$dictionaries) { _ in reset() }
        .onChange(of: library.draft) { _ in reset() }
        .onDisappear { input = ""; reset() }
    }

    private func reset() {
        revision = UUID()
        findings = []
        excluded = []
        result = nil
        analyzed = false
        busy = false
        focused = nil
        message = nil
    }

    private func analyze() {
        do {
            let values = try library.effectiveValues()
            let text = input
            reset()
            busy = true
            let id = revision
            Task {
                let outcome = await Task.detached(priority: .userInitiated) { Result { try textFindings(text, literals: values) } }.value
                guard revision == id else { return }
                busy = false
                switch outcome {
                case .success(let hits): findings = hits; analyzed = true
                case .failure(let error): message = (error as? Problem)?.message ?? "Не удалось проверить текст."
                }
            }
        } catch { message = (error as? Problem)?.message ?? "Не удалось прочитать словари." }
    }

    private func setAll(_ value: String, replace: Bool) {
        for hit in findings where hit.value == value {
            if replace { excluded.remove(hit.id) } else { excluded.insert(hit.id) }
        }
        result = nil
    }

    private func mark(all: Bool) {
        let source = input as NSString
        guard selection.location != NSNotFound, selection.length > 0, NSMaxRange(selection) <= source.length else { return }
        if !analyzed {
            do { findings = try textFindings(input, literals: library.effectiveValues()); analyzed = true }
            catch { message = (error as? Problem)?.message ?? "Не удалось проверить текст."; return }
        }
        let value = source.substring(with: selection)
        var ranges = [selection]
        if all {
            let expression = regex(NSRegularExpression.escapedPattern(for: value))
            ranges = expression.matches(in: input, range: NSRange(location: 0, length: source.length)).map(\.range)
        }
        findings.removeAll { hit in ranges.contains { NSIntersectionRange($0, hit.range).length > 0 } }
        excluded.formIntersection(Set(findings.map(\.id)))
        var next = (findings.map(\.id).max() ?? -1) + 1
        for range in ranges {
            findings.append(ReviewFinding(id: next, range: range, value: value, kind: "CUSTOM",
                                          context: reviewContext(input, range: range)))
            excluded.remove(next)
            next += 1
        }
        findings.sort { $0.range.location < $1.range.location }
        result = nil
        message = nil
    }
}

struct FileReviewView: View {
    let url: URL
    let options: Options
    let initial: FileReviewDecision?
    let apply: (FileReviewDecision) -> Void
    @Environment(\.dismiss) private var dismiss
    @ViewState private var review: FileReview?
    @ViewState private var excluded: Set<String> = []
    @ViewState private var added: [String] = []
    @ViewState private var manual = ""
    @ViewState private var work: WorkControl?
    @ViewState private var progress = WorkProgress(stage: "Подготовка просмотра")
    @ViewState private var busy = true
    @ViewState private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(url.lastPathComponent).font(.title2.bold())
            Text("Решение применяется ко всем точным повторениям значения в этом файле.")
                .foregroundStyle(.secondary)
            if busy {
                ProgressControls(progress: progress) { work?.cancel() }
            } else if let review {
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 12) {
                        ForEach(review.findings) { finding in
                            HStack(alignment: .top) {
                                Toggle("", isOn: Binding(get: { !excluded.contains(finding.value) }, set: {
                                    if $0 { excluded.remove(finding.value) } else { excluded.insert(finding.value) }
                                })).labelsHidden().accessibilityLabel("Заменять " + finding.value)
                                VStack(alignment: .leading, spacing: 3) {
                                    Text(finding.value).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                                    Text(DataClassifier.description(finding.kind)).font(.caption.bold())
                                    Text(finding.reason).font(.caption).foregroundStyle(.secondary)
                                    Text(finding.context).font(.caption).textSelection(.enabled)
                                }
                            }
                        }
                        if review.findings.isEmpty { Text("Совпадений по правилам нет.") }
                        ForEach(Array(review.issues.enumerated()), id: \.offset) { _, issue in
                            Text(issue).font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }.frame(minHeight: 250)
            }
            HStack {
                TextField("Пропущенное точное значение", text: $manual)
                Button("Обезличить все такие") {
                    let value = manual
                    guard !value.isEmpty else { return }
                    if !added.contains(value) { added.append(value) }
                    excluded.remove(value)
                    manual = ""
                    analyze()
                }.disabled(manual.isEmpty || busy)
            }
            if !added.isEmpty {
                Text("Ручных правил — \(added.count)")
                Button("Убрать ручные правила") { added = []; analyze() }.disabled(busy)
            }
            if let error { Text(error).foregroundStyle(.red).textSelection(.enabled) }
            HStack {
                Button("Отмена") { dismiss() }
                Spacer()
                Button("Применить решения") {
                    guard let review else { return }
                    apply(FileReviewDecision(fingerprint: review.fingerprint, excluded: excluded, added: added))
                    dismiss()
                }.buttonStyle(.borderedProminent).disabled(review == nil || busy || error != nil)
            }
        }.padding(24).frame(width: 720, height: 580)
        .onDisappear { work?.cancel() }
        .task {
            excluded = initial?.excluded ?? []
            added = initial?.added ?? []
            analyze()
        }
    }

    private func analyze() {
        busy = true
        review = nil
        error = nil
        let values = added
        let control = WorkControl { update in Task { @MainActor in progress = update } }
        work = control
        Task {
            let outcome = await Task.detached(priority: .userInitiated) {
                Result { try reviewFile(url, options: options, added: values, control: control) }
            }.value
            busy = false
            work = nil
            switch outcome {
            case .success(let result):
                if let initial, initial.fingerprint != result.fingerprint { excluded = [] }
                review = result
            case .failure(let failure):
                error = failure is WorkCancelled ? failure.localizedDescription : (failure as? Problem)?.message ?? "Не удалось подготовить просмотр файла."
            }
        }
    }
}

struct ClassifierView: View {
    @ViewState private var query = ""
    var body: some View {
        VStack(alignment: .leading) {
            Text("Группы и типы данных").font(.title2.bold())
            Text("Общий справочник двух платформ. Наличие типа в списке не гарантирует обнаружение в свободном тексте.")
                .foregroundStyle(.secondary)
            TextField("Группа, тип или название поля", text: $query)
            List {
                ForEach(DataClassifier.all) { group in
                    let items = group.items.filter { item in
                        query.isEmpty || ([group.code, group.name, item.name] + item.kinds + item.fields).joined(separator: " ").localizedCaseInsensitiveContains(query)
                    }
                    if !items.isEmpty {
                        Section(group.name + " · " + group.code) {
                            ForEach(items) { item in
                                VStack(alignment: .leading) {
                                    Text(item.name)
                                    if !item.fields.isEmpty {
                                        Text(item.fields.joined(separator: ", ")).font(.caption).foregroundStyle(.secondary)
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }.padding().frame(minWidth: 520, minHeight: 420)
    }
}

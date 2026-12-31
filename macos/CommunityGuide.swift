import SwiftUI

enum Community {
    static let version = Bundle.main.object(forInfoDictionaryKey: "CommunityVersion") as? String ?? "1.0.0-rc.2"
    static let sample = "Контакт: demo@example.test\nIP: 192.0.2.17\nДолжность: Инженер"
    static func demo() throws -> String {
        let hits = try textFindings(sample, literals: [])
        return reviewedText(sample, findings: hits, excluded: []).text
    }
}

struct CommunityGuide: View {
    @SwiftUIState private var output = ""
    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                HStack {
                    Image(nsImage: NSApplication.shared.applicationIconImage).resizable().frame(width: 62, height: 62)
                    VStack(alignment: .leading) {
                        Text("LocalRedact Community").font(.title.bold())
                        Text("macOS · Apple Silicon · " + Community.version).foregroundStyle(.secondary)
                    }
                }
                Text("Проверка на примере").font(.headline)
                Text("Вымышленные данные обрабатываются на этом Mac без ИИ и личных словарей.")
                Text(Community.sample).font(.system(.body, design: .monospaced))
                Button("Обезличить пример") {
                    do { output = try Community.demo() }
                    catch { output = "Не удалось выполнить проверку. Проверьте пакет правил." }
                }.buttonStyle(.borderedProminent)
                if !output.isEmpty {
                    Text(output).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                        .padding(12).frame(maxWidth: .infinity, alignment: .leading).background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
                }
                Divider()
                Text("Как начать").font(.headline)
                Text("1. Откройте «Обезличить текст…» или выберите файл и папку для результата.")
                Text("2. Найдите совпадения. Отметьте пропуски вручную и проверьте исключения. Для повторяющихся названий используйте словарь.")
                Text("3. Проверьте готовую копию и отчёт. Просмотрите картинки, подписи и пропущенные части вручную. Скан без текстового слоя требует отдельной проверки.")
                Divider()
                Text("Что остаётся на устройстве").font(.headline)
                Text("Рабочий словарь сохраняется автоматически. Карта хранит оригиналы обратимых замен. Метки <REMOVED> необратимы. Не включайте восстановление, если хранить их нельзя. Карты, отчёты и пакеты правил храните отдельно от отправляемого файла.")
                Text("Папка данных — ~/Library/Application Support/LocalRedactCommunity/").textSelection(.enabled)
                Text("Для базовой работы модель не нужна. Перед отправкой текста ИИ проверьте настройки выбранного сервера.")
            }.frame(maxWidth: .infinity, alignment: .leading).padding(24)
        }.frame(minWidth: 530, minHeight: 480)
    }
}
private typealias SwiftUIState<Value> = SwiftUI.State<Value>

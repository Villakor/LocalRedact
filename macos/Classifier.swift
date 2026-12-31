import Foundation

struct DataClassifier: Decodable, Sendable {
    struct Item: Decodable, Identifiable, Sendable {
        let id, name: String
        let kinds, fields: [String]
    }
    struct Group: Decodable, Identifiable, Sendable {
        let code, name: String
        let items: [Item]
        var id: String { code }
    }
    let version: Int
    let groups: [Group]

    private struct Index {
        let catalog: DataClassifier
        var byKind = [String:(Group,Item)]()
        var fields = [String:String]()
        init() throws {
            #if PACKAGE_TESTS
            let url = URL(fileURLWithPath: ProcessInfo.processInfo.environment["CLASSIFIER_TEST_PATH"] ?? "source/classifier.json")
            #else
            guard let url = Bundle.main.url(forResource: "classifier", withExtension: "json") else { throw Problem("Нет классификатора.") }
            #endif
            catalog = try JSONDecoder().decode(DataClassifier.self, from: Data(contentsOf: url))
            let invalid = Problem("Проверьте встроенный классификатор.")
            guard catalog.version == 1, catalog.groups.count == 11 else { throw invalid }
            var codes = Set<String>(), ids = Set<String>()
            for group in catalog.groups {
                guard codes.insert(group.code).inserted, !group.items.isEmpty else { throw invalid }
                for item in group.items {
                    guard ids.insert(item.id).inserted else { throw invalid }
                    for kind in item.kinds {
                        guard byKind[kind] == nil else { throw invalid }
                        byKind[kind] = (group,item)
                    }
                    guard let kind = item.kinds.first else { continue }
                    for field in item.fields {
                        let key = SensitiveNumbers.normalizedField(field)
                        guard !key.isEmpty, fields[key] == nil || fields[key] == kind else { throw invalid }
                        fields[key] = kind
                    }
                }
            }
        }
    }
    private static let index = Result { try Index() }
    static func validate() throws { _ = try index.get() }
    static var all: [Group] { (try? index.get().catalog.groups) ?? [] }
    static func field(_ key: String) -> String? { try? index.get().fields[key] }
    static func group(_ kind: String) -> String { (try? index.get().byKind[kind]?.0.code) ?? "CUSTOM" }
    static func description(_ kind: String) -> String {
        if kind == "PDF" { return "Маски PDF" }
        guard let (group,item) = try? index.get().byKind[kind] else { return "Прочие данные" }
        return group.name == item.name ? item.name : group.name + " · " + item.name
    }
}

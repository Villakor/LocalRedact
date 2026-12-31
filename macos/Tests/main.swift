import Foundation

func check(_ ok: Bool, _ info: String) throws {
    if !ok { throw Problem(info) }
}
func masked(_ text: String) throws -> String {
    let engine = try Redactor(literals: [])
    return try engine.displayLabels(in: engine.process(text))
}
func verify() throws {
    let args = CommandLine.arguments
    if args[2] == "invalid" {
        do { _ = try Redactor(literals: []) } catch { print("PASS invalid"); return }
        throw Problem("invalid file accepted")
    }
    let package = try RulePackage.active.get()
    try DataClassifier.validate()
    let demo = try Community.demo()
    try check(!demo.contains("demo@example.test") && !demo.contains("192.0.2.17") && !demo.contains("Инженер") && demo.contains("<EMAIL_") && demo.contains("<IP_") && demo.contains("<JOB_"),"Community demo")
    print("PASS Community demo")
    try check(DataClassifier.all.count == 11, "group count")
    for (field,code) in [("должность","EMPLOYMENT"),("диагноз","MEDICAL"),("email","CONTACT"),("имя","PERSONAL"),("passport","IDENTITY"),("phone","CONTACT"),("accountNumber","FINANCIAL"),("card","PAYMENT"),("ip","NETWORK"),("password","AUTHENTICATION"),("company","ORGANIZATION"),("project","CUSTOM")] {
        let kind = Redactor.fieldKind(field)
        try check(DataClassifier.group(kind) == code && Redactor.sensitiveField(field), "field " + field)
    }
    try check(try masked("Диагноз: Тест-77; Должность: Инженер") == "Диагноз: <MEDICAL_1>; Должность: <JOB_1>", "medical and job")
    try check(try masked("Диагноз пока неизвестен") == "Диагноз пока неизвестен", "missing label")
    print("PASS 11 groups, field aliases and explicit labels")
    try check(try masked("ООО «Маяк-Тест»") == "<ORG_1>", "generic")
    try check(try masked("user@example.test") == "<EMAIL_1>", "email")
    if args[2] == "base" {
        try check(package.entries.isEmpty && (try masked("МаякТест")) == "МаякТест", "base")
        let directory = RulePackage.directory
        let csv = directory.appendingPathComponent("fields.csv")
        let json = directory.appendingPathComponent("fields.json")
        let txt = directory.appendingPathComponent("fields.txt")
        try "diagnosis,profession\nSYNTH-100,SYNTH-101\n".write(to: csv, atomically: true, encoding: .utf8)
        try #"{"blood_type":"SYNTH-102","должность":"SYNTH-103"}"#.write(to: json, atomically: true, encoding: .utf8)
        try "Диагноз: SYNTH-104; Профессия: SYNTH-105".write(to: txt, atomically: true, encoding: .utf8)
        let batch = try processBatch([csv,json,txt],destination:directory,options: Options(literals: [], delimiter: .comma,header:true))
        try check(batch.report.contains("(MEDICAL) · обработано 3") && batch.report.contains("(EMPLOYMENT) · обработано 3"),batch.report)
        for url in try FileManager.default.contentsOfDirectory(at: batch.folder, includingPropertiesForKeys: nil) {
            let text = try String(contentsOf: url, encoding: .utf8)
            try check(!text.contains("SYNTH-"), "residual in file or report")
        }
        print("PASS CSV, JSON, TXT, report totals")
        let sample = URL(fileURLWithPath: args[3])
        try RulePackage.install(sample)
        try check(try masked("МаякТест") == "МаякТест","snapshot")
        let id = RestoreStore.newID()
        let engine = try Redactor(literals: ["password=DEMO_001"], batchID: id)
        engine.beginFile()
        let original = "qa@example.test nearby-text password=DEMO_001; CVV: 901; PIN: 8274"
        let internalText = try engine.process(original)
        _ = try engine.process(internalText, verify:true)
        let publicText = engine.displayLabels(in: internalText)
        try check(publicText.components(separatedBy: "<REMOVED>").count == 4, "irreversible overlapping dictionary")
        try check(publicText.contains("<EMAIL_1_") && !publicText.contains("DEMO_001"),"reversible next to secret")
        for field in ["token","password","cookie","CVV","PIN","track1","cardholder","expiry","servicecode","кодовоеслово"] {
            let item = try engine.process("SYNTH-888",field:field)
            _ = try engine.process(item,field:field,verify:true)
            try check(engine.displayLabels(in:item) == "<REMOVED>","sensitive field " + field)
        }
        engine.recordSavedFile()
        let files = [engine.manifest(path:"example.txt")]
        let path = try RestoreStore.save(engine.savedOriginals,id:id,password:"synthetic-pass",directory:directory,files:files)
        let loaded = try RestoreStore.loadArchive(id:id,password:"synthetic-pass",directory:directory)
        try check(Array(loaded.originals.values) == ["qa@example.test"],"only restorable original")
        try check(!loaded.files[0].contexts.values.contains(where:{$0.contains("nearby-text") || $0.contains("DEMO")}),"no raw context")
        for url in [RulePackage.file,path] {
            let attributes = try FileManager.default.attributesOfItem(atPath:url.path)
            try check(attributes[.posixPermissions] as? Int == 0o600,"permissions")
        }
        print("PASS private storage, mixed restore map, overlap, irreversible fields")
        let bad = Data(#"{"schemaVersion":1,"organizations":[{"key":"test","names":["---"],"qualified":[]}]}"#.utf8)
        try check((try? RulePackage.decode(bad)) == nil, "bad alias")
    } else {
        for entry in package.entries {
            for name in entry.names + entry.qualified.map({ "АО «" + $0 + "»" }) {
                try check(OrganizationDictionary.identity(name) == entry.key, "identity " + entry.key)
                try check(try masked(name) == "<ORG_1>", "span " + entry.key)
            }
        }
        if args[2] == "sample" {
            try check(try masked("МаякТест Маяк.Тест") == "<ORG_1> <ORG_1_V2>", "aliases")
            try check(try masked("МТ МаякXТест СуперМаякТест") == "МТ МаякXТест СуперМаякТест","literal")
        } else {
            let lines = try String(contentsOfFile: args[3], encoding: .utf8).split(whereSeparator: \.isNewline)
            for line in lines { try check(try masked(String(line)) == "<ORG_1>", "company span") }
            let tests = try JSONDecoder().decode([[String]].self, from: Data(contentsOf: URL(fileURLWithPath: args[4])))
            for pair in tests { try check(try masked(pair[0]) == pair[1], "detector " + pair[0]) }
            print("PASS",lines.count,"inputs,",tests.count,"cases")
        }
    }
    print("PASS",RulePackage.status)
}
do { try verify() } catch { print("FAIL",error); exit(1) }

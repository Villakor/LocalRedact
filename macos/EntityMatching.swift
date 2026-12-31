import Foundation

enum NameForms {
    private static let bases = """
    абрам адам азат айдар александр александра алексей алёна алена алина алиса алла альбина
    анатолий андрей анжела анна антон антонина аркадий арсений артём артем артур
    богдан борис вадим валентин валентина валерий валерия варвара василий вера вероника
    виктор виктория виталий владимир владислав всеволод вячеслав галина геннадий георгий
    герман глеб григорий данил данила даниил дарья денис диана дина дмитрий евгений евгения
    евдокия егор екатерина елена елизавета емельян жанна захар зинаида зоя иван игорь илья
    инга инна ирина кирилл клавдия константин кристина ксения лариса лев леонид лидия лилия
    любовь людмила максим маргарита марина мария марк марфа матвей михаил надежда назар наталия
    наталья нелли никита николай нина оксана олег олеся ольга павел пётр петр полина
    раиса регина ренат роман ростислав руслан савелий светлана святослав семён семен
    сергей софия софья станислав степан таисия тамара татьяна тимофей тимур ульяна
    фёдор федор филипп эдуард эльвира эмилия юлия юрий яна ярослав анастасия милена мирослав
    мирослава милана пелагея родион тихон феликс эмиль яков мирон давид камилла карина
    """
    static let given: [String: Set<String>] = {
        var result: [String: Set<String>] = [:]
        func add(_ base: String, forms: [String]) {
            for form in forms { result[form.replacingOccurrences(of: "ё", with: "е"), default: []].insert(base.replacingOccurrences(of: "ё", with: "е")) }
        }
        for name in bases.split(whereSeparator: \.isWhitespace).map(String.init) {
            var forms = [name]
            if name.hasSuffix("ия") {
                let stem = String(name.dropLast())
                forms += ["и", "ю", "ей"].map { stem + $0 }
            } else if name.hasSuffix("ья") {
                let stem = String(name.dropLast(2))
                forms += ["ьи", "ье", "ью", "ьей", "ьею"].map { stem + $0 }
            } else if name.hasSuffix("а") {
                let stem = String(name.dropLast())
                forms += [(stem.last.map { "гкхжчшщ".contains($0) } ?? false) ? "и" : "ы", "е", "у", "ой", "ою"].map { stem + $0 }
            } else if name.hasSuffix("я") {
                let stem = String(name.dropLast())
                forms += ["и", "е", "ю", "ей", "ею"].map { stem + $0 }
            } else if name.hasSuffix("й") || name.hasSuffix("ь") {
                let stem = String(name.dropLast())
                forms += ["я", "ю", "ем", "е", "и"].map { stem + $0 }
            } else if let last = name.last, "бвгджзклмнпрстфхцчшщ".contains(last) {
                forms += ["а", "у", "ом", "е"].map { name + $0 }
            }
            add(name, forms: forms)
        }
        for (name, forms) in [
            ("павел", ["павла", "павлу", "павлом", "павле"]),
            ("петр", ["петра", "петру", "петром", "петре"]),
            ("лев", ["льва", "льву", "львом", "льве"]),
            ("любовь", ["любови", "любовью"])
        ] { add(name, forms: forms) }
        return result
    }()

    static func givenKey(_ value: String) -> String? {
        let value = value.lowercased().replacingOccurrences(of: "ё", with: "е")
        guard let values = given[value], values.count == 1 else { return nil }
        return values.first
    }

    static func surnameKey(_ value: String) -> String {
        let value = value.lowercased().replacingOccurrences(of: "ё", with: "е").replacingOccurrences(of: "‑", with: "-")
        if value.contains("-") { return value.split(separator: "-").map { surnameKey(String($0)) }.joined(separator: "-") }
        for (ending, replacement) in [
            ("скими", "ский"), ("ского", "ский"), ("скому", "ский"), ("ская", "ский"),
            ("скую", "ский"), ("ской", "ский"), ("ским", "ский"), ("ском", "ский"),
            ("цкого", "цкий"), ("цкому", "цкий"), ("цкая", "цкий"), ("цкую", "цкий"), ("цкой", "цкий"),
            ("цким", "цкий"), ("цком", "цкий"),
            ("овыми", "ов"), ("овой", "ов"), ("овым", "ов"), ("овых", "ов"),
            ("ова", "ов"), ("ову", "ов"), ("ове", "ов"),
            ("евыми", "ев"), ("евой", "ев"), ("евым", "ев"), ("евых", "ев"),
            ("ева", "ев"), ("еву", "ев"), ("еве", "ев"),
            ("иными", "ин"), ("иной", "ин"), ("иным", "ин"), ("иных", "ин"),
            ("ина", "ин"), ("ину", "ин"), ("ине", "ин")
        ] where value.hasSuffix(ending) { return String(value.dropLast(ending.count)) + replacement }
        return value
    }

    static func patronymicKey(_ value: String) -> String {
        let value = value.lowercased().replacingOccurrences(of: "ё", with: "е")
        for ending in ["ича", "ичу", "ичем", "иче"] where value.hasSuffix(ending) {
            return String(value.dropLast(ending.count)) + "ич"
        }
        for ending in ["овной", "овны", "овне", "овну"] where value.hasSuffix(ending) {
            return String(value.dropLast(ending.count)) + "овна"
        }
        for ending in ["евной", "евны", "евне", "евну"] where value.hasSuffix(ending) {
            return String(value.dropLast(ending.count)) + "евна"
        }
        return value
    }
}

struct PersonIdentity: Hashable {
    let surname: String
    let given: String
    let patronymic: String?
    let initials: Bool

    var key: String { [surname, given, patronymic ?? ""].joined(separator: "|") }

    static func parse(_ value: String) -> PersonIdentity? {
        let parts = value.lowercased().split(whereSeparator: { $0.isWhitespace }).map(String.init)
        let initialExpression = regex(#"[а-яё]\."#)
        if value.contains(".") {
            let surname = initialExpression.stringByReplacingMatches(in: value.lowercased(),
                range: NSRange(value.startIndex..., in: value), withTemplate: "")
                .trimmingCharacters(in: .whitespaces)

            let initials = initialExpression.matches(in: value.lowercased(), range: NSRange(value.startIndex..., in: value))
                .map { (value.lowercased() as NSString).substring(with: $0.range).prefix(1) }
            guard !surname.isEmpty, let first = initials.first else { return nil }
            return PersonIdentity(surname: NameForms.surnameKey(surname), given: String(first),
                                  patronymic: initials.count > 1 ? String(initials[1]) : nil, initials: true)
        }
        guard (2...3).contains(parts.count) else { return nil }
        if let given = NameForms.givenKey(parts[0]) {
            if parts.count == 3 && parts[1].range(of: #"(?:ич|вна|ична)"#, options: .regularExpression) != nil {
                return PersonIdentity(surname: NameForms.surnameKey(parts[2]), given: given,
                                      patronymic: NameForms.patronymicKey(parts[1]), initials: false)
            }
            if parts.count == 2 {
                return PersonIdentity(surname: NameForms.surnameKey(parts[1]), given: given, patronymic: nil, initials: false)
            }
        }
        if let given = NameForms.givenKey(parts[1]) {
            return PersonIdentity(surname: NameForms.surnameKey(parts[0]), given: given,
                                  patronymic: parts.count == 3 ? NameForms.patronymicKey(parts[2]) : nil, initials: false)
        }
        return nil
    }

    func compatible(with other: PersonIdentity) -> Bool {
        guard surname == other.surname else { return false }
        let sameGiven = initials ? other.given.hasPrefix(given) : given == other.given
        guard sameGiven else { return false }
        guard let patronymic else { return true }
        return initials ? other.patronymic?.hasPrefix(patronymic) == true : other.patronymic == patronymic
    }
}

struct EntityMatch {
    let key: String?
    let note: String?
}

struct EntityContext {
    private var people: [String: Set<PersonIdentity>] = [:]

    init(values: [String] = []) {
        for value in values {
            if let person = PersonIdentity.parse(value), !person.initials { people[person.surname, default: []].insert(person) }
        }
        for (surname, candidates) in people {
            people[surname] = candidates.filter { candidate in
                candidate.patronymic != nil || !candidates.contains { $0.patronymic != nil && candidate.compatible(with: $0) }
            }
        }
    }

    func match(_ value: String, kind: String) -> EntityMatch {
        if kind == "ORG" { return EntityMatch(key: OrganizationAliases.identity(value), note: nil) }
        guard kind == "NAME" else { return EntityMatch(key: nil, note: nil) }
        guard let person = PersonIdentity.parse(value) else {
            return EntityMatch(key: nil, note: nil)
        }
        let matches = (people[person.surname] ?? []).filter { person.compatible(with: $0) }
        if matches.count == 1 { return EntityMatch(key: matches.first!.key, note: nil) }
        if matches.count > 1 {
            return EntityMatch(key: nil, note: "Неоднозначное ФИО. Подходят несколько людей в документе, упоминание получит отдельную метку.")
        }
        return EntityMatch(key: person.initials ? nil : person.key, note: nil)
    }
}

enum OrganizationAliases {
    static func identity(_ value: String) -> String {
        if let known = OrganizationDictionary.identity(value) { return known }
        let text = value.lowercased().replacingOccurrences(of: "ё", with: "е")
            .replacingOccurrences(of: #"[\s‑–—-]+"#, with: " ", options: .regularExpression)
        let stripped = text.replacingOccurrences(of: #"^(?:публичное акционерное общество|акционерное общество|общество с ограниченной ответственностью|пао|ао|ооо)\s*"#,
                                                 with: "", options: .regularExpression)
            .trimmingCharacters(in: CharacterSet(charactersIn: "«»“”\" "))
        let legal: String
        if text.hasPrefix("общество с ограниченной ответственностью") || text.hasPrefix("ооо") { legal = "ooo:" }
        else if text.hasPrefix("публичное акционерное общество") || text.hasPrefix("пао") { legal = "pao:" }
        else if text.hasPrefix("акционерное общество") || text.hasPrefix("ао") { legal = "ao:" }
        else { legal = "" }
        return "company:" + legal + stripped.filter { $0.isLetter || $0.isNumber }
    }
}

struct LabelSequence {
    private var labels: [String: String] = [:]
    private var entities: [String: String] = [:]
    private var counts: [String: Int] = [:]
    private var variants: [String: Int] = [:]

    mutating func label(valueKey: String, kind: String, entity: String?, reserved: (String) -> Bool) -> String {
        if let label = labels[valueKey] { return label }
        let group = entity.map { kind + "|" + $0 }
        let base: String
        let label: String
        if let group, let existing = entities[group] {
            base = existing
            var version = variants[base, default: 1]
            repeat { version += 1 } while reserved(base + "_V" + String(version))
            variants[base] = version
            label = base + "_V" + String(version)
        } else {
            var index = counts[kind, default: 0]
            repeat { index += 1 } while reserved(kind + "_" + String(index))
            counts[kind] = index
            base = kind + "_" + String(index)
            label = base
            if let group { entities[group] = base }
        }
        labels[valueKey] = label
        return label
    }
}

func entityContext(in texts: [String]) -> EntityContext {
    var names: [String] = []
    for text in texts {
        let source = text as NSString
        for range in RussianPersonNames.ranges(in: text, source: source, full: NSRange(location: 0, length: source.length)) {
            names.append(source.substring(with: range))
        }
    }
    return EntityContext(values: names)
}

func fileEntityContext(_ bytes: Data, extension ext: String) throws -> EntityContext {
    if ["txt", "log", "csv", "json"].contains(ext) {
        let text = try TextFile(bytes).text
        if ext == "json" {
            let value: Any
            do { value = try JSONSerialization.jsonObject(with: Data(text.utf8), options: [.fragmentsAllowed]) }
            catch { throw Problem("Некорректный или слишком глубоко вложенный JSON.") }
            func strings(_ value: Any) -> [String] {
                if let text = value as? String { return [text] }
                if let object = value as? [String: Any] { return object.values.flatMap(strings) }
                if let array = value as? [Any] { return array.flatMap(strings) }
                return []
            }
            return entityContext(in: strings(value))
        }
        return entityContext(in: [text])
    }
    if ext == "pdf" { return EntityContext() }
    let directory = try temporaryFolder()
    defer { try? FileManager.default.removeItem(at: directory) }
    var input = directory.appendingPathComponent("context." + ext)
    try bytes.write(to: input)
    if ext == "doc" {
        let converted = try localCommand("textutil", ["-convert", "docx", "-noload", "-nostore", "-strip", "-stdout", "--", input.path],
                                         limit: maxInputBytes)
        input = directory.appendingPathComponent("context.docx")
        try converted.write(to: input)
    }
    let package = try OfficePackage(input)
    let parts = package.parts.filter {
        (ext == "xlsx" && ($0 == "xl/sharedStrings.xml" || ($0.hasPrefix("xl/worksheets/") && $0.hasSuffix(".xml")))) ||
        (ext != "xlsx" && $0.hasPrefix("word/") && $0.hasSuffix(".xml") &&
            !$0.contains("/_rels/") && !$0.contains("/theme/"))
    }
    var texts: [String] = []
    var remaining = 32 * 1024 * 1024
    for part in parts {
        let data = try package.read(part, limit: min(8 * 1024 * 1024, remaining))
        remaining -= data.count
        let xml = try packageXML(data)
        guard let root = xml.rootElement() else { continue }
        func visit(_ element: XMLElement) {
            if ["p", "si", "is"].contains(element.localName ?? "") {
                texts.append(element.stringValue ?? "")
                return
            }
            for child in element.elements { visit(child) }
        }
        visit(root)
    }
    return entityContext(in: texts)
}

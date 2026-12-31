import Foundation

// Conservative patterns for Russian names in free text. Structured fields are handled by Redactor.
enum RussianPersonNames {
    private static let word = #"[А-ЯЁ](?:[а-яё]{1,35}|[А-ЯЁ]{1,35})(?:[-‑][А-ЯЁ](?:[а-яё]{1,35}|[А-ЯЁ]{1,35}))?"#
    private static let start = #"(?<![\p{L}\p{N}_@.‑-])"#
    private static let end = #"(?![\p{L}\p{N}_@‑-])"#
    private static let space = #"[ \u00a0\u202f]{1,8}"#
    private static let initials = #"[А-ЯЁ]\.(?:[ \u00a0\u202f]{0,4}[А-ЯЁ]\.)?"#
    private static let words = regex(start + word + end)
    private static let surnameThenInitials = regex(start + "(" + word + ")" + space + initials + end)
    private static let initialsThenSurname = regex(start + initials + #"[ \u00a0\u202f]{0,8}"# + "(" + word + ")" + end)
    private static let surnameEnding = regex(#"(?:ов(?:а|у|ым|е|ой|ых)?|ев(?:а|у|ым|е|ой|ых)?|ёв(?:а|у|ым|е|ой|ых)?|ин(?:а|у|ым|е|ой|ых)?|ск(?:ий|ая|ого|ому|им|ом|ую|ой)|цк(?:ий|ая|ого|ому|им|ом|ую|ой)|енко|ченко|чук|щук|юк|ян|дзе|швили|оглы|кызы)$"#)
    private static let patronymicEnding = regex(#"(?:ич(?:а|у|ем|е)?|[оеё]вн[аыеу]|[оеё]вной|ичн[аыеу]|ичной)$"#)
    private static let irregularSurnames: Set<String> = [
        "бондарь", "воробей", "гончар", "жук", "заяц", "ким", "коваль", "кравец", "кучма",
        "лебедь", "ли", "миллер", "мороз", "пак", "рыбак", "хан", "цой", "шмидт",
        "абрамчук", "абрамчик", "бабич", "гаркуша", "глушко", "громыко", "дзюба", "дубина",
        "капаца", "карпенко", "кирпа", "козак", "кузьма", "лайко", "павлюк", "петрик",
        "потапчук", "рыбакова", "саенко", "стецко", "сушко", "федорчук", "шевчук", "шульга",
        "бройде", "винтер", "гольдберг", "гринберг", "кац", "кляйн", "рейх", "розенберг", "шварц", "смит", "блейк", "джонс", "ильин", "дюма"
    ]
    private static let givenNames = Set("""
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
        фёдор федор филипп эдуард эльвира эмилия юлия юрий яна ярослав
        алексея андрея анны антона артёма артема бориса василия виктора владимира дарьи
        дениса дмитрия евгения егора екатерины елены елизаветы ивана игоря ильи ирины
        кирилла константина ксении марины марии максима михаила натальи николая олега ольги
        павла петра романа сергея светланы софьи татьяны тимофея фёдора федора юлии юрия
        александром алексеем андреем анной артёмом артемом виктором владимиром дмитрием
        евгением екатериной еленой елизаветой иваном игорем ильёй ильей ириной кириллом
        ксенией максимом мариной марией михаилом натальей николаем олегом ольгой павлом
        петром романом сергеем светланой софьей татьяной фёдором федором юлией юрием
        август аврора агата аглая агнесса агния ада аделина адиля аида айгуль айдана айрат айсун
        акулина алексий алевтина алсу амелия амина амир анаис анастасия анастасий ангелина анжелика
        анфиса ариадна арина арман арслан архип ася аурелия ахмед аэлита ашот белла берта бэлла венера
        вениамин виолетта виола виталина владлена влада всемил гавриил гаянэ гаяне генрих георг гаджи
        герасим гордей гульнара гузель давид дамир дарина демид демьян джамиля доминика евлампия ева
        евсей евстигней елисей ефим ефрем ермолай ермил еремей есения жасмин жан жаргал заур земфира
        злата зульфия зухра ибрагим изабелла изаида изольда иларион илларион ильдар ильнур инесса иоанн
        иосиф ипполит камилла карен карим карина каролина кассия камила кира клавдий клим климент
        конкордия корней ксана куаныш лаврентий лада лейла лена леон леван леонтий леся ликерия лина
        лия лола луиза лукьян любава люция майя макар марат маргарет марианна марсель мартин марта
        меглена милана милена милица милослава мирон мирослав мирослава моника муслим наиля наум нелля
        нестор никодим нил нонна нурия нуралия нурлан октябрина олимпиа олимпиада онуфрий орест осип
        оскар пелагея платон прохор параскева рафаэль рафик рамина рамазан рамиль рамзиль расим рауф
        рашид ревекка рем римма ринат роберт родион роза розалия рудольф рустам руфина сабина савва
        савелла сара серафим серафима снежана соломон спартак стелла стефания султан сумайя тахир
        тереза тигран тихон томас трофим фазиль фаина фатима феликс феодор фома флора франц хаким хасан
        хельга ханна христина эдгар эдита эвелина элеонора элина элла эллада эллина эльдар эльза
        эльмира эмиль эмма эмир эрик эстер юлиана юлиан юстина яков яромир ярослава ясмина ясна
        анастасии анастасию анастасией ангелины ангелиной арины ариной амины аминой давида давиду
        давидом евы евой есении есенией ефима ефимом камиллы камиллой карины кариной киры кирой клима
        климом лаврентия леона леоном лейлы лейлой майи майей макара макаром марата маратом марты
        мартой миланы миланой милены миленой мирона мироном мирославу мирославом пелагеи пелагеей
        платона платону платоном родиона родиону родионом рустама рустамом сабины сабиной саввы саввой
        снежаны снежаной тихона тихону тихоном феликса феликсу феликсом элины элиной эмиля эмилю эмилем
        якова якову яковом яны яной ясмины ясминой вася васи васе васю васей ваня вани ване ваню ваней
        вова вовы вове вову вовой женя жени жене женю женей лены лене лену леной лёша леша лёши леши
        лёшей лешей лиза лизы лизе лизу лизой миша миши мише мишу мишей настя насти насте настю настей
        катя кати кате катю катей дима димы диме диму димой саша саши саше сашу сашей таня тани тане
        таню таней серёжа сережа серёжи сережи серёжей сережей юля юле юлю юлей паша паши паше пашу
        пашей ксюша ксюши ксюше ксюшу ксюшей света светы свете свету светой оля оли оле олю олей наташа
        наташи наташе наташу наташей петя пети пете петю петей витя вити вите витю витей рома ромы роме
        рому ромой коля коли коле колю колей юра юры юре юру юрой даша даши даше дашу дашей соня сони
        соне соню соней гриша гриши грише гришу гришей кирюша люда люды люде люду людой маня маша маши
        маше машу машей
        """.split(whereSeparator: \.isWhitespace).map(String.init))
    private static let personalLabel = regex(#"(?i)(?<![\p{L}\p{N}_])(?:фамилия|имя|отчество)[ \t]*[:=][ \t]*([А-ЯЁ][А-ЯЁа-яё]{1,35}(?:[-‑][А-ЯЁ][А-ЯЁа-яё]{1,35})?)(?![\p{L}\p{N}_@‑-]|\.[\p{L}\p{N}])"#)
    private static let fullNameLabel = regex(#"(?i)(?<![\p{L}\p{N}_])фио[ \t]*[:=][ \t]*[«\"']?([А-ЯЁ]{2,36}(?:[-‑][А-ЯЁ]{2,36})?(?:[ \u00a0\u202f]{1,8}[А-ЯЁ]{2,36}(?:[-‑][А-ЯЁ]{2,36})?){1,2})(?=[ \t]*(?:$|[»\"',;|}]|\.(?![\p{L}\p{N}])))"#)

    private static let greeting = regex(#"(?<![\p{L}\p{N}_])(?i:здравствуйте|привет|добрый день|доброе утро|добрый вечер)[ \u00a0\u202f]*,[ \u00a0\u202f]+("# + word + #")"# + end)

    static func ranges(in input: String, source: NSString, full: NSRange) -> [NSRange] {
        // Avoid additional scans on common ASCII-only logs and workbook metadata.
        guard input.utf8.contains(where: { (0xd0...0xd1).contains($0) }) else { return [] }
        var hits = personalLabel.matches(in: input, range: full).map { $0.range(at: 1) }
        hits += fullNameLabel.matches(in: input, range: full).map { $0.range(at: 1) }
        for match in greeting.matches(in: input, range: full) {
            let range = match.range(at: 1)
            if isGiven(source.substring(with: range).lowercased()) { hits.append(range) }
        }
        for pattern in [surnameThenInitials, initialsThenSurname] {
            hits += pattern.matches(in: input, range: full).compactMap { match in
                let value = source.substring(with: match.range(at: 1)).lowercased()
                return isSurname(value) ? match.range : nil
            }
        }
        let tokens = words.matches(in: input, range: full).map { match in
            (range: match.range, value: source.substring(with: match.range).lowercased())
        }

        func adjacent(_ index: Int) -> Bool {
            guard index > 0, index < tokens.count else { return false }
            let start = NSMaxRange(tokens[index - 1].range)
            let length = tokens[index].range.location - start
            guard (1...8).contains(length) else { return false }
            let gap = source.substring(with: NSRange(location: start, length: length))
            return gap.allSatisfy { $0 == " " || $0 == "\u{00a0}" || $0 == "\u{202f}" }
        }

        func span(_ start: Int, _ end: Int) -> NSRange {
            NSUnionRange(tokens[start].range, tokens[end].range)
        }

        for index in tokens.indices where adjacent(index) {
            let first = tokens[index - 1].value
            let second = tokens[index].value
            if isGiven(first), isPatronymic(second) {
                if adjacent(index + 1), isSurname(tokens[index + 1].value) {
                    hits.append(span(index - 1, index + 1))
                } else if adjacent(index - 1), isSurname(tokens[index - 2].value) {
                    hits.append(span(index - 2, index))
                } else {
                    hits.append(span(index - 1, index))
                }
            } else if (isGiven(first) && isSurname(second)) || (isSurname(first) && isGiven(second)) {
                hits.append(span(index - 1, index))
            }
        }
        return hits
    }

    private static func isGiven(_ value: String) -> Bool {
        givenNames.contains(value) || NameForms.given[value.replacingOccurrences(of: "ё", with: "е")] != nil
    }

    private static func isSurname(_ value: String) -> Bool {
        guard !isGiven(value) else { return false }
        let last = value.split(whereSeparator: { $0 == "-" || $0 == "‑" }).last.map(String.init) ?? value
        return irregularSurnames.contains(last)
            || (surnameEnding.firstMatch(in: last, range: NSRange(last.startIndex..., in: last)) != nil && !isPatronymic(last))
    }

    private static func isPatronymic(_ value: String) -> Bool {
        guard value.count >= 5, !isGiven(value) else { return false }
        return patronymicEnding.firstMatch(in: value, range: NSRange(value.startIndex..., in: value)) != nil
    }
}

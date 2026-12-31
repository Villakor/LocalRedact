using LocalRedact;
using System.Text.Json;

internal static class ClassifierTests
{
    internal static void Run()
    {
        static void Check(bool ok,string label) { if (!ok) throw new Exception("Classifier: "+label); }
        string demo = Community.Demo();
        Check(new[] { "<EMAIL_", "<IP_", "<JOB_" }.All(demo.Contains) &&
              !new[] { "demo@example.test", "192.0.2.17", "Инженер" }.Any(demo.Contains), "Community demo");
        Console.WriteLine("PASS Community demo");
        var expected = new Dictionary<string,string> {
            ["NAME"]="PERSONAL", ["PHONE"]="CONTACT", ["PASSPORT"]="IDENTITY", ["INCOME"]="FINANCIAL",
            ["CVV"]="PAYMENT", ["IP"]="NETWORK", ["SECRET"]="AUTHENTICATION", ["ORG"]="ORGANIZATION",
            ["MEDICAL"]="MEDICAL", ["JOB"]="EMPLOYMENT", ["CUSTOM"]="CUSTOM"
        };
        Check(DataClassifier.Groups.Count == expected.Count,"group count");
        foreach (var (kind,code) in expected)
            Check(DataClassifier.For(PolicyCatalog.Classify(kind).Id).Code == code,kind);
        foreach (var c in PolicyCatalog.Document.Categories)
            foreach (var alias in c.FieldAliases)
                Check(PolicyCatalog.Classify("VALUE",alias).Id==c.Id,alias);
        const string input = "Диагноз: Тест-77; Должность: Инженер; email: qa@example.test";
        var hits = Review.TextFindings(input,[]);
        Check(hits.Count==3 && hits[0].Kind=="MEDICAL" && hits[1].Kind=="JOB","explicit labels");
        var result=Review.SelectedText(input,hits,new HashSet<int>{hits[1].Id});
        var report=result.PolicyReport!;
        Check(report.Groups.Single(g=>g.Code=="MEDICAL").Processed==1 && report.Groups.Single(g=>g.Code=="EMPLOYMENT").Left==1,"summary");
        string json=JsonSerializer.Serialize(report,PolicyCatalog.JsonOptions);
        Check(json.Contains("groupCode") && !json.Contains("Тест-77") && !json.Contains("qa@example.test"),"report scope");
        Check(!new Redactor([]).HasMatch("Диагноз пока неизвестен"),"no context");
        var engine=new Redactor([]); Check(engine.Display(engine.Transform("Тест-77","blood_type")).StartsWith("<MEDICAL_"),"header");
        Check(engine.Display(engine.Transform("123","cvv"))=="<REMOVED>", "card rules");
        Console.WriteLine("PASS 11 groups, field bindings, medical labels, exclusion counts, report and card safeguards");
    }
}

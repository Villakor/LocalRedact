using LocalRedact;
using System.Text.Json;

internal static class RulePackageTests
{
    internal static void Run(string root, string[] files)
    {
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); }
        var entries = OrganizationDictionary.Entries;
        var engine = new Redactor([]);
        Check(engine.HasMatch("ООО «Организация Тест»") && engine.HasMatch("user@example.test"), "built-in rules");
        if (files.Length == 0)
        {
            Check(entries.Count == 0 && !engine.HasMatch("МаякТест"), "no automatic package");
            string sample = Path.Combine(root,"sample.json");
            File.WriteAllText(sample, """{"schemaVersion":1,"organizations":[{"key":"sample","names":["МаякТест","Маяк.Тест"],"qualified":["МТ"]}]}""");
            RulePackage.Install(sample);
            string installed = Path.Combine(AppStorage.Root,"organization.json");
            Check(File.ReadAllText(sample) == File.ReadAllText(installed) && !engine.HasMatch("МаякТест"), "immutable snapshot");
            foreach (string bad in new[]{"{}", "[]", File.ReadAllText(sample).Replace("Version\":1","Version\":2"),
                File.ReadAllText(sample).Replace("МаякТест","---"),
                """{"schemaVersion":1,"organizations":[{"key":"a","names":["Тест"],"qualified":[]},{"key":"b","names":["ТЕСТ"],"qualified":[]}]}"""})
            {
                string path = Path.Combine(root,"bad.json"); File.WriteAllText(path,bad);
                bool rejected=false;
                try { RulePackage.Install(path); } catch { rejected=true; }
                Check(rejected && File.ReadAllText(installed)==File.ReadAllText(sample),"invalid replacement");
            }
        }
        else
        {
            Check(entries.Count > 0,"package absent");
            foreach (var e in entries)
            foreach (string name in e.Names.Concat(e.Qualified.Select(x => "АО «"+x+"»")))
            {
                Check(OrganizationDictionary.Identity(name)==e.Key,"identity "+e.Key);
                Check(engine.Findings(name).Any(f=>f.Kind=="ORG" && f.Length==name.Length),"span "+name);
            }
            if (files.Length == 1)
            {
                Check(!engine.HasMatch("МТ МаякXТест СуперМаякТест"),"boundaries");
                Check(engine.Text("МаякТест Маяк.Тест")=="<ORG_1> <ORG_1_V2>","group");
                RulePackage.Remove();
                Check(engine.HasMatch("МаякТест"),"restart required");
            }
            else
            {
                var lines=File.ReadAllLines(files[0]);
                foreach(string line in lines) Check(new Redactor([]).Text(line)=="<ORG_1>","company span "+line);
                foreach(var test in JsonSerializer.Deserialize<string[][]>(File.ReadAllText(files[1]))!)
                    Check(new Redactor([]).Text(test[0])==test[1],"case "+test[0]);
                Console.WriteLine($"PASS {lines.Length} inputs, {lines.Select(OrganizationDictionary.Identity).Distinct().Count()} identities, {PolicyCatalog.Document.Requirements.Length} requirements");
            }
        }
        Console.WriteLine("PASS "+RulePackage.Status);
    }
}

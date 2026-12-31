using System.Text;

namespace LocalRedact;

public sealed record DetectedValue(int Start, int Length, string Kind, ClassifiedCategory Category, string? EntityKey, string Reason, FragmentTag? Fragment = null);
public sealed record PlannedFinding(DetectedValue Detection, string Action, bool Included, bool Locked, string Location);
public sealed record ProcessingPlan(string Fingerprint, string PolicyStamp, PlannedFinding[] Findings, string? Field, bool HasValue, int Length)
{
    internal FragmentScan? FragmentScan { get; init; }
    internal FragmentSession? FragmentSession { get; init; }
    public void EnsureAllowed()
    {
        if (Findings.Any(f => f.Locked && !f.Included))
            throw new ProcessingException("Профиль требует обработки обязательной категории. Уберите ручное исключение и повторите просмотр.");
    }
}
public static class ProcessingPlanner
{
    public static ProcessingPlan Create(string input, IEnumerable<DetectedValue> detections, string? profileId = null,
        IReadOnlySet<string>? excludedValues = null, string? field = null, string location = "Текст", FragmentSettings? fragments = null, string? knownStamp = null)
    {
        var profile = PolicyCatalog.GetProfile(profileId);
        var ordered = detections.OrderBy(d => d.Start).ToArray(); int previousEnd = 0;
        foreach (var d in ordered) {
            if (d.Start < previousEnd || d.Length < 1 || d.Start > input.Length - d.Length) throw new ProcessingException("Некорректные или пересекающиеся найденные участки.");
            previousEnd = d.Start + d.Length;
        }
        var findings = ordered.Select(d => new PlannedFinding(d,
            PolicyCatalog.Action(profile, d.Kind, d.Category),
            excludedValues?.Contains(input.Substring(d.Start, d.Length)) != true,
            (profile.EnforceRequired && d.Category.Required) || d.Fragment is not null, location)).ToArray();
        return new(Review.Fingerprint(Encoding.UTF8.GetBytes(input)), knownStamp ?? PolicyCatalog.Stamp(profile.Id, fragments), findings, field, !string.IsNullOrWhiteSpace(input), input.Length);
    }
    internal static string SanitizedContext(PlannedFinding current) =>
        current.Detection.Category.Name + " · [скрыто]";
}

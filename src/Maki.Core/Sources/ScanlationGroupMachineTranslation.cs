namespace Maki.Core.Sources;

public enum MachineTranslation { None, Suspect, Confirmed }

// Ported from classify_mtl in zzyil/AIO-Webtoon-Downloader (GPLv3, f8e57c1). Bare "AI" matches capitals only.
public static partial class ScanlationGroupMachineTranslation
{
    public static MachineTranslation Of(string? credit)
    {
        MachineTranslation? best = null;
        foreach (var member in ScanlationGroupPreference.Members(credit))
        {
            var verdict = OfName(member);
            if (best is null || verdict < best) best = verdict;
        }

        return best ?? MachineTranslation.None;
    }

    public static MachineTranslation OfName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return MachineTranslation.None;

        var spaced = Spaces().Replace(Separators().Replace(name.Trim(), " "), " ").Trim();
        var folded = spaced.ToLowerInvariant();
        if (Confirmed().IsMatch(folded) || AiTranslation().IsMatch(spaced)) return MachineTranslation.Confirmed;
        return Suspect().IsMatch(folded) || BareAi().IsMatch(spaced)
            ? MachineTranslation.Suspect
            : MachineTranslation.None;
    }

    [GeneratedRegex(@"[_./-]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(
        @"\bmtl\b|machine\w*\s*translat|\bgoogle\s*translat|\bdeepl\b|\bpapago\b|\bchatgpt\b|\bgpt\s*-?\s*[0-9]|\bauto\s*translat|\btranslated\s+by\s+(?:ai|machine|bot)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex Confirmed();

    [GeneratedRegex(@"\bAI\b(?=\s*(?i:translat|tl\b))", RegexOptions.CultureInvariant)]
    private static partial Regex AiTranslation();

    [GeneratedRegex(@"\bneural\b|\bbot\b", RegexOptions.CultureInvariant)]
    private static partial Regex Suspect();

    [GeneratedRegex(@"\bAI\b", RegexOptions.CultureInvariant)]
    private static partial Regex BareAi();
}

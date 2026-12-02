using System.Text.RegularExpressions;

namespace Maki.Core.Sources;

/// <summary>How sure a group's name is about machine translation. Ordered from best to worst.</summary>
public enum MachineTranslation
{
    None,
    Suspect,
    Confirmed,
}

/// <summary>
/// Reads machine translation off a scanlation group's name. Ported from classify_mtl in
/// zzyil/AIO-Webtoon-Downloader (sites/group_quality.py, GPLv3, commit f8e57c1).
/// A bare "AI" token only counts in capitals ("Aiden Scans" and "Rainbow Ai" are fine), and only
/// "AI" next to a translation word is certain. A match only demotes a group; it never drops one.
/// </summary>
public static partial class ScanlationGroupMachineTranslation
{
    /// <summary>The best verdict among a credit's members: a joint release with a human group had a human in the loop.</summary>
    public static MachineTranslation Of(string? credit)
    {
        var best = (MachineTranslation?)null;
        foreach (var member in ScanlationGroupPreference.Members(credit))
        {
            var verdict = OfName(member);
            if (best is null || verdict < best)
            {
                best = verdict;
            }
        }

        return best ?? MachineTranslation.None;
    }

    public static MachineTranslation OfName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return MachineTranslation.None;
        }

        var raw = name.Trim();
        var spaced = Spaces().Replace(Separators().Replace(raw, " "), " ").Trim();
        var folded = spaced.ToLowerInvariant();
        if (Confirmed().IsMatch(folded) || AiTranslation().IsMatch(spaced))
        {
            return MachineTranslation.Confirmed;
        }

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

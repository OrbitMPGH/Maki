namespace Maki.Metadata.Catalogue;

public static class CreditChannel
{
    public static CreditMatch? Select(
        IReadOnlyList<string> tokens, CreditIndex index, int maxWorks, int minRunChars, int minRunTokens)
    {
        if (index.IsEmpty || tokens.Count == 0) return null;
        if (!index.TryMatchLongestRun(tokens, CreditRole.Creator, minRunChars, minRunTokens, out var match, out _, out _))
            return null;

        return match.WorkCount > 0 && match.WorkCount <= maxWorks ? match : null;
    }
}

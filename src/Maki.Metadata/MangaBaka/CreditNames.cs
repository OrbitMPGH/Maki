namespace Maki.Metadata.MangaBaka;

public static class CreditNames {
    static readonly HashSet<string> Sentinels = new(OrdIgnoreCase) { "Anthology", "Various", "Various Artists", "Unknown", "N/A", "-", "TBA", };
    static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SentinelsSpan =
        Sentinels.GetAlternateLookup<ReadOnlySpan<char>>();
    public static bool IsPerson(string? name) => !Blank(name) && !Sentinels.Contains(name.Trim());
    public static bool IsPerson(ReadOnlySpan<char> name) => !name.IsWhiteSpace() && !SentinelsSpan.Contains(name.Trim());
}

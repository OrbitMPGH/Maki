namespace Maki.Metadata.MangaBaka;

public static class CreditNames
{
    private static readonly HashSet<string> Sentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Anthology", "Various", "Various Artists", "Unknown", "N/A", "-", "TBA",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SentinelsSpan =
        Sentinels.GetAlternateLookup<ReadOnlySpan<char>>();

    public static bool IsPerson(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !Sentinels.Contains(name.Trim());

    public static bool IsPerson(ReadOnlySpan<char> name) =>
        !name.IsWhiteSpace() && !SentinelsSpan.Contains(name.Trim());
}

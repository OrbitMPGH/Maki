namespace Maki.Core.Naming;

public static class FileNameSanitizer
{
    private static readonly char[] InvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    // Leaves headroom under ext4/btrfs 255-byte limit for language suffix, extension, ".partial", collision suffix, and trash prefix.
    public const int MaxBytes = 200;
    private const int TailBytes = 48;

    public static string Sanitize(string name)
    {
        var result = name;
        foreach (var c in InvalidChars)
            result = result.Replace(c.ToString(), string.Empty);

        // Control chars and trailing dots/spaces are invalid on Windows; leading dots hide files on Linux and are skipped by scans.
        result = TrimEdges(string.Concat(result.Where(c => !char.IsControl(c))));
        return result.Length == 0 ? "_" : AvoidReserved(Shorten(result));
    }

    private static string TrimEdges(string value)
    {
        string trimmed;
        do
        {
            trimmed = value;
            value = value.Trim().Trim('.');
        } while (value.Length != trimmed.Length);
        return value;
    }

    // "AUX" and "aux.foo" both name the device on Windows, so the stem before the first dot decides.
    private static string AvoidReserved(string value)
    {
        var dot = value.IndexOf('.');
        var stem = (dot < 0 ? value : value[..dot]).TrimEnd();
        return ReservedNames.Contains(stem) ? stem + "_" + value[stem.Length..] : value;
    }

    private static string Shorten(string value)
    {
        if (Encoding.UTF8.GetByteCount(value) <= MaxBytes)
            return value;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();
        var joint = $" ~{hash} ";
        var elements = TextElements(value);
        var tail = TrimEdges(TakeBytes(elements.AsEnumerable().Reverse(), TailBytes, reverse: true));
        var head = TrimEdges(TakeBytes(elements, MaxBytes - TailBytes - Encoding.UTF8.GetByteCount(joint), reverse: false));
        return TrimEdges(head + joint + tail);
    }

    private static List<string> TextElements(string value)
    {
        var elements = new List<string>();
        var e = StringInfo.GetTextElementEnumerator(value);
        while (e.MoveNext())
            elements.Add(e.GetTextElement());
        return elements;
    }

    private static string TakeBytes(IEnumerable<string> elements, int maxBytes, bool reverse)
    {
        var taken = new List<string>();
        var bytes = 0;
        foreach (var element in elements)
        {
            bytes += Encoding.UTF8.GetByteCount(element);
            if (bytes > maxBytes)
                break;
            taken.Add(element);
        }
        if (reverse)
            taken.Reverse();
        return string.Concat(taken);
    }
}

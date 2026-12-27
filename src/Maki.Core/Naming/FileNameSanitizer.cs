using System.Globalization;
using System.Security.Cryptography;
using System.Text;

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

    /// <summary>
    /// UTF-8 bytes a sanitized name may take. ext4 and btrfs cap a name at 255 bytes, and Maki adds
    /// to it afterwards: a language suffix, the extension, ".partial", a " [mb-id]" or " (2)"
    /// collision suffix, and the id prefix of a trashed file.
    /// </summary>
    public const int MaxBytes = 200;

    /// <summary>As <see cref="MaxBytes"/> where <see cref="LongestName"/> is 143.</summary>
    internal const int ShortMaxBytes = 110;

    private const int TailBytes = 48;

    private static volatile bool shortNames;

    /// <summary>
    /// The longest file name the library's folders take, in UTF-8 bytes (and so in UTF-16 units too). 255 on
    /// most filesystems; an encrypted Synology share (eCryptfs) takes 143.
    /// </summary>
    public static int LongestName => shortNames ? 143 : 255;

    /// <summary>Keeps every name made from now on short enough for a folder that failed <see cref="LongNamesFit"/>.</summary>
    public static void UseShortNames() => shortNames = true;

    /// <summary>Whether <paramref name="folder"/> takes a name of 200 bytes. Writes and removes an empty file.</summary>
    public static bool LongNamesFit(string folder)
    {
        const string start = ".maki-name-probe-";
        try
        {
            using var _ = new FileStream(System.IO.Path.Combine(folder, start + new string('x', 200 - start.Length)),
                FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (PathTooLongException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Anything else says nothing about lengths.
            return true;
        }
    }

    /// <summary>The path to build <paramref name="target"/> under before it is moved into place, beside it and never too long. A name that had to be cut carries a hash of all of it, so two chapters alike up to the cut stay apart.</summary>
    public static string PartialPath(string target, string suffix = ".partial")
    {
        var name = System.IO.Path.GetFileName(target);
        if (Encoding.UTF8.GetByteCount(name) + suffix.Length > LongestName)
        {
            var mark = $".{HashOf(name)}";
            var cut = Fit(name, LongestName - suffix.Length - mark.Length);
            name = System.IO.Path.GetFileNameWithoutExtension(cut) + mark + System.IO.Path.GetExtension(cut);
        }

        return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(target) ?? "", name + suffix);
    }

    /// <summary><paramref name="name"/> with <paramref name="mark"/> (" (2)") ahead of its extension, the stem cut where the two would be too long.</summary>
    public static string WithMark(string name, string mark)
    {
        var extension = System.IO.Path.GetExtension(name);
        return System.IO.Path.GetFileNameWithoutExtension(Fit(name, LongestName - Encoding.UTF8.GetByteCount(mark))) + mark + extension;
    }

    private static string HashOf(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();

    /// <summary>Shortens the stem of <paramref name="name"/> by whole characters until it fits <paramref name="maxBytes"/> of UTF-8. The extension stays.</summary>
    public static string Fit(string name, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(name) <= maxBytes)
        {
            return name;
        }

        var extension = Path.GetExtension(name);
        if (Encoding.UTF8.GetByteCount(extension) > maxBytes / 2)
        {
            extension = string.Empty;
        }

        var budget = maxBytes - Encoding.UTF8.GetByteCount(extension);
        var stem = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(name[..^extension.Length]);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            budget -= Encoding.UTF8.GetByteCount(element);
            if (budget < 0)
            {
                break;
            }

            stem.Append(element);
        }

        return stem + extension;
    }

    /// <summary>Makes a string safe to use as a folder or file name on Windows and Linux.</summary>
    public static string Sanitize(string name) => Sanitize(name, shortNames ? ShortMaxBytes : MaxBytes);

    internal static string Sanitize(string name, int maxBytes)
    {
        var result = name;
        foreach (var c in InvalidChars)
        {
            result = result.Replace(c.ToString(), string.Empty);
        }

        // Control chars and trailing dots and spaces are invalid on Windows; a leading dot hides
        // the name on Linux, and Maki's own import and health scans skip dot folders.
        result = TrimEdges(new string(result.Where(c => !char.IsControl(c)).ToArray()));
        if (result.Length == 0)
        {
            return "_";
        }

        return AvoidReserved(Shorten(result, maxBytes));
    }

    private static string TrimEdges(string value)
    {
        string trimmed;
        do
        {
            trimmed = value;
            value = value.Trim().Trim('.');
        }
        while (value.Length != trimmed.Length);

        return value;
    }

    /// <summary>"AUX" and "aux.foo" both name the device on Windows, so the part before the first dot decides.</summary>
    private static string AvoidReserved(string value)
    {
        var dot = value.IndexOf('.');
        var stem = (dot < 0 ? value : value[..dot]).TrimEnd();
        return ReservedNames.Contains(stem) ? stem + "_" + value[stem.Length..] : value;
    }

    /// <summary>
    /// Keeps the start and the end of an over-long name, since the end is where a chapter format puts
    /// the volume and chapter, and joins them with a hash of the whole name so two names that differ
    /// only in the dropped middle stay apart.
    /// </summary>
    private static string Shorten(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        var joint = $" ~{HashOf(value)} ";
        var elements = TextElements(value);
        var tail = TrimEdges(TakeBytes(elements.AsEnumerable().Reverse(), TailBytes, reverse: true));
        var head = TrimEdges(TakeBytes(elements, maxBytes - TailBytes - Encoding.UTF8.GetByteCount(joint), reverse: false));
        return TrimEdges(head + joint + tail);
    }

    private static List<string> TextElements(string value)
    {
        var elements = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(value);
        while (enumerator.MoveNext())
        {
            elements.Add(enumerator.GetTextElement());
        }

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
            {
                break;
            }

            taken.Add(element);
        }

        if (reverse)
        {
            taken.Reverse();
        }

        return string.Concat(taken);
    }
}

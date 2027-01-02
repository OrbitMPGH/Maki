using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Maki.Core.Io;

/// <summary>
/// Text written before UTF-8 was the rule: ComicInfo.xml saved by an old Windows tool, page names in a
/// zip from a Japanese or Western DOS code page. Read as UTF-8 every such character turns into the same
/// replacement mark, and Maki writes files back, so the original was lost for good.
/// </summary>
public static partial class LegacyText
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private static readonly Encoding ShiftJis = CodePage(932);
    private static readonly Encoding Windows1252 = CodePage(1252);
    private static readonly Encoding Dos437 = CodePage(437);

    /// <summary>
    /// Opens a comic for reading with <see cref="ZipNames"/> for entries that do not say they are UTF-8.
    /// Use it for every comic: two readers that disagree on a page's name cannot find each other's page.
    /// </summary>
    public static ZipArchive OpenZip(string path) => ZipFile.Open(path, ZipArchiveMode.Read, ZipNames);

    /// <summary>The names of zip entries that do not say what they are written in.</summary>
    public static Encoding ZipNames { get; } = new ZipNameEncoding();

    /// <summary>
    /// Decodes a text file: by its byte order mark, as UTF-8 when it is valid, then by the encoding the
    /// XML declaration names, then as Shift-JIS when that gives kana, and as Windows-1252 otherwise.
    /// </summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..] or [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..])
        {
            using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
            return reader.ReadToEnd();
        }

        if (TryDecode(StrictUtf8, bytes) is { } utf8)
        {
            return utf8;
        }

        if (Declared(bytes) is { } declared && TryDecode(declared, bytes) is { } said)
        {
            return said;
        }

        return TryDecode(ShiftJis, bytes) is { } japanese && Kana().IsMatch(japanese) ? japanese : Windows1252.GetString(bytes);
    }

    private static Encoding? Declared(byte[] bytes)
    {
        var head = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 200));
        if (XmlEncoding().Match(head) is not { Success: true } match)
        {
            return null;
        }

        try
        {
            var name = match.Groups[1].Value;
            var encoding = CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
            // Its bytes were not valid UTF-8, and a UTF-16 file cannot have shown a readable declaration.
            return encoding is UTF8Encoding or UnicodeEncoding or UTF32Encoding ? null : CodePage(encoding.CodePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryDecode(Encoding encoding, byte[] bytes)
    {
        try
        {
            return encoding.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static Encoding CodePage(int codePage) =>
        CodePagesEncodingProvider.Instance.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ExceptionFallback)
        ?? Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ExceptionFallback);

    [GeneratedRegex("""<\?xml[^>]*?encoding\s*=\s*["']([\w.:-]+)["']""")]
    private static partial Regex XmlEncoding();

    [GeneratedRegex(@"[\u3041-\u30FA]")]
    private static partial Regex Kana();

    // Two in a row: an accented DOS letter and the plain one after it can pass for a single kana.
    [GeneratedRegex(@"[\u3041-\u30FE\u4E00-\u9FFF]{2}")]
    private static partial Regex JapaneseRun();

    /// <summary>
    /// UTF-8 when the bytes are valid, Shift-JIS when that reads as Japanese, DOS code page 437 otherwise.
    /// 437 gives every byte a character of its own, so two names never read as one.
    /// </summary>
    private sealed class ZipNameEncoding : Encoding
    {
        public override string EncodingName => "Zip entry names";

        public override string GetString(byte[] bytes, int index, int count)
        {
            var name = bytes.AsSpan(index, count).ToArray();
            if (TryDecode(StrictUtf8, name) is { } utf8)
            {
                return utf8;
            }

            return TryDecode(ShiftJis, name) is { } japanese && JapaneseRun().IsMatch(japanese) ? japanese : Dos437.GetString(name);
        }

        public override int GetCharCount(byte[] bytes, int index, int count) => GetString(bytes, index, count).Length;

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            var text = GetString(bytes, byteIndex, byteCount);
            text.CopyTo(0, chars, charIndex, text.Length);
            return text.Length;
        }

        public override int GetMaxCharCount(int byteCount) => byteCount + 1;
        public override int GetByteCount(char[] chars, int index, int count) => UTF8.GetByteCount(chars, index, count);
        public override int GetMaxByteCount(int charCount) => UTF8.GetMaxByteCount(charCount);

        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
            UTF8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
    }
}

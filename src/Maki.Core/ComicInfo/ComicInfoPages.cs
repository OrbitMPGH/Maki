using System.Xml;
using System.Xml.Serialization;
using Maki.Core.Images;
using Maki.Core.Quality;

namespace Maki.Core.ComicInfo;

// String attributes keep parsing resilient to non-standard casing/blanks from third-party tools.
public class ComicPageInfo
{
    [XmlAttribute] public string? Image { get; set; }
    [XmlAttribute] public string? Type { get; set; }
    [XmlAttribute] public string? DoublePage { get; set; }
    [XmlAnyAttribute] public XmlAttribute[]? Other { get; set; }
}

public sealed record ComicInfoProvenance(string? Source, string? Url, QualityTier Tier);

public static class ComicInfoPages
{
    public static List<ComicPageInfo>? Build(int pageCount, IReadOnlyList<bool>? widePages) =>
        pageCount <= 0
            ? null
            : [.. Enumerable.Range(0, pageCount).Select(i => new ComicPageInfo
            {
                Image = i.ToString(CultureInfo.InvariantCulture),
                Type = i == 0 ? "FrontCover" : null,
                DoublePage = widePages is not null && i < widePages.Count && widePages[i] ? "true" : null,
            })];

    public static List<bool> WideFromFiles(IReadOnlyList<string> pageFiles) => [.. pageFiles.Select(IsWideFile)];

    public static bool IsWideFile(string file)
    {
        try
        {
            var header = ImageCodec.IdentifyFile(file);
            return header.Width > header.Height;
        }
        catch (Exception) { return false; }
    }

    public static List<bool> WideFromArchive(ZipArchive archive, IReadOnlyList<string> pageNames)
    {
        var result = new List<bool>(pageNames.Count);
        var buffer = ArrayPool<byte>.Shared.Rent(ImageCodec.HeaderPrefixBytes);
        try
        {
            foreach (var name in pageNames)
            {
                try
                {
                    if (archive.GetEntry(name) is not { } entry)
                    {
                        result.Add(false);
                        continue;
                    }

                    var toRead = (int)Math.Min(ImageCodec.HeaderPrefixBytes, entry.Length);
                    using var stream = entry.Open();
                    var read = stream.ReadAtLeast(buffer.AsSpan(0, toRead), toRead, throwOnEndOfStream: false);
                    var header = ImageCodec.TryIdentify(buffer.AsSpan(0, read));
                    result.Add(header is { } h && h.Width > h.Height);
                }
                catch (Exception) { result.Add(false); }
            }
            return result;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static string? NotesFor(ComicInfoProvenance? provenance)
    {
        if (provenance is null)
            return null;

        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(provenance.Source)) parts.Add($"Source: {provenance.Source.Trim()}");
        if (!string.IsNullOrWhiteSpace(provenance.Url)) parts.Add($"URL: {provenance.Url.Trim()}");
        if (provenance.Tier != QualityTier.Unknown) parts.Add($"Quality: {provenance.Tier}");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}

using Maki.Core.Naming;
using Maki.Core.Parsing;

namespace Maki.Core.Import;

/// <summary>Splits a multi-volume pack with one folder per volume into separate <see cref="ComicSource"/> slices.</summary>
public static class VolumePackSplitter
{
    public static IReadOnlyList<ComicSource> Split(ComicSource source)
    {
        if (source.Pages.Count == 0 || source.Entry is not null || source.Slice is not null)
            return [source];

        var groups = new Dictionary<string, (int Volume, long Pages)>(StringComparer.Ordinal);
        foreach (var page in source.Pages)
        {
            // Any page outside a single-volume folder means the pack is not cleanly divided; keep it whole.
            if (VolumeFolderOf(page) is not { } folder) return [source];

            groups[folder.Prefix] = groups.TryGetValue(folder.Prefix, out var seen)
                ? (seen.Volume, seen.Pages + 1)
                : (folder.Volume, 1);
        }

        if (groups.Count < 2 || groups.Values.Select(g => g.Volume).Distinct().Count() != groups.Count)
            return [source];

        return groups
            .OrderBy(g => g.Value.Volume)
            .Select(g => source with
            {
                Name = FileNameSanitizer.Sanitize(Path.GetFileName(g.Key.TrimEnd('/'))) + ".cbz",
                Kind = ComicSourceKind.Cbz,
                Size = source.Size * g.Value.Pages / source.Pages.Count,
                Pages = source.Pages.Where(p => Normalized(p).StartsWith(g.Key, StringComparison.Ordinal)).ToList(),
                Slice = g.Key
            })
            .ToList();
    }

    private static (string Prefix, int Volume)? VolumeFolderOf(string page)
    {
        var segments = Normalized(page).Split('/');
        var prefix = "";
        for (var i = 0; i < segments.Length - 1; i++)
        {
            prefix += segments[i] + "/";
            if (ReleaseNameParser.ParseFileName(segments[i]) is { IsVolume: true, VolumeEnd: null, Volume: { } volume })
                return (prefix, volume);
        }

        return null;
    }

    private static string Normalized(string page) => page.Replace('\\', '/');
}

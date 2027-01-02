using System.Text.Json;
using Maki.Core.Entities;
using Maki.Core.Paths;

namespace Maki.Api.Services;

/// <param name="Path">The library root, or a folder in it when only that one was left out.</param>
/// <param name="Reason">One of <see cref="HealthScanProblems.Offline"/>, <c>Denied</c>, <c>Link</c> or
/// <c>Unreadable</c>. A code, since a scan runs with no reader and its page is read in any language.</param>
public record SkippedRoot(int Id, string Path, string Reason);

/// <summary>
/// What a scan could not look at. Kept as JSON in <see cref="HealthScan.Error"/>; a row written before
/// this holds an English sentence there, which <see cref="Parse"/> answers null for.
/// </summary>
/// <param name="Unread">Files that could not be read, counted per root.</param>
public record HealthScanProblems(List<SkippedRoot> Roots, Dictionary<int, int>? Unread = null)
{
    public const string Offline = "offline";
    public const string Denied = "denied";
    public const string Link = "link";
    public const string Unreadable = "unreadable";

    public static HealthScanProblems? Parse(string? stored)
    {
        if (stored is not ['{', ..]) return null;
        try
        {
            return JsonSerializer.Deserialize<HealthScanProblems>(stored, HealthScanService.Json) is { Roots: not null } problems ? problems : null;
        }
        catch (JsonException) { return null; }
    }

    public static string WithRoot(string? stored, RootFolder root, Exception ex) => With(stored, root, root.Path, ex);

    /// <summary>One folder of a root the scan went on without. Named once, however many files are in it.</summary>
    public static string WithFolder(string? stored, RootFolder root, string folder, Exception ex) =>
        Parse(stored)?.Roots.Any(r => r.Id == root.Id && r.Path == folder) == true ? stored! : With(stored, root, folder, ex);

    private static string With(string? stored, RootFolder root, string path, Exception ex)
    {
        var problems = Parse(stored) ?? new([]);
        problems.Roots.Add(new(root.Id, path, ex switch
        {
            UnauthorizedAccessException => Denied,
            InvalidOperationException => Link,
            // Listing a share that does not answer would hang the scan here instead.
            _ when RootAvailability.IsStalled(root.Path) => Offline,
            _ => LibraryPaths.RootListable(root.Path) ? Unreadable : Offline,
        }));
        return JsonSerializer.Serialize(problems, HealthScanService.Json);
    }

    public static string WithFile(string? stored, int rootId)
    {
        var problems = Parse(stored) ?? new([]);
        var unread = new Dictionary<int, int>(problems.Unread ?? []);
        unread[rootId] = unread.GetValueOrDefault(rootId) + 1;
        return JsonSerializer.Serialize(problems with { Unread = unread }, HealthScanService.Json);
    }

    /// <summary>
    /// What is still unseen after the newest scans, given newest first: back to the last scan of the
    /// whole library, without the roots a newer scan of their own has covered since.
    /// </summary>
    /// <returns>The old English text of a row from before this format as <c>Stored</c>.</returns>
    public static (List<SkippedRoot> Roots, Dictionary<int, int> Unread, string? Stored) Outstanding(IEnumerable<HealthScan> newestFirst)
    {
        var roots = new List<SkippedRoot>();
        var seen = new HashSet<(int, string)>();
        var covered = new HashSet<int>();
        var unread = new Dictionary<int, int>();
        string? stored = null;
        foreach (var scan in newestFirst.Where(s => s.FinishedAt != null))
        {
            var problems = Parse(scan.Error);
            if (problems == null) stored ??= scan.Error;
            foreach (var (root, count) in problems?.Unread ?? [])
                if (!covered.Contains(root)) unread[root] = Math.Max(unread.GetValueOrDefault(root), count);
            roots.AddRange((problems?.Roots ?? []).Where(r => !covered.Contains(r.Id) && seen.Add((r.Id, r.Path))));
            // One that failed covered nothing for sure.
            if (scan.SeriesId != null || scan.FileIdsJson != "[]" || scan.Status == "failed") continue;
            if (scan.RootFolderId is not { } id) break;
            covered.Add(id);
        }
        return (roots, unread, stored);
    }
}

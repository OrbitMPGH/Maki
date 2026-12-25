using System.Text.Json;
using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <param name="Reason">One of <see cref="HealthScanProblems.Offline"/>, <c>Denied</c>, <c>Link</c> or
/// <c>Unreadable</c>. A code, since a scan runs with no reader and its page is read in any language.</param>
public record SkippedRoot(int Id, string Path, string Reason);

/// <summary>
/// What a scan could not look at. Kept as JSON in <see cref="HealthScan.Error"/>; a row written before
/// this holds an English sentence there, which <see cref="Parse"/> answers null for.
/// </summary>
public record HealthScanProblems(List<SkippedRoot> Roots, int Files)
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

    public static string WithRoot(string? stored, RootFolder root, Exception ex)
    {
        var problems = Parse(stored) ?? new([], 0);
        problems.Roots.Add(new(root.Id, root.Path, ex switch
        {
            UnauthorizedAccessException => Denied,
            InvalidOperationException => Link,
            _ => Directory.Exists(root.Path) ? Unreadable : Offline,
        }));
        return JsonSerializer.Serialize(problems, HealthScanService.Json);
    }

    public static string WithFile(string? stored)
    {
        var problems = Parse(stored) ?? new([], 0);
        return JsonSerializer.Serialize(problems with { Files = problems.Files + 1 }, HealthScanService.Json);
    }

    /// <summary>
    /// What is still unseen after the newest scans, given newest first: back to the last scan of the
    /// whole library, without the roots a newer scan of their own has covered since.
    /// </summary>
    /// <returns>The old English text of a row from before this format as <c>Stored</c>.</returns>
    public static (List<SkippedRoot> Roots, int Files, string? Stored) Outstanding(IEnumerable<HealthScan> newestFirst)
    {
        var roots = new List<SkippedRoot>();
        var seen = new HashSet<int>();
        var files = 0;
        string? stored = null;
        foreach (var scan in newestFirst.Where(s => s.FinishedAt != null))
        {
            var problems = Parse(scan.Error);
            if (problems == null) stored ??= scan.Error;
            else if (files == 0) files = problems.Files;
            roots.AddRange((problems?.Roots ?? []).Where(r => seen.Add(r.Id)));
            if (scan.SeriesId != null || scan.FileIdsJson != "[]") continue;
            if (scan.RootFolderId is not { } id) break;
            seen.Add(id);
        }
        return (roots, files, stored);
    }
}

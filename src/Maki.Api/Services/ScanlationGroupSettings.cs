using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Reads and writes the global scanlation group lists (<see cref="SettingKeys.ScanlationGroups"/>) and
/// combines them with a series' own (<see cref="Series.PreferredGroups"/>, <see cref="Series.BlockedGroups"/>).
/// </summary>
public static class ScanlationGroupSettings
{
    private sealed record Stored(List<string>? Preferred, List<string>? Blocked);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<ScanlationGroupPreference> GlobalAsync(IAppSettings settings, CancellationToken ct)
    {
        var raw = await settings.GetAsync(SettingKeys.ScanlationGroups, ct);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ScanlationGroupPreference.None;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(raw, Json);
            return ScanlationGroupPreference.Of(stored?.Preferred, stored?.Blocked);
        }
        catch (JsonException)
        {
            return ScanlationGroupPreference.None;
        }
    }

    public static Task SaveGlobalAsync(IAppSettings settings, ScanlationGroupPreference groups, CancellationToken ct) =>
        settings.SetAsync(SettingKeys.ScanlationGroups,
            groups.IsEmpty ? null : JsonSerializer.Serialize(new Stored([.. groups.Preferred], [.. groups.Blocked]), Json), ct);

    public static ScanlationGroupPreference OfSeries(Series series) =>
        ScanlationGroupPreference.Of(series.PreferredGroups, series.BlockedGroups);

    /// <summary>What applies to a series: its own lists combined with the global ones.</summary>
    public static async Task<ScanlationGroupPreference> ForSeriesAsync(
        IAppSettings settings, Series series, CancellationToken ct) =>
        ScanlationGroupPreference.Combine(await GlobalAsync(settings, ct), OfSeries(series));

    /// <summary>
    /// As <see cref="ForSeriesAsync(IAppSettings, Series, CancellationToken)"/>, read by id. Null for a source
    /// that lists one upload per chapter, where there is nothing to choose and nothing to read.
    /// </summary>
    public static async Task<ScanlationGroupPreference?> ForSeriesAsync(
        IAppSettings settings, MakiDbContext db, ISource source, int seriesId, CancellationToken ct)
    {
        if (source is not IScanlationGroupSource)
        {
            return null;
        }

        var own = await db.Series.AsNoTracking()
            .Where(s => s.Id == seriesId)
            .Select(s => new { s.PreferredGroups, s.BlockedGroups })
            .FirstOrDefaultAsync(ct);
        return ScanlationGroupPreference.Combine(await GlobalAsync(settings, ct),
            ScanlationGroupPreference.Of(own?.PreferredGroups, own?.BlockedGroups));
    }

    /// <summary>
    /// The uploads the sync keeps on a mapping (<see cref="ScanlationGroupChoice.Kept"/>), for one chapter
    /// or, with <paramref name="chapterId"/> null, all of them: a chapter with a file keeps the upload
    /// the file came from when this mapping's source made it, else the one its link names.
    /// </summary>
    public static async Task<KeptUploads> KeptAsync(
        MakiDbContext db, SourceMapping mapping, int? chapterId, CancellationToken ct)
    {
        var mappingId = mapping.Id;
        var sourceName = mapping.SourceName;
        var links = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.SourceMappingId == mappingId && (chapterId == null || l.ChapterId == chapterId))
            .Where(l => l.Parts != null || l.Chapter!.ChapterFileId != null)
            .Select(l => new
            {
                l.SourceChapterId,
                l.Parts,
                HasFile = l.Chapter!.ChapterFileId != null,
                FileSource = l.Chapter!.ChapterFile!.SourceName,
                FileUpload = l.Chapter!.ChapterFile!.SourceChapterId,
            })
            .ToListAsync(ct);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in links)
        {
            var fileUpload = FileUpload(sourceName, l.FileSource, l.FileUpload);
            ids.UnionWith(ScanlationGroupChoice.Kept(l.SourceChapterId, l.Parts, l.HasFile, fileUpload));
            if (l.HasFile)
            {
                files.UnionWith(ScanlationGroupChoice.Kept(l.SourceChapterId, null, true, fileUpload));
            }
        }

        return new KeptUploads(ids, files);
    }

    /// <summary>The upload a chapter's file came from, when the mapping's own source made it; null otherwise.</summary>
    public static string? FileUpload(string mappingSource, string? fileSource, string? fileUpload) =>
        string.Equals(fileSource, mappingSource, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(fileUpload)
            ? fileUpload
            : null;
}

/// <param name="Ids">Every upload kept on the mapping, fold parts included.</param>
/// <param name="Files">Those kept because a chapter's file came from them.</param>
public sealed record KeptUploads(IReadOnlySet<string> Ids, IReadOnlySet<string> Files);

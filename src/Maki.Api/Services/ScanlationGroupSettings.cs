using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class ScanlationGroupSettings
{
    private sealed record Stored(List<string>? Preferred, List<string>? Blocked);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<ScanlationGroupPreference> GlobalAsync(IAppSettings settings, CancellationToken ct)
    {
        var raw = await settings.GetAsync(SettingKeys.ScanlationGroups, ct);
        if (string.IsNullOrWhiteSpace(raw)) return ScanlationGroupPreference.None;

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

    public static async Task<ScanlationGroupPreference> ForSeriesAsync(
        IAppSettings settings, Series series, CancellationToken ct) =>
        ScanlationGroupPreference.Combine(await GlobalAsync(settings, ct), OfSeries(series));

    public static async Task<ScanlationGroupPreference?> ForSeriesAsync(
        IAppSettings settings, MakiDbContext db, ISource source, int seriesId, CancellationToken ct)
    {
        if (source is not IScanlationGroupSource) return null;

        var own = await db.Series.AsNoTracking()
            .Where(s => s.Id == seriesId)
            .Select(s => new { s.PreferredGroups, s.BlockedGroups })
            .FirstOrDefaultAsync(ct);
        return ScanlationGroupPreference.Combine(await GlobalAsync(settings, ct),
            ScanlationGroupPreference.Of(own?.PreferredGroups, own?.BlockedGroups));
    }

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
            if (l.HasFile) files.UnionWith(ScanlationGroupChoice.Kept(l.SourceChapterId, null, true, fileUpload));
        }

        return new KeptUploads(ids, files);
    }

    public static string? FileUpload(string mappingSource, string? fileSource, string? fileUpload) =>
        string.Equals(fileSource, mappingSource, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(fileUpload)
            ? fileUpload
            : null;
}

public sealed record KeptUploads(IReadOnlySet<string> Ids, IReadOnlySet<string> Files);

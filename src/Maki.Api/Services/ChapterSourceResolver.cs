using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public record ResolvedChapterSource(SourceMapping Mapping, ISource Source, string SourceChapterId, bool Locked = false);

public sealed class ChapterUnavailableException(string key, string message) : InvalidOperationException(message)
{
    public const string NotListed = "error.download.notListed";

    public string Key { get; } = key;
}

public sealed class SourceRateLimitedException(string sourceName, TimeSpan? retryAfter)
    : RateLimitException($"Rate limited by {sourceName} while finding the chapter", retryAfter)
{
    public string SourceName { get; } = sourceName;
}

public class ChapterSourceResolver(SourceRegistry sourceRegistry, SourceAvailability sourceAvailability,
    SourceChapterListCache chapterLists, SourceOrderService sourceOrder,
    ChapterListingSchedule? listingSchedule = null, IAppSettings? appSettings = null)
{
    public async Task<IReadOnlyList<SourceMapping>> OrderAsync(
        MakiDbContext db, int seriesId, IReadOnlyCollection<SourceMapping> mappings, CancellationToken ct) =>
        (await sourceOrder.OrderAsync(db, seriesId, mappings, ct)).Ordered;

    public async Task<bool> HasEnabledMappingAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        return await db.SourceMappings
            .AnyAsync(m => m.SeriesId == seriesId && m.Enabled && !disabledSources.Contains(m.SourceName), ct);
    }

    public async Task<HashSet<int>> SeriesWithEnabledMappingAsync(
        MakiDbContext db, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var mapped = await db.SourceMappings
            .Where(m => seriesIds.Contains(m.SeriesId) && m.Enabled && !disabledSources.Contains(m.SourceName))
            .Select(m => m.SeriesId).Distinct().ToListAsync(ct);
        return [.. mapped];
    }

    public async Task<ResolvedChapterSource> ResolveAsync(
        MakiDbContext db, Chapter chapter, int? preferMappingId, CancellationToken ct,
        IReadOnlyCollection<int>? excludeMappingIds = null, bool requireExactMatch = false,
        bool onlyPreferred = false, IReadOnlySet<string>? lastResortSources = null)
    {
        var mappings = await CandidatesAsync(
            db, chapter.SeriesId, preferMappingId, excludeMappingIds, onlyPreferred, lastResortSources, ct);

        if (mappings.Count == 0)
            throw new ChapterUnavailableException(EnqueueRefusedException.NoMapping, "Series has no enabled source mappings");

        var errors = new List<string>();
        SourceRateLimitedException? rateLimited = null;
        ResolvedChapterSource? locked = null;
        foreach (var mapping in mappings)
        {
            var source = sourceRegistry.Find(mapping.SourceName);
            if (source is null) continue;

            try
            {
                var listed = await ResolveSourceChapterAsync(db, source, mapping, chapter, ct, requireExactMatch);
                if (listed is { Locked: true })
                {
                    // Another source may have it free now; a locked copy is only the answer when none does.
                    locked ??= new ResolvedChapterSource(mapping, source, listed.SourceChapterId, Locked: true);
                    continue;
                }

                if (listed != null) return new ResolvedChapterSource(mapping, source, listed.SourceChapterId);

                errors.Add($"{source.Name}: chapter not listed");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (RateLimitDetector.IsRateLimit(ex, out var retryAfter))
            {
                // Another mapping may still have it; only when none does is the rate limit the answer,
                // so the caller backs the source off instead of spending a retry attempt on it.
                rateLimited ??= new SourceRateLimitedException(mapping.SourceName, retryAfter);
                errors.Add($"{source.Name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                errors.Add($"{source.Name}: {ex.Message}");
            }
        }

        if (locked is not null) return locked;

        if (rateLimited is not null) throw rateLimited;

        throw new ChapterUnavailableException(ChapterUnavailableException.NotListed,
            $"Chapter {chapter.Number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} unavailable on all sources ({string.Join("; ", errors)})");
    }

    public async Task<List<SourceMapping>> CandidateOrderAsync(
        MakiDbContext db, int seriesId, IReadOnlySet<string>? lastResortSources, CancellationToken ct) =>
        [.. (await CandidatesAsync(db, seriesId, null, null, false, lastResortSources, ct))
            .Where(m => sourceRegistry.Find(m.SourceName) is not null)];

    private async Task<List<SourceMapping>> CandidatesAsync(
        MakiDbContext db, int seriesId, int? preferMappingId, IReadOnlyCollection<int>? excludeMappingIds,
        bool onlyPreferred, IReadOnlySet<string>? lastResortSources, CancellationToken ct)
    {
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var query = db.SourceMappings
            .Where(m => m.SeriesId == seriesId && m.Enabled && !disabledSources.Contains(m.SourceName));

        if (onlyPreferred && preferMappingId is { } only) query = query.Where(m => m.Id == only);

        if (excludeMappingIds is { Count: > 0 }) query = query.Where(m => !excludeMappingIds.Contains(m.Id));

        return (await OrderAsync(db, seriesId, await query.ToListAsync(ct), ct))
            .OrderBy(m => m.Id == preferMappingId ? 0 : 1)
            .ThenBy(m => lastResortSources?.Contains(m.SourceName) == true ? 1 : 0).ToList();
    }

    private async Task<SourceChapter?> ResolveSourceChapterAsync(
        MakiDbContext db, ISource source, SourceMapping mapping, Chapter chapter, CancellationToken ct,
        bool requireExactMatch = false)
    {
        if (source is INewestFirstChapterSource && listingSchedule is not null && !listingSchedule.FullDue(mapping.Id))
        {
            if (chapter.EditedAt is null &&
                chapterLists.TryGetFresh(source, mapping.SourceSeriesId, mapping.LanguageFilter) is { } fresh &&
                Match(fresh, chapter, requireExactMatch) is { } listed)
                return listed;

            var stored = await db.ChapterSourceLinks.AsNoTracking()
                .Where(l => l.SourceMappingId == mapping.Id && l.ChapterId == chapter.Id)
                .Select(l => l.SourceChapterId).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrEmpty(stored))
                return new SourceChapter(source.Name, mapping.SourceSeriesId, stored, chapter.NumberRaw,
                    chapter.Number, chapter.Volume, chapter.Title, chapter.Language, chapter.ReleaseDate);
        }

        // A renumbered chapter is listed under the source's own number, so its link says which entry it is.
        if (chapter.EditedAt is not null &&
            await db.ChapterSourceLinks.AsNoTracking()
                .FirstOrDefaultAsync(l => l.SourceMappingId == mapping.Id && l.ChapterId == chapter.Id, ct) is { } link)
        {
            var linked = await ListingAsync(db, source, mapping, chapter.SeriesId, chapter.Id, ct);
            if (link.Parts is not null) return await FoldedAsync(db, linked, mapping, chapter, ct);

            var sameLanguage = linked.Where(c => SourceLanguages.Same(c.Language, chapter.Language)).ToList();
            if (link.SourceChapterId.Length > 0 &&
                sameLanguage.FirstOrDefault(c => c.SourceChapterId == link.SourceChapterId) is { } byId)
                return byId;

            // An upload another chapter's link names is that chapter's, whatever number it is listed under now.
            var taken = (await db.ChapterSourceLinks.AsNoTracking()
                    .Where(l => l.SourceMappingId == mapping.Id && l.ChapterId != chapter.Id)
                    .Select(l => l.SourceChapterId)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            return sameLanguage.FirstOrDefault(c => !taken.Contains(c.SourceChapterId) && ChapterSyncService.ListedAs(link, c));
        }

        var listing = await ListingAsync(db, source, mapping, chapter.SeriesId, chapter.Id, ct);
        return Match(listing, chapter, requireExactMatch) ?? await FoldedAsync(db, listing, mapping, chapter, ct);
    }

    private static async Task<SourceChapter?> FoldedAsync(
        MakiDbContext db, IReadOnlyList<SourceChapter> listing, SourceMapping mapping, Chapter chapter, CancellationToken ct)
    {
        var stored = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.SourceMappingId == mapping.Id && l.ChapterId == chapter.Id && l.Parts != null)
            .Select(l => l.Parts).FirstOrDefaultAsync(ct);
        var parts = ChapterFoldPart.Parse(stored);
        if (parts.Count == 0) return null;

        var listed = parts.Select(p => listing.FirstOrDefault(c => c.SourceChapterId == p.SourceChapterId)).ToList();
        if (listed.Any(l => l is null)) return null;

        return listed[0]! with
        {
            Number = chapter.Number,
            NumberRaw = chapter.NumberRaw,
            Locked = listed.Any(l => l!.Locked),
        };
    }

    private async Task<IReadOnlyList<SourceChapter>> ListingAsync(
        MakiDbContext db, ISource source, SourceMapping mapping, int seriesId, int? chapterId, CancellationToken ct)
    {
        var groups = appSettings is null
            ? null
            : await ScanlationGroupSettings.ForSeriesAsync(appSettings, db, source, seriesId, ct);
        var kept = source is IScanlationGroupSource && chapterId is { } id
            ? (await ScanlationGroupSettings.KeptAsync(db, mapping, id, ct)).Ids
            : null;
        return await chapterLists.GetAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, groups, kept, ct);
    }

    public async Task<SourceChapter?> ListedUploadAsync(
        ISource source, SourceMapping mapping, string sourceChapterId, CancellationToken ct)
    {
        if (source is not IScanlationGroupSource) return null;

        try
        {
            var uploads = await chapterLists.GetUploadsAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct);
            return uploads.FirstOrDefault(u => u.SourceChapterId == sourceChapterId);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<SourceChapter?> ListedAsLockedAsync(
        MakiDbContext db, ISource source, SourceMapping mapping, string sourceChapterId, CancellationToken ct)
    {
        if (!source.Capabilities.HasFlag(SourceCapabilities.ListsLockedChapters)) return null;

        var listing = await ListingAsync(db, source, mapping, mapping.SeriesId, null, ct);
        return listing.FirstOrDefault(c => c.Locked && c.SourceChapterId == sourceChapterId);
    }

    private static SourceChapter? Match(IReadOnlyList<SourceChapter> chapters, Chapter chapter, bool requireExactMatch)
    {
        if (requireExactMatch)
        {
            var exact = chapters.Where(c => SourceLanguages.Same(c.Language, chapter.Language) &&
                (chapter.Number != null ? c.Number == chapter.Number && (chapter.Volume == null || c.Volume == chapter.Volume) : c.Number == null && c.Title == chapter.Title)).ToList();
            return exact.Count == 1 ? exact[0] : null;
        }

        // A mapping listing two languages carries both under one number, so language is part of every
        // match; a same-number hit in another language is "not listed", never a stand-in.
        var sameLanguage = chapters.Where(c => SourceLanguages.Same(c.Language, chapter.Language)).ToList();
        var match = chapter.Number is not null
            ? sameLanguage.FirstOrDefault(c => c.Number == chapter.Number && c.Volume == chapter.Volume)
              ?? sameLanguage.FirstOrDefault(c => c.Number == chapter.Number)
            : sameLanguage.FirstOrDefault(c => c.Number is null &&
                string.Equals(c.Title, chapter.Title, StringComparison.OrdinalIgnoreCase));

        return match;
    }
}

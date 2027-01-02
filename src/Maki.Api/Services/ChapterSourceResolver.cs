using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <param name="Locked">The source lists the chapter as still behind early access or a paywall.</param>
public record ResolvedChapterSource(SourceMapping Mapping, ISource Source, string SourceChapterId, bool Locked = false);

/// <summary>No enabled mapping could hand over this chapter. The message lists what each source said.</summary>
public sealed class ChapterUnavailableException(string key, string message) : InvalidOperationException(message)
{
    public const string NotListed = "error.download.notListed";

    public string Key { get; } = key;
}

/// <summary>No mapping resolved and at least one was skipped because its source rate-limited the listing.</summary>
public sealed class SourceRateLimitedException(string sourceName, TimeSpan? retryAfter)
    : RateLimitException($"Rate limited by {sourceName} while finding the chapter", retryAfter)
{
    public string SourceName { get; } = sourceName;
}

/// <summary>
/// Finds which of a chapter's enabled source mappings actually has it, by listing each source's
/// current chapters until one matches. Shared by <see cref="DownloadQueueService"/> (resolves once at
/// enqueue time, so the queue's Source column is right immediately and dispatch never has to guess)
/// and <see cref="ChapterDownloadProcessor"/> (re-resolves only if the persisted id 404s by the time
/// the item is actually downloaded — a source can re-upload a chapter under a new id in the meantime).
/// </summary>
public class ChapterSourceResolver(
    SourceRegistry sourceRegistry,
    SourceAvailability sourceAvailability,
    SourceChapterListCache chapterLists,
    SourceOrderService sourceOrder,
    ChapterListingSchedule? listingSchedule = null,
    IAppSettings? appSettings = null)
{
    /// <summary>Best first for one chapter, <paramref name="held"/> sources last. See <see cref="SourceOrderService"/>.</summary>
    public async Task<IReadOnlyList<SourceMapping>> OrderAsync(
        MakiDbContext db, Chapter chapter, IReadOnlyCollection<SourceMapping> mappings, IReadOnlySet<string>? held,
        CancellationToken ct) =>
        (await sourceOrder.OrderForChaptersAsync(db, chapter.SeriesId, mappings, [chapter.Id], held, ct)).For(chapter.Id);

    /// <summary>
    /// Cheap, DB-only precheck: does this series have any enabled mapping at all? Lets a caller reject
    /// the obviously-hopeless case synchronously, before <see cref="ResolveAsync"/>'s per-chapter,
    /// per-mapping network lookups.
    /// </summary>
    public async Task<bool> HasEnabledMappingAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        return await db.SourceMappings
            .AnyAsync(m => m.SeriesId == seriesId && m.Enabled && !disabledSources.Contains(m.SourceName), ct);
    }

    /// <summary>Set form of <see cref="HasEnabledMappingAsync"/>: which of these series have an enabled mapping.</summary>
    public async Task<HashSet<int>> SeriesWithEnabledMappingAsync(
        MakiDbContext db, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var mapped = await db.SourceMappings
            .Where(m => seriesIds.Contains(m.SeriesId) && m.Enabled && !disabledSources.Contains(m.SourceName))
            .Select(m => m.SeriesId)
            .Distinct()
            .ToListAsync(ct);
        return [.. mapped];
    }

    /// <summary>
    /// Resolves the best available mapping for <paramref name="chapter"/>. <paramref name="preferMappingId"/>,
    /// when given, is tried first regardless of priority — used when re-confirming a mapping the item
    /// was already assigned rather than starting the search over from scratch.
    /// <paramref name="excludeMappingIds"/> drops candidates the caller has already ruled out; without it
    /// a caller's own narrowing means nothing, since a preferred mapping that doesn't list the chapter
    /// falls through to the priority order and can land straight back on a mapping that just failed.
    /// <paramref name="onlyPreferred"/> turns that fallthrough off: the user picked this source's copy,
    /// and landing on another source would hand them a file they never chose.
    /// <paramref name="lastResortSources"/> (paused or cooling down) are tried only after every other one.
    /// </summary>
    public async Task<ResolvedChapterSource> ResolveAsync(
        MakiDbContext db, Chapter chapter, int? preferMappingId, CancellationToken ct,
        IReadOnlyCollection<int>? excludeMappingIds = null, bool requireExactMatch = false,
        bool onlyPreferred = false, IReadOnlySet<string>? lastResortSources = null)
    {
        var mappings = await CandidatesAsync(
            db, chapter, preferMappingId, excludeMappingIds, onlyPreferred, lastResortSources, ct);

        if (mappings.Count == 0)
        {
            throw new ChapterUnavailableException(EnqueueRefusedException.NoMapping, "Series has no enabled source mappings");
        }

        var errors = new List<string>();
        SourceRateLimitedException? rateLimited = null;
        ResolvedChapterSource? locked = null;
        foreach (var mapping in mappings)
        {
            var source = sourceRegistry.Find(mapping.SourceName);
            if (source is null)
            {
                continue;
            }

            try
            {
                var listed = await ResolveSourceChapterAsync(db, source, mapping, chapter, ct, requireExactMatch);
                if (listed is { Locked: true })
                {
                    // Another source may have it free now; a locked copy is only the answer when none does.
                    locked ??= new ResolvedChapterSource(mapping, source, listed.SourceChapterId, Locked: true);
                    continue;
                }

                if (listed != null)
                {
                    return new ResolvedChapterSource(mapping, source, listed.SourceChapterId);
                }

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

        if (locked is not null)
        {
            return locked;
        }

        if (rateLimited is not null)
        {
            throw rateLimited;
        }

        throw new ChapterUnavailableException(ChapterUnavailableException.NotListed,
            $"Chapter {chapter.Number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} unavailable on all sources ({string.Join("; ", errors)})");
    }

    /// <summary>
    /// The mappings a fresh <see cref="ResolveAsync"/> of each of these chapters of one series would try, in
    /// order, without asking any source.
    /// </summary>
    public async Task<ChapterSourceOrder> CandidateOrderAsync(
        MakiDbContext db, int seriesId, IReadOnlyCollection<int> chapterIds, IReadOnlySet<string>? lastResortSources,
        CancellationToken ct)
    {
        var mappings = (await EnabledAsync(db, seriesId, null, ct)).Where(m => sourceRegistry.Find(m.SourceName) is not null);
        return await sourceOrder.OrderForChaptersAsync(db, seriesId, [.. mappings], chapterIds, lastResortSources, ct);
    }

    private async Task<List<SourceMapping>> CandidatesAsync(
        MakiDbContext db, Chapter chapter, int? preferMappingId, IReadOnlyCollection<int>? excludeMappingIds,
        bool onlyPreferred, IReadOnlySet<string>? lastResortSources, CancellationToken ct)
    {
        var mappings = await EnabledAsync(db, chapter.SeriesId, onlyPreferred ? preferMappingId : null, ct);
        if (excludeMappingIds is { Count: > 0 })
        {
            mappings.RemoveAll(m => excludeMappingIds.Contains(m.Id));
        }

        return [.. (await OrderAsync(db, chapter, mappings, lastResortSources, ct)).OrderBy(m => m.Id == preferMappingId ? 0 : 1)];
    }

    private async Task<List<SourceMapping>> EnabledAsync(MakiDbContext db, int seriesId, int? onlyMappingId, CancellationToken ct)
    {
        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        return await db.SourceMappings
            .Where(m => m.SeriesId == seriesId && m.Enabled && !disabledSources.Contains(m.SourceName) &&
                        (onlyMappingId == null || m.Id == onlyMappingId))
            .ToListAsync(ct);
    }

    /// <summary>
    /// The queue stores our Chapter, not the source's chapter id, so look it up in the source's
    /// current chapter list. Keeps the queue robust when a source re-uploads chapters under new ids.
    /// <para>
    /// Goes through <see cref="SourceChapterListCache"/> rather than calling the source directly:
    /// resolution is per chapter but the listing is per series, so a bulk enqueue would otherwise
    /// issue one full catalog listing per queued chapter against the same rate-limited source.
    /// </para>
    /// <para>
    /// A newest-first source's monitored sync lists only its newest pages and caches nothing, so with
    /// no fresh whole listing cached the stored link is used before walking the whole list, but only
    /// while the mapping had a whole walk within <see cref="ChapterListingSchedule.FullEvery"/>. An
    /// older link may name a re-uploaded id, and the processor's 404 path never lists again.
    /// </para>
    /// </summary>
    private async Task<SourceChapter?> ResolveSourceChapterAsync(
        MakiDbContext db, ISource source, SourceMapping mapping, Chapter chapter, CancellationToken ct,
        bool requireExactMatch = false)
    {
        if (source is INewestFirstChapterSource && listingSchedule is not null && !listingSchedule.FullDue(mapping.Id))
        {
            if (chapter.EditedAt is null &&
                chapterLists.TryGetFresh(source, mapping.SourceSeriesId, mapping.LanguageFilter) is { } fresh &&
                await MatchAsync(db, fresh, mapping, chapter, requireExactMatch, ct) is { } listed)
            {
                return listed;
            }

            var stored = await db.ChapterSourceLinks.AsNoTracking()
                .Where(l => l.SourceMappingId == mapping.Id && l.ChapterId == chapter.Id)
                .Select(l => l.SourceChapterId)
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrEmpty(stored))
            {
                return new SourceChapter(source.Name, mapping.SourceSeriesId, stored, chapter.NumberRaw,
                    chapter.Number, chapter.Volume, chapter.Title, chapter.Language, chapter.ReleaseDate);
            }
        }

        // A renumbered chapter is listed under the source's own number, so its link says which entry it is.
        if (chapter.EditedAt is not null &&
            await db.ChapterSourceLinks.AsNoTracking()
                .FirstOrDefaultAsync(l => l.SourceMappingId == mapping.Id && l.ChapterId == chapter.Id, ct) is { } link)
        {
            var linked = await ListingAsync(db, source, mapping, chapter.SeriesId, chapter.Id, ct);
            if (link.Parts is not null)
            {
                return await FoldedAsync(db, linked, mapping, chapter, ct);
            }

            var sameLanguage = linked.Where(c => SourceLanguages.Same(c.Language, chapter.Language)).ToList();
            if (link.SourceChapterId.Length > 0 &&
                sameLanguage.FirstOrDefault(c => c.SourceChapterId == link.SourceChapterId) is { } byId)
            {
                return byId;
            }

            // An upload another chapter's link names is that chapter's, whatever number it is listed under now.
            var taken = (await db.ChapterSourceLinks.AsNoTracking()
                    .Where(l => l.SourceMappingId == mapping.Id && l.ChapterId != chapter.Id)
                    .Select(l => l.SourceChapterId)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            return sameLanguage.FirstOrDefault(c => !taken.Contains(c.SourceChapterId) && ChapterSyncService.ListedAs(link, c));
        }

        var listing = await ListingAsync(db, source, mapping, chapter.SeriesId, chapter.Id, ct);
        return await MatchAsync(db, listing, mapping, chapter, requireExactMatch, ct)
               ?? await FoldedAsync(db, listing, mapping, chapter, ct);
    }

    /// <summary>
    /// <see cref="Match"/>, which takes the number alone when no entry has the volume, since sources disagree on
    /// volumes. Where the numbers start over, or the series has this number in several volumes, that is another
    /// chapter: there only the entry this chapter is linked to will do, and the next source is asked otherwise. An
    /// entry another chapter is linked to is never this one.
    /// </summary>
    private static async Task<SourceChapter?> MatchAsync(
        MakiDbContext db, IReadOnlyList<SourceChapter> listing, SourceMapping mapping, Chapter chapter,
        bool requireExactMatch, CancellationToken ct)
    {
        var match = Match(listing, chapter, requireExactMatch);
        if (match is null || requireExactMatch || match.Number is null || match.Volume == chapter.Volume)
        {
            return match;
        }

        var links = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.SourceMappingId == mapping.Id &&
                        (l.ChapterId == chapter.Id || l.SourceChapterId == match.SourceChapterId))
            .Select(l => new { l.ChapterId, l.SourceChapterId })
            .ToListAsync(ct);
        var linked = links.FirstOrDefault(l => l.ChapterId == chapter.Id)?.SourceChapterId;
        if (linked == match.SourceChapterId)
        {
            return match;
        }

        if (!links.Any(l => l.ChapterId != chapter.Id) && !await NumberIsInSeveralVolumesAsync(db, chapter, ct))
        {
            return match;
        }

        return string.IsNullOrEmpty(linked)
            ? null
            : listing.FirstOrDefault(c => c.SourceChapterId == linked && c.Number == chapter.Number &&
                                          SourceLanguages.Same(c.Language, chapter.Language));
    }

    /// <summary>
    /// Whether the number alone does not say which chapter this is, in its own language: another translation may
    /// start over where this one counts on.
    /// </summary>
    private static async Task<bool> NumberIsInSeveralVolumesAsync(MakiDbContext db, Chapter chapter, CancellationToken ct)
    {
        var rows = (await db.Chapters.IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.SeriesId == chapter.SeriesId && c.Volume != null && (c.Number == 1 || c.Number == chapter.Number))
                .Select(c => new { c.Number, c.Volume, c.Language })
                .ToListAsync(ct))
            .Where(c => SourceLanguages.Same(c.Language, chapter.Language))
            .ToList();
        return VolumeNumbering.Restarts(rows.Select(c => (c.Number, c.Volume))) ||
               rows.Where(c => c.Number == chapter.Number).Select(c => c.Volume).Distinct().Count() > 1;
    }

    /// <summary>
    /// A folded chapter (<see cref="ChapterFold"/>): the source lists it only as its parts, so it is
    /// found through its link, and only while every part is still listed. The first part's id stands
    /// for it; the download reads the rest from the link.
    /// </summary>
    private static async Task<SourceChapter?> FoldedAsync(
        MakiDbContext db, IReadOnlyList<SourceChapter> listing, SourceMapping mapping, Chapter chapter, CancellationToken ct)
    {
        var stored = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.SourceMappingId == mapping.Id && l.ChapterId == chapter.Id && l.Parts != null)
            .Select(l => l.Parts)
            .FirstOrDefaultAsync(ct);
        var parts = ChapterFoldPart.Parse(stored);
        if (parts.Count == 0)
        {
            return null;
        }

        var listed = parts.Select(p => listing.FirstOrDefault(c => c.SourceChapterId == p.SourceChapterId)).ToList();
        if (listed.Any(l => l is null))
        {
            return null;
        }

        return listed[0]! with
        {
            Number = chapter.Number,
            NumberRaw = chapter.NumberRaw,
            Locked = listed.Any(l => l!.Locked),
        };
    }

    /// <summary>
    /// The mapping's listing through the cache, under the series' scanlation group preference and, for
    /// <paramref name="chapterId"/>, the upload the sync keeps for it (<see cref="ScanlationGroupChoice.Kept"/>).
    /// Kept uploads only decide their own chapter, so this chapter's are all the pick needs.
    /// </summary>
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

    /// <summary>
    /// The upload <paramref name="sourceChapterId"/> as the mapping lists it now, among every upload of a
    /// source listing several per chapter (<see cref="IScanlationGroupSource"/>), not only the pick.
    /// Null for another source, an upload no longer listed, or a listing that fails: it only names a
    /// downloaded file's group, which falls back to the site's.
    /// </summary>
    public async Task<SourceChapter?> ListedUploadAsync(
        ISource source, SourceMapping mapping, string sourceChapterId, CancellationToken ct)
    {
        if (source is not IScanlationGroupSource)
        {
            return null;
        }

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

    /// <summary>
    /// Whether the source's current listing marks this chapter as still behind early access, for a
    /// source declaring <see cref="SourceCapabilities.ListsLockedChapters"/>. The download asks before
    /// fetching pages, since such a site serves a locked chapter's page without its images. Returns the
    /// locked listing entry, whose <see cref="SourceChapter.UnlockAt"/> says when it opens, or null.
    /// </summary>
    public async Task<SourceChapter?> ListedAsLockedAsync(
        MakiDbContext db, ISource source, SourceMapping mapping, string sourceChapterId, CancellationToken ct)
    {
        if (!source.Capabilities.HasFlag(SourceCapabilities.ListsLockedChapters))
        {
            return null;
        }

        var listing = await ListingAsync(db, source, mapping, mapping.SeriesId, null, ct);
        return listing.FirstOrDefault(c => c.Locked && c.SourceChapterId == sourceChapterId);
    }

    internal static SourceChapter? Match(IReadOnlyList<SourceChapter> chapters, Chapter chapter, bool requireExactMatch)
    {
        // A volume entry stands for a whole volume, which no source lists as a chapter.
        if (Chapter.IsVolumeEntry(chapter))
        {
            return null;
        }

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

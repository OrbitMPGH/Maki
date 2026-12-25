using System.Globalization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum MangaListSyncOutcome
{
    Synced,

    /// <summary>
    /// The reader has not let this list steer recommendations, or stopped or changed account while it was being read.
    /// </summary>
    Off,

    /// <summary>Not signed in, or the tracker is not answering for this account right now. Says nothing about the list.</summary>
    NotConnected,

    /// <summary>No local MangaBaka database, so no title could be matched.</summary>
    NoCatalogue,
    Failed,
}

/// <summary>
/// Reads the manga lists readers opted in, matches the titles to the catalogue and stores them for
/// <see cref="SeedWeightService"/>. Adds nothing to the library.
/// <para>
/// Each list has its own daily clock, so one tracker being down does not hold back the others and is
/// tried again on the next hourly tick. A list that could not be read keeps the rows it had. Titles are
/// never logged, only counts.
/// </para>
/// </summary>
public class MangaListSignalService(
    IServiceScopeFactory scopeFactory,
    IEnumerable<IScrobbleTracker> trackers,
    MangaBakaLocalStore store,
    ILogger<MangaListSignalService> logger)
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Reads every opted-in list that was not read in the last day.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        // Waits instead of skipping: a switch turned on during a pass must not sit until the next hour.
        await _lock.WaitAsync(ct);
        try
        {
            foreach (var (userId, service) in await DueAsync(ct))
            {
                try
                {
                    await SyncAsync(userId, service, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Manga list sync from {Service} failed for user {UserId}", service, userId);
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<List<(int UserId, string Service)>> DueAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var names = trackers.Select(t => t.Name).ToList();
        var keys = names.SelectMany(n => new[]
        {
            SettingKeys.RecommendationsMangaListsSourceKey(n), SettingKeys.RecommendationsMangaListsLastSyncKey(n),
        }).ToList();
        var allowed = (await db.Users.AsNoTracking().Where(u => !u.Disabled)
                .Select(u => new { u.Id, u.Permissions }).ToListAsync(ct))
            .Where(u => u.Permissions.Grants(MakiPermission.UseTrackers)).Select(u => u.Id).ToHashSet();
        var stored = (await db.UserSettings.AsNoTracking().Where(x => keys.Contains(x.Key)).ToListAsync(ct))
            .Where(x => allowed.Contains(x.UserId))
            .ToDictionary(x => (x.UserId, x.Key), x => x.Value);
        var now = DateTime.UtcNow;
        return stored.Keys.Select(k => k.UserId).Distinct().Order()
            .SelectMany(user => names.Select(name => (user, name)))
            .Where(x => stored.GetValueOrDefault((x.user, SettingKeys.RecommendationsMangaListsSourceKey(x.name))) == "true" &&
                        !(DateTime.TryParse(
                              stored.GetValueOrDefault((x.user, SettingKeys.RecommendationsMangaListsLastSyncKey(x.name))),
                              CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last) &&
                          now - last < Interval))
            .ToList();
    }

    public async Task<MangaListSyncOutcome> SyncAsync(int userId, string service, CancellationToken ct = default)
    {
        var tracker = trackers.First(t => t.Name == service);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, true);

        var stamp = await UserSettingsStore.GetAsync(db, userId, SettingKeys.RecommendationsMangaListsLastSyncKey(service), ct);
        if (!await EnabledAsync(db, userId, service, ct))
        {
            return MangaListSyncOutcome.Off;
        }

        if (!await store.IsAvailableAsync(ct))
        {
            return MangaListSyncOutcome.NoCatalogue;
        }

        RemoteList list;
        try
        {
            if (!await tracker.ConfiguredAsync(ct) || !await tracker.AuthenticatedAsync(userId, ct))
            {
                return MangaListSyncOutcome.NotConnected;
            }

            list = await tracker.ReadListAsync(userId, TrackerListPolicy.Statuses, ct);
        }
        catch (Exception ex) when (ex is TrackerException or HttpRequestException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Not the message: a tracker's error can quote the answer, and that holds titles and notes.
            logger.LogWarning("Could not read the {Service} manga list for user {UserId}: {Error}",
                service, userId, ex.GetType().Name);
            return MangaListSyncOutcome.Failed;
        }

        var entries = list.Entries
            .Where(e => !string.IsNullOrWhiteSpace(e.RemoteId) && TrackerListPolicy.StatusOf(e.Status) is not null)
            .DistinctBy(e => e.RemoteId)
            .ToList();
        var ids = await ResolveAsync(entries, ct);
        var days = TrackerListPolicy.LastReadDays(entries, DateOnly.FromDateTime(DateTime.UtcNow));

        // Reading a long list takes a while. One switched off, unlinked or moved to another account meanwhile
        // had its rows deleted, and must not get them back. The transaction holds that answer until the rows
        // are in.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if (!await EnabledAsync(db, userId, service, ct) ||
            await UserSettingsStore.GetAsync(db, userId, SettingKeys.RecommendationsMangaListsLastSyncKey(service), ct) != stamp)
        {
            return MangaListSyncOutcome.Off;
        }

        var now = DateTime.UtcNow;
        var existing = await db.MangaListSignals
            .Where(x => x.UserId == userId && x.Service == service)
            .ToDictionaryAsync(x => x.RemoteId, StringComparer.Ordinal, ct);
        var changed = false;
        foreach (var entry in entries)
        {
            if (!existing.Remove(entry.RemoteId, out var row))
            {
                row = new MangaListSignal { UserId = userId, Service = service, RemoteId = entry.RemoteId };
                db.MangaListSignals.Add(row);
            }

            row.MangaBakaId = ids.TryGetValue(entry.RemoteId, out var id) ? id : null;
            row.Status = TrackerListPolicy.StatusOf(entry.Status)!.Value;
            row.Score = entry.Score is >= 1 and <= 10 ? entry.Score : null;
            row.ChaptersRead = entry.Chapters;
            row.TotalChapters = entry.TotalChapters;
            row.LastReadOn = days.TryGetValue(entry.RemoteId, out var day) ? day : null;
            if (db.Entry(row).State != EntityState.Unchanged)
            {
                row.UpdatedAtUtc = now;
                changed = true;
            }
        }

        // What is left was not in the answer. A read that stopped early says nothing about those.
        var removed = list.Truncated ? 0 : existing.Count;
        if (!list.Truncated)
        {
            db.MangaListSignals.RemoveRange(existing.Values);
        }

        await db.SaveChangesAsync(ct);
        await UserSettingsStore.SetAsync(db, userId, SettingKeys.RecommendationsMangaListsLastSyncKey(service),
            now.ToString("O", CultureInfo.InvariantCulture), ct);
        if (changed || removed > 0)
        {
            await RecommendationFeedbackService.BumpAsync(db, userId, feedback: false, signal: true, ct);
        }

        await transaction.CommitAsync(ct);

        logger.LogInformation(
            "Read the {Service} manga list for user {UserId}: {Entries} titles, {Matched} matched, {Dated} dated, {Removed} removed{Cut}",
            service, userId, entries.Count, ids.Count, days.Count, removed, list.Truncated ? ", list cut short" : "");
        return MangaListSyncOutcome.Synced;
    }

    /// <summary>
    /// Deletes what is stored of one tracker's list, at once and not on the next sync, because the
    /// recommender reads the stored rows.
    /// </summary>
    /// <param name="optOut">Also switch the list off, so it is not read again.</param>
    public static async Task ForgetAsync(MakiDbContext db, int userId, string service, bool optOut, CancellationToken ct)
    {
        if (optOut)
        {
            await UserSettingsStore.SetAsync(db, userId, SettingKeys.RecommendationsMangaListsSourceKey(service), null, ct);
        }

        // Not a date, so the list is due, and never the same twice, so a read that is under way sees it.
        await UserSettingsStore.SetAsync(db, userId, SettingKeys.RecommendationsMangaListsLastSyncKey(service),
            $"reset:{Guid.NewGuid():N}", ct);
        var removed = await db.MangaListSignals.IgnoreQueryFilters()
            .Where(x => x.UserId == userId && x.Service == service).ExecuteDeleteAsync(ct);
        if (removed > 0)
        {
            await RecommendationFeedbackService.BumpAsync(db, userId, feedback: false, signal: true, ct);
        }
    }

    private static Task<bool> EnabledAsync(MakiDbContext db, int userId, string service, CancellationToken ct)
    {
        var key = SettingKeys.RecommendationsMangaListsSourceKey(service);
        return db.UserSettings.AsNoTracking().AnyAsync(x => x.UserId == userId && x.Key == key && x.Value == "true", ct);
    }

    /// <summary>Remote id to catalogue id, for the titles the catalogue knows. Novels stay unmatched.</summary>
    private async Task<Dictionary<string, long>> ResolveAsync(IReadOnlyList<RemoteListEntry> entries, CancellationToken ct)
    {
        var resolved = new Dictionary<string, long>(StringComparer.Ordinal);
        var own = entries.Where(e => e.MangaBakaId is > 0).ToList();
        foreach (var chunk in own.Chunk(1000))
        {
            var rows = await store.GetShortlistRowsAsync(chunk.Select(e => e.MangaBakaId!.Value).ToList(), null, ct);
            foreach (var entry in chunk)
            {
                if (rows.TryGetValue(entry.MangaBakaId!.Value, out var row) && row.Item is not null)
                {
                    resolved[entry.RemoteId] = row.CanonicalId;
                }
            }
        }

        await MatchAsync(MangaBakaLocalStore.ExternalSource.AniList, e => e.AniListId);
        await MatchAsync(MangaBakaLocalStore.ExternalSource.MyAnimeList, e => e.MalId);
        await MatchAsync(MangaBakaLocalStore.ExternalSource.Kitsu, e => e.KitsuId);

        var slugs = Open().Where(e => e.MangaUpdatesId is not null).ToList();
        var bySlug = await store.GetIdsByMangaUpdatesIdsAsync(slugs.Select(e => e.MangaUpdatesId!).ToList(), ct);
        foreach (var entry in slugs)
        {
            if (bySlug.TryGetValue(entry.MangaUpdatesId!.ToLowerInvariant(), out var id))
            {
                resolved[entry.RemoteId] = id;
            }
        }

        return resolved;

        IEnumerable<RemoteListEntry> Open() => entries.Where(e => !resolved.ContainsKey(e.RemoteId));

        async Task MatchAsync(MangaBakaLocalStore.ExternalSource source, Func<RemoteListEntry, long?> idOf)
        {
            var open = Open().Where(e => idOf(e) is > 0).ToList();
            var found = await store.GetIdsByExternalIdsAsync(source, open.Select(e => idOf(e)!.Value).ToList(), ct);
            foreach (var entry in open)
            {
                if (found.TryGetValue(idOf(entry)!.Value, out var id))
                {
                    resolved[entry.RemoteId] = id;
                }
            }
        }
    }
}

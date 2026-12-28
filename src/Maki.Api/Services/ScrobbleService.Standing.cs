using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <param name="Total">
/// Series that would be sent to this tracker: with progress there is something to say about, or on the plan to read
/// where that is switched on. Zero while reading sync is off for it.
/// </param>
/// <param name="InStep">Of those, the ones whose present progress it already accepted.</param>
/// <param name="ToSend">The ones the next sync has something new for.</param>
/// <param name="Failed">The ones it answered with an error the last time.</param>
/// <param name="NotFound">The ones without an entry there: waiting for a match, or the entry is gone.</param>
/// <param name="LastSentAt">When Maki last wrote something to it.</param>
public record TrackerStandingDto(
    string Service, int Total, int InStep, int ToSend, int Failed, int NotFound, DateTime? LastSentAt);

/// <param name="Series">How many series it sent something for, over every tracker.</param>
public record ScrobbleSyncDto(DateTime At, int Series);

/// <param name="KavitaSeries">Series read in Kavita that count as the caller's. Null when Kavita's reading isn't theirs.</param>
/// <param name="Syncs">The last syncs, oldest first, as far back as the log goes.</param>
public record ScrobbleStandingDto(
    IReadOnlyList<TrackerStandingDto> Trackers, IReadOnlyList<ScrobbleSyncDto> Syncs, int? KavitaSeries);

public partial class ScrobbleService
{
    internal const int SyncsShown = 24;

    /// <summary>The most log rows a user keeps; <c>WriteLogAsync</c> deletes the ones before.</summary>
    private const int LogRowsKept = 500;

    private static readonly HashSet<string> SentKeys = new(StringComparer.Ordinal)
    {
        "scrobble.log.pushed", "scrobble.log.pushedWithVolume", "scrobble.log.addedToList",
        "scrobble.log.rated", "scrobble.log.statusPushed",
    };

    private static readonly HashSet<string> SentInSyncKeys = new(StringComparer.Ordinal)
    {
        "scrobble.log.pushed", "scrobble.log.pushedWithVolume", "scrobble.log.addedToList",
    };

    private enum Standing
    {
        InStep,
        ToSend,
        Failed,
        NotFound,
    }

    /// <summary>Whether what Kavita reports is this user's reading, and so theirs to send on.</summary>
    public async Task<bool> OwnsKavitaAsync(int userId, CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
        !string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.KavitaApiKey, ct)) &&
        await kavitaUser.ResolveAsync(ct) == userId;

    /// <summary>
    /// How far each tracker has what the next sync would send it. Counted from what Maki sent and got accepted;
    /// no tracker is asked.
    /// </summary>
    internal async Task<ScrobbleStandingDto> StandingAsync(int userId, bool ownsKavita, CancellationToken ct = default)
    {
        var oneShots = await FinishedOneShotsAsync(userId, await AllRootFoldersAsync(userId, ct), ct);
        var native = await NativeWorkAsync(userId, ownsKavita, oneShots, ct);
        var nativeStates = await LoadStatesAsync(userId, kavita: false, ct);
        var kavitaWork = ownsKavita ? await KavitaWorkAsync(userId, oneShots, ct) : null;

        var log = await ReadLogAsync(userId, ct);
        var lastSent = await LastSentAsync(userId, log, ct);

        var standings = new List<TrackerStandingDto>();
        foreach (var tracker in _trackers)
        {
            var counts = new int[Enum.GetValues<Standing>().Length];
            if (await SyncReadingEnabledAsync(userId, tracker.Name, ct))
            {
                foreach (var work in native)
                {
                    if (NativeStanding(work, tracker.Name, nativeStates) is { } standing)
                    {
                        counts[(int)standing]++;
                    }
                }

                foreach (var work in kavitaWork?.Work ?? [])
                {
                    if (kavitaWork!.StandingOf(work, tracker.Name) is { } standing)
                    {
                        counts[(int)standing]++;
                    }
                }
            }

            standings.Add(new TrackerStandingDto(
                tracker.Name, counts.Sum(), counts[(int)Standing.InStep], counts[(int)Standing.ToSend],
                counts[(int)Standing.Failed], counts[(int)Standing.NotFound],
                lastSent.TryGetValue(tracker.Name, out var at) ? at : null));
        }

        return new ScrobbleStandingDto(standings, SyncsIn(log), kavitaWork?.Series);
    }

    /// <summary>Null when the sync has nothing to do with the pair: the series has no id for that tracker.</summary>
    private static Standing? NativeStanding(NativeWork work, string service, PassStates states)
    {
        var remoteId = work.Row.RemoteId(service);
        if (string.IsNullOrEmpty(remoteId))
        {
            return null;
        }

        var state = NativeStateFor(states, work.Row.SeriesId, service, remoteId);
        return state?.Error == RemoteGonePrefix + remoteId
            ? Standing.NotFound
            : StandingOf(state is null ? null : (state.Chapter, state.Volume, state.Status, state.Error),
                work.Chapter, work.Volume, work.Finished, work.Held);
    }

    private static Standing StandingOf(
        (int Chapter, int Volume, string? Status, string? Error)? sent,
        int chapter, int volume, bool finished, ScrobbleStatus? held) =>
        sent is not { } state ? Standing.ToSend
        // An older version kept the back-off on the series. It says nothing about the series itself.
        : !string.IsNullOrEmpty(state.Error) && state.Error != BackedOffErrorKey ? Standing.Failed
        : Settled(state.Chapter, state.Volume, state.Status, state.Error, chapter, volume, finished, held)
            ? Standing.InStep
            : Standing.ToSend;

    private sealed record KavitaWork(
        int KavitaSeriesId, int Chapter, int Volume, bool Finished, ScrobbleStatus? Held);

    /// <param name="Series">Series Kavita has reported with something read.</param>
    private sealed record KavitaPlan(
        List<KavitaWork> Work, int Series, PassStates States,
        HashSet<(int KavitaSeriesId, string Service)> Ignored,
        HashSet<(int KavitaSeriesId, string Service)> Unmatched)
    {
        public Standing? StandingOf(KavitaWork work, string service)
        {
            var key = (work.KavitaSeriesId, service);
            if (Ignored.Contains(key))
            {
                return null;
            }

            var state = States.Kavita.GetValueOrDefault(key);
            return state is null && Unmatched.Contains(key)
                ? Standing.NotFound
                : ScrobbleService.StandingOf(
                    state is null ? null : (state.Chapter, state.Volume, state.Status, state.Error),
                    work.Chapter, work.Volume, work.Finished, work.Held);
        }
    }

    /// <summary>
    /// The Kavita pass's side, without asking Kavita: every series it reported left a reading state with the
    /// merged marks the pass sends.
    /// </summary>
    private async Task<KavitaPlan> KavitaWorkAsync(int userId, Dictionary<int, bool> oneShots, CancellationToken ct)
    {
        var allRootFolders = await AllRootFoldersAsync(userId, ct);
        var planToRead = await userSettings.GetAsync(userId, SettingKeys.ScrobblePlanToRead, ct) == "true";
        var held = await HeldStatusesAsync(userId, ct);
        var states = await LoadStatesAsync(userId, kavita: true, ct);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, allRootFolders);
        var rows = await db.ReadingStates
            .Where(r => r.UserId == userId && r.KavitaSeriesId != null)
            .Select(r => new
            {
                KavitaSeriesId = r.KavitaSeriesId!.Value, r.SeriesId, r.MaxChapter, r.MaxVolume,
                Incognito = db.Series.Any(s => s.Id == r.SeriesId && s.Incognito != IncognitoMode.Off),
            })
            .ToListAsync(ct);
        var ignored = await db.ScrobbleMappings
            .Where(m => m.UserId == userId && m.RemoteId == "")
            .Select(m => new { m.KavitaSeriesId, m.Service })
            .ToListAsync(ct);
        var unmatched = await db.ScrobbleUnmatched
            .Where(u => u.UserId == userId)
            .Select(u => new { u.KavitaSeriesId, u.Service })
            .ToListAsync(ct);

        var work = new List<KavitaWork>(rows.Count);
        foreach (var row in rows)
        {
            var chapter = (int)Math.Floor(row.MaxChapter);
            var volume = (int)Math.Floor(row.MaxVolume);
            var finished = row.SeriesId is { } id && oneShots.ContainsKey(id);
            if (SendsFromKavita(chapter, volume, finished, planToRead, row.Incognito))
            {
                work.Add(new KavitaWork(
                    row.KavitaSeriesId, chapter, volume, finished,
                    row.SeriesId is { } local ? held.GetValueOrDefault(local) : null));
            }
        }

        return new KavitaPlan(
            work, rows.Count(r => r.MaxChapter > 0 || r.MaxVolume > 0), states,
            ignored.Select(m => (m.KavitaSeriesId, m.Service)).ToHashSet(),
            unmatched.Select(u => (u.KavitaSeriesId, u.Service)).ToHashSet());
    }

    private sealed record LogMark(DateTime Timestamp, string Service, string Title, string? MessageKey);

    /// <summary>Oldest first.</summary>
    private async Task<List<LogMark>> ReadLogAsync(int userId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.ScrobbleLog.AsNoTracking()
            .Where(l => l.UserId == userId)
            .OrderBy(l => l.Id)
            .Select(l => new LogMark(l.Timestamp, l.Service, l.Title, l.MessageKey))
            .ToListAsync(ct);
    }

    /// <summary>
    /// The log names every write. A tracker with none in it any more was last written to before the log
    /// begins, which the sync states still know unless they were touched since.
    /// </summary>
    private async Task<Dictionary<string, DateTime>> LastSentAsync(int userId, List<LogMark> log, CancellationToken ct)
    {
        var sent = log
            .Where(l => l.MessageKey is { } key && SentKeys.Contains(key))
            .GroupBy(l => l.Service)
            .ToDictionary(g => g.Key, g => g.Max(l => l.Timestamp));
        if (_trackers.All(t => sent.ContainsKey(t.Name)))
        {
            return sent;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var before = log.Count > 0 ? log[0].Timestamp : DateTime.MaxValue;
        var older = await db.ScrobbleSyncStates
            .Where(s => s.UserId == userId && s.Pushed && s.SyncedAt < before && (s.Error == null || s.Error == ""))
            .Select(s => new { s.Service, s.SyncedAt })
            .Concat(db.SeriesScrobbleStates
                .Where(s => s.UserId == userId && s.Pushed && s.SyncedAt < before && (s.Error == null || s.Error == ""))
                .Select(s => new { s.Service, s.SyncedAt }))
            .GroupBy(s => s.Service)
            .Select(g => new { Service = g.Key, At = g.Max(s => s.SyncedAt) })
            .ToListAsync(ct);
        foreach (var row in older)
        {
            sent.TryAdd(row.Service, row.At);
        }

        return sent;
    }

    /// <summary>
    /// The syncs the log still holds. Each one ends with a line that counts it, the reader's and then Kavita's
    /// where both ran, so the lines between two of those are what it sent.
    /// </summary>
    private static List<ScrobbleSyncDto> SyncsIn(List<LogMark> log)
    {
        var syncs = new List<(DateTime At, HashSet<string> Sent, bool Reader)>();
        var sent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in log)
        {
            switch (line.MessageKey)
            {
                case { } key when SentInSyncKeys.Contains(key):
                    sent.Add(line.Title);
                    continue;
                case "scrobble.log.kavitaPass" or "scrobble.log.syncCrashed" when syncs is [.., { Reader: true } reader]:
                    // The same sync went on after the reader's line.
                    reader.Sent.UnionWith(sent);
                    syncs[^1] = (line.Timestamp, reader.Sent, false);
                    break;
                case "scrobble.log.readerPass" or "scrobble.log.kavitaPass" or "scrobble.log.syncCrashed":
                    syncs.Add((line.Timestamp, sent, line.MessageKey == "scrobble.log.readerPass"));
                    break;
                default:
                    continue;
            }

            sent = new HashSet<string>(StringComparer.Ordinal);
        }

        // The start of the oldest one may already be deleted.
        return syncs
            .Skip(log.Count >= LogRowsKept ? 1 : 0)
            .TakeLast(SyncsShown)
            .Select(s => new ScrobbleSyncDto(s.At, s.Sent.Count))
            .ToList();
    }
}

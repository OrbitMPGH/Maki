using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.NeedsYou;

// A tracker account is one person's. Each query names the caller besides the context's own filter, so an
// unrestricted context could not mix accounts either.

internal static class TrackerFacts
{
    /// <summary>The tracker's key and the name its site goes by.</summary>
    public static Dictionary<string, object?> For(IReadOnlyList<SyncedTracker> trackers, string service) => new()
    {
        ["tracker"] = service,
        ["name"] = trackers.FirstOrDefault(t => t.Tracker.Name == service)?.Tracker.Label ?? service,
    };
}

/// <summary>Trackers the caller has to sign in to again.</summary>
internal sealed class TrackerSignedOutCollector : INeedsYouCollector
{
    public string Kind => "tracker-signed-out";
    public string Area => NeedsYouArea.Scrobble;
    public MakiPermission Permission => MakiPermission.UseTrackers;

    /// <summary>Where each reader's own name and password for a tracker without a sign-in page are kept.</summary>
    private const string SignInSettings = "/settings?tab=integrations&s=scrobbling";

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var trackers = await context.TrackersAsync(ct);
        return trackers.Where(t => t.SignedOut)
            .Select(t => new NeedsYouFinding($"{Kind}:{t.Tracker.Name}", 1, t.Tracker.UsesOAuth
                ? new("tracker.connect", new() { ["service"] = t.Tracker.Name })
                : NeedsYouStep.Open(SignInSettings))
            {
                Severity = NeedsYouSeverity.Blocked,
                Facts = TrackerFacts.For(trackers, t.Tracker.Name),
            }).ToList();
    }
}

/// <summary>Progress a signed-in tracker turned down, one finding per tracker.</summary>
internal sealed class TrackerWritesFailingCollector : INeedsYouCollector
{
    public string Kind => "tracker-writes-failing";
    public string Area => NeedsYouArea.Scrobble;
    public MakiPermission Permission => MakiPermission.UseTrackers;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        // A signed out tracker has its own entry, and one that backs off starts again by itself.
        var trackers = await context.TrackersAsync(ct);
        var services = trackers
            .Where(t => !t.SignedOut && t.Tracker.BackOffUntil is null).Select(t => t.Tracker.Name).ToList();
        if (services.Count == 0)
        {
            return [];
        }

        var userId = context.User.UserId;
        var own = await context.Db.SeriesScrobbleStates.AsNoTracking()
            .Where(s => s.UserId == userId && s.Error != null && s.Error != ScrobbleService.BackedOffErrorKey &&
                        !s.Error.StartsWith(ScrobbleService.RemoteGonePrefix) && services.Contains(s.Service) &&
                        context.Series.Any(x => x.Id == s.SeriesId && x.Incognito == IncognitoMode.Off))
            .Select(s => new { s.Service, SeriesId = (int?)s.SeriesId, Title = "", s.Error, s.SyncedAt }).ToListAsync(ct);
        var kavita = await context.Db.ScrobbleSyncStates.AsNoTracking()
            .Where(s => s.UserId == userId && s.Error != null && s.Error != ScrobbleService.BackedOffErrorKey &&
                        services.Contains(s.Service) &&
                        !context.Db.ReadingStates.Any(r => r.UserId == userId && r.KavitaSeriesId == s.KavitaSeriesId &&
                            context.Series.Any(x => x.Id == r.SeriesId && x.Incognito != IncognitoMode.Off)))
            .Select(s => new { s.Service, SeriesId = (int?)null, s.Title, s.Error, s.SyncedAt }).ToListAsync(ct);
        return own.Concat(kavita).GroupBy(s => s.Service)
            .Select(g =>
            {
                var newest = g.OrderByDescending(s => s.SyncedAt).ToList();
                return new NeedsYouFinding($"{Kind}:{g.Key}", newest.Count, new NeedsYouStep("tracker.sync", []))
                {
                    Facts = TrackerFacts.For(trackers, g.Key),
                    Detail = newest[0].Error,
                    SeriesIds = newest.Select(s => s.SeriesId).OfType<int>().Take(NeedsYouService.MaxExamples).ToList(),
                    Examples = newest.Where(s => s.SeriesId is null).Take(NeedsYouService.MaxExamples)
                        .Select(s => new NeedsYouExample(null, s.Title, null)).ToList(),
                };
            })
            .ToList();
    }
}

/// <summary>Series matched to an entry the tracker no longer has, skipped until they are matched again.</summary>
internal sealed class TrackerEntryGoneCollector : INeedsYouCollector
{
    public string Kind => "tracker-entry-gone";
    public string Area => NeedsYouArea.Scrobble;
    public MakiPermission Permission => MakiPermission.UseTrackers;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var trackers = await context.TrackersAsync(ct);
        var services = trackers.Select(t => t.Tracker.Name).ToList();
        var userId = context.User.UserId;
        var rows = await context.Db.SeriesScrobbleStates.AsNoTracking()
            .Where(s => s.UserId == userId && s.Error != null && s.Error.StartsWith(ScrobbleService.RemoteGonePrefix) &&
                        services.Contains(s.Service) &&
                        context.Series.Any(x => x.Id == s.SeriesId && x.Incognito == IncognitoMode.Off))
            .OrderBy(s => s.SyncedAt)
            .Select(s => new { s.Service, s.SeriesId, s.SyncedAt }).ToListAsync(ct);
        return rows.GroupBy(r => r.Service)
            .Select(g => NeedsYouFinding.ToOpen(
                $"{Kind}:{g.Key}", g.Count(), g.Count() == 1 ? $"/series/{g.First().SeriesId}" : "/scrobble") with
            {
                Since = g.First().SyncedAt,
                Facts = TrackerFacts.For(trackers, g.Key),
                SeriesIds = g.Select(r => r.SeriesId).Take(NeedsYouService.MaxExamples).ToList(),
            })
            .ToList();
    }
}

/// <summary>Series read in Kavita that no tracker search could match, for the caller to match or ignore.</summary>
internal sealed class TrackerNoMatchCollector(IAppSettings settings) : INeedsYouCollector
{
    public string Kind => "tracker-no-match";
    public string Area => NeedsYouArea.Scrobble;
    public MakiPermission Permission => MakiPermission.UseTrackers;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var trackers = await context.TrackersAsync(ct);
        var services = trackers.Where(t => !t.SignedOut).Select(t => t.Tracker.Name).ToList();
        if (services.Count == 0 || string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.KavitaUrl, ct)))
        {
            return [];
        }

        // A search that failed is run again on the next sync.
        var userId = context.User.UserId;
        var rows = await context.Db.ScrobbleUnmatched.AsNoTracking()
            .Where(u => u.UserId == userId && services.Contains(u.Service) && !u.Reason.StartsWith(ScrobbleService.SearchFailedPrefix))
            .OrderBy(u => u.Title)
            .Select(u => new { u.Service, u.Title }).ToListAsync(ct);
        return rows.GroupBy(r => r.Service)
            .Select(g => NeedsYouFinding.ToOpen($"{Kind}:{g.Key}", g.Count(), "/scrobble") with
            {
                Facts = TrackerFacts.For(trackers, g.Key),
                Examples = g.Take(NeedsYouService.MaxExamples).Select(r => new NeedsYouExample(null, r.Title, null)).ToList(),
            })
            .ToList();
    }
}

/// <summary>Kavita unreachable or half set up, which stops the reading everyone's trackers get from it.</summary>
internal sealed class KavitaDownCollector : INeedsYouCollector
{
    public const string CheckId = "Kavita";

    public string Kind => "kavita-down";
    public string Area => NeedsYouArea.Scrobble;

    /// <summary>It is a health check too, and Health's badge counts it.</summary>
    public string? AlsoIn => NeedsYouArea.Health;

    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct) =>
        (await context.UnattendedAsync(ct))
        .Where(c => c.Id == CheckId && HealthTransitions.IsIssue(c.NotifiedStatus))
        .Select(c => HealthChecks.Finding(Kind, c) with { Id = Kind, Severity = NeedsYouSeverity.Blocked }).ToList();
}

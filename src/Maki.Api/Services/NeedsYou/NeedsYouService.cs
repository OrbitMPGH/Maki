using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.NeedsYou;

/// <summary>
/// Everything that stays stuck until a person acts and that this caller can do something about, one entry per
/// cause. Nothing is cached, so what someone just fixed is gone on the next call.
/// </summary>
public class NeedsYouService
{
    internal const int MaxExamples = 3;

    private readonly IReadOnlyList<INeedsYouCollector> _collectors;
    private readonly MakiDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IUserSettings _userSettings;
    private readonly IReadOnlyList<IScrobbleTracker> _trackers;
    private readonly TimeProvider _time;
    private readonly ILogger<NeedsYouService> _logger;

    internal NeedsYouService(
        IEnumerable<INeedsYouCollector> collectors, MakiDbContext db, ICurrentUser user, IUserSettings userSettings,
        IEnumerable<IScrobbleTracker> trackers, TimeProvider time, ILogger<NeedsYouService> logger)
    {
        _collectors = collectors.ToList();
        _db = db;
        _user = user;
        _userSettings = userSettings;
        _trackers = trackers.ToList();
        _time = time;
        _logger = logger;
    }

    internal IEnumerable<string> Kinds => _collectors.Select(c => c.Kind);

    /// <summary>How many entries there are, and the one to show first.</summary>
    public async Task<NeedsYouSummary> SummaryAsync(CancellationToken ct = default)
    {
        var context = NewContext();
        var found = await CollectAsync(context, null, ct);
        var health = found.Where(f => IsIn(f.Collector, NeedsYouArea.Health)).ToList();
        return new(
            found.Count, (await ResolveAsync(context, found.Take(1).ToList(), ct)).FirstOrDefault(),
            health.Count, health.Any(f => f.Finding.Severity == NeedsYouSeverity.Blocked));
    }

    /// <summary>Every entry, worst first and then oldest first, or only those of one <see cref="NeedsYouArea"/>.</summary>
    public async Task<IReadOnlyList<NeedsYouEntry>> ListAsync(string? area = null, CancellationToken ct = default)
    {
        var context = NewContext(area);
        return await ResolveAsync(context, await CollectAsync(context, area, ct), ct);
    }

    /// <param name="Actions">Those the caller may take, in the finding's order.</param>
    private sealed record Found(INeedsYouCollector Collector, NeedsYouFinding Finding, IReadOnlyList<NeedsYouAction> Actions)
    {
        /// <summary>The main action is not the caller's to take, so what it is about is not theirs to read.</summary>
        public bool Narrowed => Actions.Count > 0 && !ReferenceEquals(Actions[0].Args, Finding.Actions[0].Args);
    }

    private static bool IsIn(INeedsYouCollector collector, string area) => collector.Area == area || collector.AlsoIn == area;

    private NeedsYouContext NewContext(string? area = null) =>
        new(_db, _user, _userSettings, _trackers, _time.GetUtcNow().UtcDateTime) { WithWaiting = area == NeedsYouArea.Activity };

    private List<NeedsYouAction> Allowed(INeedsYouCollector collector, NeedsYouFinding finding) => finding.Actions
        .Select(a => (Step: a, Permission: a.Permission ?? collector.Permission))
        .Where(a => _user.Has(a.Permission))
        .Select(a => new NeedsYouAction(a.Step.Code, a.Step.Args, a.Permission.ToString()))
        .ToList();

    private async Task<List<Found>> CollectAsync(NeedsYouContext context, string? area, CancellationToken ct)
    {
        var found = new List<Found>();
        foreach (var collector in _collectors)
        {
            // Before it reads anything, so nothing about it can reach a caller who could not act on it.
            if ((area is not null && !IsIn(collector, area)) || !_user.Has(collector.Permission))
            {
                continue;
            }

            try
            {
                found.AddRange((await collector.CollectAsync(context, ct))
                    .Select(f => new Found(collector, f, Allowed(collector, f)))
                    .Where(f => f.Actions.Count > 0 || f.Finding.RetryAt is not null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not collect {Kind} for the needs-you list, left out", collector.Kind);
            }
        }

        return found
            .OrderBy(f => f.Finding.Severity switch
            {
                NeedsYouSeverity.Blocked => 0,
                NeedsYouSeverity.Waiting => 2,
                _ => 1,
            })
            .ThenBy(f => f.Finding.Since ?? DateTime.MaxValue)
            .ThenBy(f => f.Finding.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<List<NeedsYouEntry>> ResolveAsync(
        NeedsYouContext context, IReadOnlyList<Found> found, CancellationToken ct)
    {
        var named = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
        foreach (var finding in found.Select(f => f.Finding))
        {
            named[finding.Id] = finding.LoadSeriesIds is { } load
                ? await load(ct)
                : finding.SeriesIds.Take(MaxExamples).ToList();
        }

        var ids = named.Values.SelectMany(x => x).Distinct().ToList();
        var series = new Dictionary<int, NeedsYouExample>();
        if (ids.Count > 0)
        {
            var titleLanguage = await context.UserSettingAsync(SettingKeys.UiTitleLanguage, ct);
            var rows = await context.Series.Where(s => ids.Contains(s.Id))
                .Select(s => new { s.Id, s.Title, s.OriginalTitle, s.AltTitles, s.CoverPath, s.LastMetadataRefresh })
                .ToListAsync(ct);
            series = rows.ToDictionary(s => s.Id, s => new NeedsYouExample(
                s.Id,
                SeriesDto.DisplayTitleFor(s.Title, s.OriginalTitle, s.AltTitles, titleLanguage),
                SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh)));
        }

        return found.Select(f => new NeedsYouEntry(
            f.Finding.Id, f.Collector.Kind, f.Collector.Area, f.Finding.Severity, f.Finding.Count, f.Finding.Since,
            named[f.Finding.Id].Where(series.ContainsKey).Select(id => series[id])
                .Concat(f.Finding.Examples).Take(MaxExamples).ToList(),
            f.Finding.Facts, f.Narrowed ? null : f.Finding.Detail, f.Actions, f.Finding.RetryAt)).ToList();
    }
}

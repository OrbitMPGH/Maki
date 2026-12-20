namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/recommendations/anime-signals")]
public class AnimeSignalsController(
    ILocalizer localizer, AnimeSignalSyncService signals, AnimeSignalSources animeSources, MangaBakaLocalStore store,
    ICurrentUser user, IUserSettings userSettings, MakiDbContext db, IServiceScopeFactory scopeFactory,
    ILogger<AnimeSignalsController> logger) : MakiControllerBase(localizer) {
    public record SettingsRequest(bool Enabled, string? Strength = null);
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct) {
        var instanceEnabled = await signals.EnabledAsync(ct);
        var enabled = instanceEnabled &&
            await userSettings.GetAsync(RecommendationsAnimeSignalsEnabled, ct) == "true";
        var strength = AnimeSignalPolicy.ParseStrength(await userSettings.GetAsync(RecommendationsAnimeSignalsStrength, ct));
        var services = (await animeSources.ConnectedAsync(user.UserId, ct)).Select(AnimeSignalSources.NameOf).ToList();
        var stored = await db.AnimeSignals.AsNoTracking().Where(x => x.UserId == user.UserId)
            .Select(
            x => new AnimeSignalRow(x.Service, x.AnimeId, x.MalAnimeId, x.Title, x.Score, x.Status, x.MangaBakaId, x.Format, x.StartDate, x.EndDate, x.Episodes, x.Progress))
            .ToListAsync(ct);

        var rows = AnimeSignalGrouping.Group(stored).OrderByDescending(x => x.Score)
            .ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var precedence = new AnimeSignalPrecedence(
        (await db.Series.AsNoTracking().Where(s => s.MangaBakaId != null).Select(s => (long)s.MangaBakaId!.Value).Distinct().ToListAsync(ct)).ToHashSet(),
        new HashSet<long>((await RecommendationFeedbackService.LikedAsync(db, user.UserId, ct)).Concat(await RecommendationFeedbackService.DislikedAsync(db, user.UserId, ct))),
        (await db.RecommendationSignalOverrides.AsNoTracking().Where(x => x.UserId == user.UserId && x.IgnoreAsSeed).Select(x => x.ProviderId).ToListAsync(ct)).ToHashSet());

        var mangaTitles = new Dictionary<long, (string Title, string? CoverUrl)>();
        var matchedIds = rows.Where(x => x.MangaBakaId is not null).Select(x => x.MangaBakaId!.Value).Distinct().ToList();
        if (matchedIds.Count > 0 && await store.IsAvailableAsync(ct))
            foreach (var hit in await store.GetByIdsAsync(matchedIds, ContentRating.Allowed(user.MaxContentRating), ct))
                if (long.TryParse(hit.ProviderId, out var id)) mangaTitles[id] = (hit.Title, hit.ThumbUrl ?? hit.CoverUrl);
        var entries = rows.Select(row => {
            var supersededBy = row.MangaBakaId is { } matched ? precedence.Reason(matched) : AnimeSupersededBy.None;

            var role = row.MangaBakaId is null
                ? "unmatched"
                : supersededBy != AnimeSupersededBy.None
                    ? "superseded"
                    : row.Role switch {
                        AnimeSignalRole.Positive => "positive",
                        AnimeSignalRole.Avoided => "avoided",
                        _ => "neutral",
                    };
            return new {
                key = row.Key, services = row.Services, animeCount = row.AnimeCount, title = row.Title, score = row.Score,
                status = row.Status.ToString(), mangaBakaId = row.MangaBakaId,
                mangaTitle = row.MangaBakaId is { } id ? mangaTitles.GetValueOrDefault(id).Title : null,
                mangaCoverUrl = row.MangaBakaId is { } cid ? mangaTitles.GetValueOrDefault(cid).CoverUrl : null, role,
                supersededBy = supersededBy switch { AnimeSupersededBy.Library => "library", AnimeSupersededBy.Feedback => "feedback", AnimeSupersededBy.Ignored => "ignored", _ => null, }};
        }).ToList();

        var pull = enabled && !signals.IsRunning(user.UserId)
            ? await PullAsync(
            [.. entries.Where(x => x.role == "positive" && mangaTitles.ContainsKey(x.mangaBakaId!.Value)).Select(x => x.mangaBakaId!.Value)],
            ct)
            : [];
        return Ok(new {
            enabled,
            instanceEnabled,
            pull,
            lastSyncAtUtc = await signals.LastSyncAtAsync(user.UserId, ct),
            syncing = signals.IsRunning(user.UserId),
            progress = signals.Progress(user.UserId) is { } p ? new { looked = p.Looked, total = p.Total } : null,
            services,
            strength = AnimeSignalPolicy.NameOf(strength),

            strengths = Enum.GetValues<AnimeSignalStrength>().Select(
        level => new { value = AnimeSignalPolicy.NameOf(level), ratingShare = AnimeSignalPolicy.RatingShareOf(level), topSeedWeight = AnimeSignalPolicy.SeedWeightOf(AnimeWatchStatus.Completed, 10, level)}),

            counts = new {
            total = entries.Count, matched = entries.Count(x => x.role != "unmatched"),
            positive = entries.Count(x => x.role == "positive"), avoided = entries.Count(x => x.role == "avoided"),
            neutral = entries.Count(x => x.role == "neutral"), superseded = entries.Count(x => x.role == "superseded"),
            unmatched = entries.Count(x => x.role == "unmatched")},
            entries,
        });
    }

    const int MinPullAnime = 10;
    const int MinPullRead = 5;
    static readonly HashSet<string> AdultGenres = new(OrdIgnoreCase) { "Erotica", "Hentai", "Smut", "Adult", "Pornographic", };
    async Task<object[]> PullAsync(IReadOnlyList<long> positive, CancellationToken ct) {
        if (positive.Count < MinPullAnime || !await store.IsAvailableAsync(ct)) return [];
        var read = await db.ChapterProgress.AsNoTracking().Where(p => p.UserId == user.UserId && p.Completed && !p.Watched)
            .Join(db.Series.Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full),
                p => p.SeriesId, s => s.Id, (p, s) => (long)s.MangaBakaId!.Value)
            .Distinct()
            .ToListAsync(ct);

        var allowed = ContentRating.Allowed(user.MaxContentRating);
        read = [.. (await store.GetByIdsAsync(read, allowed, ct))
            .Select(hit => long.TryParse(hit.ProviderId, out var id) ? id : (long?)null)
            .OfType<long>()
            .Distinct()];
        if (read.Count < MinPullRead) return [];
        var rows = await store.GetProfileRowsAsync([.. positive.Concat(read).Distinct()], ct);

        var knownAnime = positive.Distinct().Where(rows.ContainsKey).ToList();
        var knownRead = read.Distinct().Where(rows.ContainsKey).ToList();
        if (knownAnime.Count < MinPullAnime || knownRead.Count < MinPullRead) return [];
        var animeShares = Shares(knownAnime);
        var readShares = Shares(knownRead);
        return [.. animeShares.Select(kv => (Genre: kv.Key, Anime: kv.Value, Read: readShares.GetValueOrDefault(kv.Key)))
            .Where(x => x.Anime > x.Read)
            .OrderByDescending(x => x.Anime - x.Read)
            .ThenBy(x => x.Genre, OrdIgnoreCase)
            .Take(3)
            .Select(x => (object)new { genre = x.Genre, anime = x.Anime, read = x.Read, animeCount = knownAnime.Count })];
        Dictionary<string, double> Shares(IReadOnlyList<long> known) => known.SelectMany(id => rows[id].Genres.Distinct(OrdIgnoreCase))
                .Where(g => !Blank(g) && !AdultGenres.Contains(g))
                .GroupBy(g => g, OrdIgnoreCase)
                .ToDictionary(g => g.Key, g => (double)g.Count() / known.Count, OrdIgnoreCase);
    }

    [HttpPut("settings")]
    public async Task<IActionResult> Settings(SettingsRequest request, CancellationToken ct) {
        if (request.Enabled && !await signals.EnabledAsync(ct)) return Fail("error.animeSignals.disabled");
        await userSettings.SetAsync(RecommendationsAnimeSignalsEnabled, request.Enabled ? "true" : null, ct);
        if (request.Strength is { Length: > 0 } raw) {

            var level = AnimeSignalPolicy.ParseStrength(raw);
            await userSettings.SetAsync(RecommendationsAnimeSignalsStrength,
                level == AnimeSignalPolicy.DefaultStrength ? null : AnimeSignalPolicy.NameOf(level), ct);
        }
        if (request.Enabled) {

            StartBackgroundSync(user.UserId);
        } else {

            var stale = await db.AnimeSignals.Where(x => x.UserId == user.UserId).ToListAsync(ct);
            if (stale.Count > 0) {
                db.AnimeSignals.RemoveRange(stale);
                await db.SaveChangesAsync(ct);
            }
            await userSettings.SetAsync(RecommendationsAnimeSignalsLastSync, null, ct);
        }
        await RecommendationFeedbackService.BumpAsync(db, user.UserId, feedback: false, signal: true, ct);
        return Ok(
        new { enabled = request.Enabled, strength = AnimeSignalPolicy.NameOf(AnimeSignalPolicy.ParseStrength(await userSettings.GetAsync(RecommendationsAnimeSignalsStrength, ct)))});
    }

    [HttpPost("sync")]
    public async Task<IActionResult> Sync(CancellationToken ct) {
        if (!await signals.EnabledForAsync(user.UserId, ct)) return Fail("error.animeSignals.notEnabled");
        if (signals.IsRunning(user.UserId)) return Fail("error.animeSignals.syncRunning");
        StartBackgroundSync(user.UserId);
        return Accepted();
    }

    void StartBackgroundSync(int userId) {
        if (signals.IsRunning(userId)) return;
        _ = Task.Run(async () => {
            try {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<AnimeSignalSyncService>()
                    .SyncUserAsync(userId, CancellationToken.None);
            } catch (Exception ex) { logger.LogWarning(ex, "First anime signal sync failed for user {UserId}", userId); }
        });
    }
}

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/recommendations")]
public class RecommendationFeedbackController(
    RecommendationFeedbackService feedback, ICurrentUser user, ILocalizer localizer, MakiDbContext db,
    SemanticRecommender semantic, IAppSettings settings, SeedWeightService seedWeights, TasteAvoidanceService avoidance,
    AnimeSignalSources animeSources) : MakiControllerBase(localizer) {
    [HttpGet("feedback-lab")]
    public async Task<IActionResult> Lab(CancellationToken ct) {
        var versions = await feedback.VersionsAsync(user.UserId, ct);
        var activity = await feedback.ActivityAsync(user.UserId, null, 20, ct);
        var allowed = ContentRating.Allowed(user.MaxContentRating);
        var now = UtcNow;
        var feedbackCounts = await db.RecommendationFeedback.AsNoTracking()
            .Where(x => x.UserId == user.UserId &&

                (x.Suppression == RecommendationSuppression.Hidden ||
                 x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now ||
                 x.Exposure != RecommendationExposure.None ||
                 x.Sentiment != RecommendationSentiment.None))
            .ToListAsync(ct);
        var sources = await db.Series.AsNoTracking()
            .Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full &&
                (s.ContentRating == null || allowed.Contains(s.ContentRating)))
            .Select(
        s => new { SeriesId = s.Id, s.MangaBakaId, s.Title, AddedAtUtc = db.UserSeriesStates.Where(x => x.UserId == user.UserId && x.SeriesId == s.Id).Select(x => x.AddedToLibraryAtUtc).FirstOrDefault(), Rating = db.UserSeriesStates.Where(x => x.UserId == user.UserId && x.SeriesId == s.Id).Select(x => x.Rating).FirstOrDefault(), SoFar = db.UserSeriesStates.Where(x => x.UserId == user.UserId && x.SeriesId == s.Id).Select(x => x.ProvisionalRating).FirstOrDefault()}).ToListAsync(ct);
        var shelfIds = sources.Select(x => (long)x.MangaBakaId!.Value).Distinct().ToList();

        var incognito = await db.Series.AsNoTracking()
            .CountAsync(s => s.MangaBakaId != null && s.Incognito == IncognitoMode.Full &&
                (s.ContentRating == null || allowed.Contains(s.ContentRating)), ct);

        var snapshot = await seedWeights.SnapshotAsync(db, user, ct);
        var readIds = snapshot.Signals.Keys.ToHashSet();
        var excludedIds = (await db.RecommendationSignalOverrides.AsNoTracking().Where(x => x.UserId == user.UserId && x.IgnoreAsSeed)
            .Select(x => x.ProviderId).ToListAsync(ct)).ToHashSet();
        var entries = await feedback.VisibleTitlesAsync(shelfIds, ct);
        var avoids = await avoidance.LabelsAsync(user, snapshot.Avoided, allowed, ct);
        var weightingEnabled = await settings.GetAsync(RecommendationsPersonalAddWeighting, ct) != "false";
        var labUiEnabled = await settings.GetAsync(RecommendationsFeedbackLab, ct) != "false";

        var animeSignalsAvailable =
            await settings.GetAsync(RecommendationsAnimeSignals, ct) != "false" &&
            (await animeSources.ConnectedAsync(user.UserId, ct)).Count > 0;
        var likedIds = feedbackCounts.Where(x => x.Sentiment == RecommendationSentiment.Liked).Select(x => x.ProviderId).ToHashSet();
        var eligibleShelf = sources.Where(x => snapshot.EffectiveSeriesIds is null || snapshot.EffectiveSeriesIds.Contains(x.SeriesId))
            .Select(x => (Id: (long)x.MangaBakaId!.Value, x.Title, x.Rating, x.SoFar, x.AddedAtUtc))
            .ToList();
        var coveredIds = eligibleShelf.Select(x => x.Id).ToHashSet();

        foreach (var g in sources.GroupBy(x => (long)x.MangaBakaId!.Value))
            if (!coveredIds.Contains(g.Key) && likedIds.Contains(g.Key) && snapshot.Effective.Weights.ContainsKey(g.Key))
                eligibleShelf.Add((g.Key, g.First().Title, null, null, null));
        var steering = Steering(snapshot, eligibleShelf, likedIds, entries, now);
        var recommendationAdds = await RecommendationAddsAsync(allowed, ct);
        return Ok(new {
            capabilities = new { feedback = true, signalOverrides = true, labUi = labUiEnabled,
                personalAddWeighting = weightingEnabled && semantic.IsReady(),
                animeSignals = animeSignalsAvailable },
            rankingMode = semantic.IsReady() ? "semantic" : "fallback",
            versions = new { versions.FeedbackRevision, versions.SignalRevision },
            summary = new {
                visibleShelf = sources.Select(x => x.MangaBakaId).Distinct().Count(),
                personalAdds = sources.Where(x => x.AddedAtUtc != null).Select(x => x.MangaBakaId).Distinct().Count(),
                ratedSources = sources.Where(x => x.Rating != null).Select(x => x.MangaBakaId).Distinct().Count(),
                readSources = readIds.Count,
                excluded = excludedIds.Count(shelfIds.Contains),
                incognito,
                hidden = feedbackCounts.Count(x => x.Suppression == RecommendationSuppression.Hidden),
                dismissed = feedbackCounts.Count(x => x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now),
                exposed = feedbackCounts.Count(x => x.Exposure != RecommendationExposure.None),
                liked = feedbackCounts.Count(x => x.Sentiment == RecommendationSentiment.Liked),
                disliked = feedbackCounts.Count(x => x.Sentiment == RecommendationSentiment.Disliked),

                pushingDown = snapshot.Avoided.Count
            },
            avoids,
            sources = sources.GroupBy(x => x.MangaBakaId)
                .Select(
        g => new { mangaBakaId = g.Key, title = g.First().Title, addedAtUtc = g.Max(x => x.AddedAtUtc), rating = g.Select(x => x.Rating).FirstOrDefault(x => x != null), coverUrl = entries.GetValueOrDefault((long)g.Key!.Value)?.CoverUrl, genres = entries.GetValueOrDefault((long)g.Key!.Value)?.Genres ?? [], isRead = readIds.Contains((long)g.Key!.Value), excluded = excludedIds.Contains((long)g.Key!.Value)}),
            steering,
            recommendationAdds,
            activity
        });
    }

    const int SteeringHeavy = 14;
    const int SteeringLight = 4;
    static object[] Steering(
        SeedSnapshot snapshot, IEnumerable<(long Id, string Title, double? Rating, double? SoFar, DateTime? AddedAt)> shelf,
        HashSet<long> liked, IReadOnlyDictionary<long, CatalogueEntry> entries, DateTime now) {
        var weights = snapshot.Effective.Weights;
        var signals = snapshot.EffectiveSignals ?? snapshot.Signals;

        var rows = shelf.GroupBy(x => x.Id).Select(g => g.OrderBy(x => x.Rating is null).ThenBy(x => x.SoFar is null).First())
            .Where(x => weights.ContainsKey(x.Id))
            .Select(x => {
                var weight = weights[x.Id];

                var likedWon = liked.Contains(x.Id) && Abs(weight - RecommendationFeedbackPolicy.LikedWeight) < 1e-9 &&
                    !(x.Rating is { } r && Abs(r / 5.0 - weight) < 1e-9);
                var addedWon = !likedWon && x.Rating is null && x.AddedAt is { } addedAt &&

                    Abs(RecommendationFeedbackPolicy.AddedWeight(addedAt, now) - weight) < 1e-6;
                var (source, value) = likedWon ? ("liked", null)
                    : x.Rating is { } rating ? ("rating", (double?)rating)
                    : addedWon ? ("added", null)
                    : x.SoFar is { } soFar ? ("sofar", soFar)
                    : liked.Contains(x.Id) ? ("liked", null)
                    : signals.TryGetValue(x.Id, out var signal) && signal.HasReading
                        ? signal.Completed > 0
                            ? (signal.StatusCompleted || (signal.Downloaded > 0 && signal.Completed >= signal.Downloaded)
                                ? "finished" : "read", (double?)signal.Completed)
                            : ("finished", null)
                    : ("added", null);
                return new { x.Id, x.Title, Weight = weight, Source = source, Value = value };
            })
            .ToList();
        var heavy = rows.Where(r => r.Weight > 1.0).OrderByDescending(r => r.Weight).ThenBy(r => r.Id).Take(SteeringHeavy);
        var light = rows.Where(r => r.Weight < 1.0).OrderBy(r => r.Weight).ThenBy(r => r.Id).Take(SteeringLight);
        return [.. heavy.Concat(light).Select(
        r => (object)new { mangaBakaId = r.Id, title = r.Title, coverUrl = entries.GetValueOrDefault(r.Id)?.CoverUrl, weight = r.Weight, source = r.Source, value = r.Value})];
    }

    const int WaitingShown = 3;
    async Task<object?> RecommendationAddsAsync(IReadOnlyList<string> allowed, CancellationToken ct) {
        var adds = await db.UserSeriesStates.AsNoTracking().Where(x => x.UserId == user.UserId && x.AddedFrom == "recommendation")
            .Join(
        db.Series.Where(s => s.Incognito != IncognitoMode.Full && s.ArchivedAt == null && (s.ContentRating == null || allowed.Contains(s.ContentRating))),
        x => x.SeriesId, s => s.Id,
        (x, s) => new { s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, x.Status, x.AddedToLibraryAtUtc, HasFile = db.Chapters.Any(c => c.SeriesId == s.Id && c.ChapterFileId != null), Started = db.ChapterProgress.Any(p => p.UserId == user.UserId && p.SeriesId == s.Id && p.UnreadAt == null && !p.Watched && (p.Completed || p.PageIndex > 0))})
            .ToListAsync(ct);
        if (adds.Count < 3) return null;
        return new {
        added = adds.Count, started = adds.Count(a => a.Started),
        finished = adds.Count(a => a.Started && a.Status == ReadingStatus.Completed),
        waiting = adds.Where(a => a.HasFile && !a.Started && a.Status is ReadingStatus.PlanToRead or ReadingStatus.Reading).OrderByDescending(a => a.AddedToLibraryAtUtc).ThenBy(a => a.Id).Take(WaitingShown).Select(a => new { seriesId = a.Id, title = a.Title, coverUrl = SeriesDto.CoverUrlFor(a.Id, a.CoverPath, a.LastMetadataRefresh) }).ToList()};
    }

    [HttpGet("feedback")]
    public async Task<IActionResult> States(long? cursor, int limit,
        string? state, string? sort, CancellationToken ct) {
        if (state is not null and not ("hidden" or "dismissed" or "exposed"))
            return Fail("error.feedback.unsupportedState");
        if (sort is not null and not "recent") return Fail("error.feedback.unsupportedSort");
        return Ok(await feedback.StatesAsync(user.UserId, cursor, limit <= 0 ? 40 : limit, ct, state, sort));
    }

    [HttpGet("feedback/activity")]
    public async Task<IActionResult> Activity(long? cursor, int limit, CancellationToken ct) =>
        Ok(await feedback.ActivityAsync(user.UserId, cursor, limit <= 0 ? 40 : limit, ct));
    [HttpGet("feedback/{id:long}")]
    public async Task<IActionResult> State(long id, CancellationToken ct) {
        var state = await feedback.CurrentStateAsync(user.UserId, id, ct);
        return state is null ? NotFound() : Ok(state);
    }

    [HttpPut("feedback/{id:long}")]
    public async Task<IActionResult> Mutate(long id, FeedbackCommand command, CancellationToken ct) {
        try { return Ok(await feedback.MutateAsync(user.UserId, id, command, ct)); }

        catch (FeedbackConflictException ex) { return Conflict(new {
            code = ex.Key, error = Localizer.Get(ex.Key, ex.Args), current = await feedback.CurrentStateAsync(user.UserId, id, ct)}); } catch (FeedbackNotFoundException ex) { return NotFoundMsg(ex.Key, ex.Args); } catch (FeedbackMetadataUnavailableException ex) { return UnavailableMsg(ex.Key, ex.Args); } catch (FeedbackValidationException ex) { return Fail(ex.Key, ex.Args); } catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.changed"); } catch (SqliteException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.changed"); }
    }

    [HttpPost("feedback/{id:long}/franchise")]
    public async Task<IActionResult> MutateFranchise(long id, FranchiseFeedbackCommand command, CancellationToken ct) {
        try { return Ok(await feedback.HideFranchiseAsync(user.UserId, id, command.Action, command.ClientMutationId, ct)); } catch (FeedbackConflictException ex) { return ConflictMsg(ex.Key, ex.Args); } catch (FeedbackNotFoundException ex) { return NotFoundMsg(ex.Key, ex.Args); } catch (FeedbackMetadataUnavailableException ex) { return UnavailableMsg(ex.Key, ex.Args); } catch (FeedbackValidationException ex) { return Fail(ex.Key, ex.Args); } catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.changed"); } catch (SqliteException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.changed"); }
    }

    [HttpPost("feedback/events/{id:long}/undo")]
    public async Task<IActionResult> Undo(long id, FeedbackUndoCommand command, CancellationToken ct) {
        try { return Ok(await feedback.UndoAsync(user.UserId, id, command.ClientMutationId, command.ExpectedRevision, ct)); } catch (FeedbackConflictException ex) { return ConflictMsg(ex.Key, ex.Args); } catch (FeedbackNotFoundException ex) { return NotFoundMsg(ex.Key, ex.Args); } catch (FeedbackValidationException ex) { return Fail(ex.Key, ex.Args); } catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.changed"); } catch (SqliteException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.changed"); }
    }

    [HttpGet("signal-overrides")]
    public async Task<IActionResult> SignalOverrides(CancellationToken ct) =>
        Ok(await feedback.SignalOverridesAsync(user.UserId, ct));
    [HttpPut("signal-overrides/{id:long}")]
    public async Task<IActionResult> SetSignalOverride(long id, SignalOverrideCommand command, CancellationToken ct) {
        try { return Ok(await feedback.SetSignalOverrideAsync(user.UserId, id, command, ct)); } catch (FeedbackConflictException ex) { return ConflictMsg(ex.Key, ex.Args); } catch (FeedbackNotFoundException ex) { return NotFoundMsg(ex.Key, ex.Args); } catch (FeedbackValidationException ex) { return Fail(ex.Key, ex.Args); } catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.signalChanged"); } catch (SqliteException ex) when (IsWriteConflict(ex)) { return ConflictMsg("error.feedback.signalChanged"); }
    }

    [HttpDelete("signal-overrides/{id:long}")]
    public async Task<IActionResult> ClearSignalOverride(long id,
        [FromHeader(Name = "X-Client-Mutation-Id")] Guid mutationId,
        [FromHeader(Name = "If-Match")] long expectedRevision, CancellationToken ct) =>
        await SetSignalOverride(id, new SignalOverrideCommand(false, mutationId, expectedRevision), ct);
    public record FeedbackUndoCommand(Guid ClientMutationId, long ExpectedRevision);
    static bool IsWriteConflict(Exception exception) => exception switch {
        DbUpdateConcurrencyException => true,
        SqliteException sqlite => sqlite.SqliteErrorCode is 5 or 6 or 19,
        DbUpdateException update when update.InnerException is not null => IsWriteConflict(update.InnerException),
        _ => false
    };
}

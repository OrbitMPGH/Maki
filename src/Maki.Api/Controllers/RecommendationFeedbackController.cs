using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Core.Entities;
using Maki.Data;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/recommendations")]
public class RecommendationFeedbackController(RecommendationFeedbackService feedback, ICurrentUser user,
    ILocalizer localizer,
    MakiDbContext db, SemanticRecommender semantic,
    IAppSettings settings, SeedWeightService seedWeights,
    TasteAvoidanceService avoidance, AnimeSignalSources animeSources) : ControllerBase
{
    [HttpGet("feedback-lab")]
    public async Task<IActionResult> Lab(CancellationToken ct)
    {
        var versions = await feedback.VersionsAsync(user.UserId, ct);
        var activity = await feedback.ActivityAsync(user.UserId, null, 20, ct);
        var allowed = ContentRating.Allowed(user.MaxContentRating);
        var now = DateTime.UtcNow;
        var feedbackCounts = await db.RecommendationFeedback.AsNoTracking()
            .Where(x => x.UserId == user.UserId &&
                // Sentiment belongs in here on its own account: a thumbs up leaves suppression and
                // exposure untouched, so without it every liked title counts as nothing.
                (x.Suppression == RecommendationSuppression.Hidden ||
                 x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now ||
                 x.Exposure != RecommendationExposure.None ||
                 x.Sentiment != RecommendationSentiment.None))
            .ToListAsync(ct);
        var sources = await db.Series.AsNoTracking()
            .Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full &&
                (s.ContentRating == null || allowed.Contains(s.ContentRating)))
            .Select(s => new
            {
                SeriesId = s.Id, s.MangaBakaId, s.Title,
                AddedAtUtc = db.UserSeriesStates.Where(x => x.UserId == user.UserId && x.SeriesId == s.Id)
                    .Select(x => x.AddedToLibraryAtUtc).FirstOrDefault(),
                Rating = db.UserSeriesStates.Where(x => x.UserId == user.UserId && x.SeriesId == s.Id)
                    .Select(x => x.Rating).FirstOrDefault(),
                SoFar = db.UserSeriesStates.Where(x => x.UserId == user.UserId && x.SeriesId == s.Id)
                    .Select(x => x.ProvisionalRating).FirstOrDefault()
            }).ToListAsync(ct);
        var shelfIds = sources.Select(x => (long)x.MangaBakaId!.Value).Distinct().ToList();
        // Named on the Lab so its shelf count can say why it is short of the library's.
        var incognito = await db.Series.AsNoTracking()
            .CountAsync(s => s.MangaBakaId != null && s.Incognito == IncognitoMode.Full &&
                (s.ContentRating == null || allowed.Contains(s.ContentRating)), ct);
        // The same snapshot the recommender steers with, so the chips describe the set that is
        // actually being subtracted rather than a second count of the feedback rows. Its signals
        // are read over the same visible shelf, so they stand in for a second read.
        var snapshot = await seedWeights.SnapshotAsync(db, user, ct);
        var readIds = snapshot.Signals.Keys.ToHashSet();
        var excludedIds = (await db.RecommendationSignalOverrides.AsNoTracking()
            .Where(x => x.UserId == user.UserId && x.IgnoreAsSeed)
            .Select(x => x.ProviderId).ToListAsync(ct)).ToHashSet();
        var entries = await feedback.VisibleTitlesAsync(shelfIds, ct);
        var avoids = await avoidance.LabelsAsync(user, snapshot.Avoided, allowed, ct);
        var weightingEnabled = await settings.GetAsync(SettingKeys.RecommendationsPersonalAddWeighting, ct) != "false";
        var labUiEnabled = await settings.GetAsync(SettingKeys.RecommendationsFeedbackLab, ct) != "false";
        // Whether the anime panel is worth rendering at all: the instance allows it and this reader
        // has a tracker it could actually read. Deliberately NOT their opt-in - the client gates the
        // whole section on this, opt-in switch included, so folding that in would make the switch
        // impossible to reach. The opt-in state is `enabled` on GET anime-signals.
        var animeSignalsAvailable =
            await settings.GetAsync(SettingKeys.RecommendationsAnimeSignals, ct) != "false" &&
            (await animeSources.ConnectedAsync(user.UserId, ct)).Count > 0;
        var likedIds = feedbackCounts.Where(x => x.Sentiment == RecommendationSentiment.Liked)
            .Select(x => x.ProviderId).ToHashSet();
        var eligibleShelf = sources
            .Where(x => snapshot.EffectiveSeriesIds is null || snapshot.EffectiveSeriesIds.Contains(x.SeriesId))
            .Select(x => (Id: (long)x.MangaBakaId!.Value, x.Title, x.Rating, x.SoFar, x.AddedAtUtc))
            .ToList();
        var coveredIds = eligibleShelf.Select(x => x.Id).ToHashSet();
        // On multi-user instances, an untouched shelf copy liked by the caller steers via Liked
        // even though no local copy entered EffectiveSeriesIds; include a bare entry so Feedback Lab
        // still explains it as "liked" without leaking another copy's rating or add timestamp.
        foreach (var g in sources.GroupBy(x => (long)x.MangaBakaId!.Value))
        {
            if (!coveredIds.Contains(g.Key)
                && likedIds.Contains(g.Key)
                && snapshot.Effective.Weights.ContainsKey(g.Key))
            {
                eligibleShelf.Add((g.Key, g.First().Title, null, null, null));
            }
        }

        var steering = Steering(snapshot, eligibleShelf, likedIds, entries, now);
        var recommendationAdds = await RecommendationAddsAsync(allowed, ct);
        return Ok(new
        {
            capabilities = new { feedback = true, signalOverrides = true, labUi = labUiEnabled,
                personalAddWeighting = weightingEnabled && semantic.IsReady(),
                animeSignals = animeSignalsAvailable },
            rankingMode = semantic.IsReady() ? "semantic" : "fallback",
            versions = new { versions.FeedbackRevision, versions.SignalRevision },
            summary = new
            {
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
                // Thumbs down plus low-rated shelf titles, deduplicated, because a title that is
                // both is one push and not two. Taken off the snapshot rather than recounted here.
                pushingDown = snapshot.Avoided.Count
            },
            avoids,
            sources = sources.GroupBy(x => x.MangaBakaId)
                .Select(g => new
                {
                    mangaBakaId = g.Key,
                    title = g.First().Title,
                    addedAtUtc = g.Max(x => x.AddedAtUtc),
                    rating = g.Select(x => x.Rating).FirstOrDefault(x => x != null),
                    coverUrl = entries.GetValueOrDefault((long)g.Key!.Value)?.CoverUrl,
                    genres = entries.GetValueOrDefault((long)g.Key!.Value)?.Genres ?? Array.Empty<string>(),
                    isRead = readIds.Contains((long)g.Key!.Value),
                    excluded = excludedIds.Contains((long)g.Key!.Value)
                }),
            steering,
            recommendationAdds,
            activity
        });
    }

    /// <summary>Shelf series named under "What steers your picks most"; the page shows as many as fit.</summary>
    private const int SteeringHeavy = 14;

    /// <summary>Damped series shown past the neutral mark.</summary>
    private const int SteeringLight = 4;

    /// <summary>
    /// The shelf series that weigh most in the recommendations and the ones weighed below neutral,
    /// off the same snapshot the recommender seeds with, each with what its weight came from. Anime
    /// seeds are left out: they are not on the shelf and the anime panel names them.
    /// </summary>
    private static object[] Steering(
        SeedSnapshot snapshot,
        IEnumerable<(long Id, string Title, double? Rating, double? SoFar, DateTime? AddedAt)> shelf,
        HashSet<long> liked,
        IReadOnlyDictionary<long, CatalogueEntry> entries,
        DateTime now)
    {
        var weights = snapshot.Effective.Weights;
        // What a source gave the series decides its label; the whole-shelf weight is what it steers by.
        var steering = snapshot.Effective.ShelfWeights ?? weights;
        var signals = snapshot.EffectiveSignals ?? snapshot.Signals;
        var newestRead = snapshot.NewestRead;
        // Two local copies of one MangaBaka id share a weight; the one carrying a rating explains it.
        var rows = shelf
            .GroupBy(x => x.Id)
            .Select(g => g.OrderBy(x => x.Rating is null).ThenBy(x => x.SoFar is null).First())
            .Where(x => steering.ContainsKey(x.Id))
            .Select(x =>
            {
                var weight = weights.GetValueOrDefault(x.Id, TasteWeights.Neutral);
                // A thumbs up takes the larger of its own weight and what the rating gave, so when
                // the weight is the liked weight and not the rating's own, the thumbs up won and is
                // what the card names. Otherwise the order SeedWeightService applies them in: a
                // final rating, then a so-far rating, then the reading itself.
                // An unrated recent add takes the larger of its add weight and its reading weight,
                // so when the weight is the add's, the add is the reason.
                var likedWon = liked.Contains(x.Id) &&
                    Math.Abs(weight - RecommendationFeedbackPolicy.LikedWeight) < 1e-9 &&
                    !(x.Rating is { } r && Math.Abs(r / 5.0 - weight) < 1e-9);
                var addedWon = !likedWon && x.Rating is null && x.AddedAt is { } addedAt &&
                    // The add weight decays by the second and the snapshot read its own clock, so
                    // the two agree to about a millionth, not exactly.
                    Math.Abs(RecommendationFeedbackPolicy.AddedWeight(addedAt, now) - weight) < 1e-6;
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
                var steers = steering[x.Id];
                // Named only from one half-life back: a barely read series is light without its age.
                var aged = steers < 1.0 && steers < weight && signals.TryGetValue(x.Id, out var read)
                    ? read.LastReadAt is not { } last ? "undated"
                        : (newestRead!.Value - last).TotalDays >= TasteTuning.Default.ShelfHalfLifeDays ? "old" : null
                    : null;
                // A series still waiting to be read steers less with time. That says nothing about the reader's taste,
                // and there can be hundreds, so none takes a place among the damped ones.
                var waits = weight >= 1.0 && !(signals.TryGetValue(x.Id, out var own) && own.HasReading);
                return new { x.Id, x.Title, Weight = steers, Source = source, Value = value, Aged = aged, Waits = waits };
            })
            .ToList();

        var heavy = rows.Where(r => r.Weight > 1.0).OrderByDescending(r => r.Weight).ThenBy(r => r.Id).Take(SteeringHeavy);
        var light = rows.Where(r => r.Weight < 1.0 && !r.Waits).OrderBy(r => r.Weight).ThenBy(r => r.Id).Take(SteeringLight);
        return [.. heavy.Concat(light).Select(r => (object)new
        {
            mangaBakaId = r.Id,
            title = r.Title,
            coverUrl = entries.GetValueOrDefault(r.Id)?.CoverUrl,
            weight = r.Weight,
            source = r.Source,
            value = r.Value,
            aged = r.Aged,
        })];
    }

    /// <summary>Series named as waiting to be started.</summary>
    private const int WaitingShown = 3;

    /// <summary>
    /// What became of the series the reader added from a recommendation: how many they started and
    /// finished, and a few still unstarted with a chapter on disk. Null under three such adds.
    /// Started is the reader's own progress on that exact series, a page into chapter 1 included,
    /// so another copy under the same MangaBaka id never counts for it; finished is a subset of it.
    /// </summary>
    private async Task<object?> RecommendationAddsAsync(IReadOnlyList<string> allowed, CancellationToken ct)
    {
        var adds = await db.UserSeriesStates.AsNoTracking()
            .Where(x => x.UserId == user.UserId && x.AddedFrom == "recommendation")
            .Join(db.Series.Where(s => s.Incognito != IncognitoMode.Full && s.ArchivedAt == null &&
                    (s.ContentRating == null || allowed.Contains(s.ContentRating))),
                x => x.SeriesId, s => s.Id,
                (x, s) => new
                {
                    s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh, x.Status, x.AddedToLibraryAtUtc,
                    HasFile = db.Chapters.Any(c => c.SeriesId == s.Id && c.ChapterFileId != null),
                    Started = db.ChapterProgress.Any(p => p.UserId == user.UserId && p.SeriesId == s.Id &&
                        p.UnreadAt == null && !p.Watched && (p.Completed || p.PageIndex > 0)),
                })
            .ToListAsync(ct);
        if (adds.Count < 3)
        {
            return null;
        }

        return new
        {
            added = adds.Count,
            started = adds.Count(a => a.Started),
            finished = adds.Count(a => a.Started && a.Status == ReadingStatus.Completed),
            waiting = adds
                .Where(a => a.HasFile && !a.Started &&
                    a.Status is ReadingStatus.PlanToRead or ReadingStatus.Reading)
                .OrderByDescending(a => a.AddedToLibraryAtUtc)
                .ThenBy(a => a.Id)
                .Take(WaitingShown)
                .Select(a => new
                {
                    seriesId = a.Id,
                    title = a.Title,
                    coverUrl = SeriesDto.CoverUrlFor(a.Id, a.CoverPath, a.LastMetadataRefresh),
                })
                .ToList(),
        };
    }

    [HttpGet("feedback")]
    public async Task<IActionResult> States([FromQuery] long? cursor, [FromQuery] int limit,
        [FromQuery] string? state, [FromQuery] string? sort, CancellationToken ct)
    {
        if (state is not null and not ("hidden" or "dismissed" or "exposed"))
            return this.Fail(localizer, "error.feedback.unsupportedState");
        if (sort is not null and not "recent")
            return this.Fail(localizer, "error.feedback.unsupportedSort");
        return Ok(await feedback.StatesAsync(user.UserId, cursor, limit <= 0 ? 40 : limit, ct, state, sort));
    }

    [HttpGet("feedback/activity")]
    public async Task<IActionResult> Activity([FromQuery] long? cursor, [FromQuery] int limit, CancellationToken ct) =>
        Ok(await feedback.ActivityAsync(user.UserId, cursor, limit <= 0 ? 40 : limit, ct));

    [HttpGet("feedback/{id:long}")]
    public async Task<IActionResult> State(long id, CancellationToken ct)
    {
        var state = await feedback.CurrentStateAsync(user.UserId, id, ct);
        return state is null ? NotFound() : Ok(state);
    }

    [HttpPut("feedback/{id:long}")]
    public async Task<IActionResult> Mutate(long id, [FromBody] FeedbackCommand command, CancellationToken ct)
    {
        try { return Ok(await feedback.MutateAsync(user.UserId, id, command, ct)); }
        // The conflict body carries the current state beside the message, so it is built here rather
        // than through ApiResults; the two fields it shares with every other failure keep their names.
        catch (FeedbackConflictException ex) { return Conflict(new { code = ex.Key,
            error = localizer.Get(ex.Key, ex.Args),
            current = await feedback.CurrentStateAsync(user.UserId, id, ct) }); }
        catch (FeedbackNotFoundException ex) { return this.NotFoundMessage(localizer, ex.Key, ex.Args); }
        catch (FeedbackMetadataUnavailableException ex) { return this.Unavailable(localizer, ex.Key, ex.Args); }
        catch (FeedbackValidationException ex) { return this.Fail(localizer, ex.Key, ex.Args); }
        catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.changed"); }
        catch (SqliteException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.changed"); }
    }

    [HttpPost("feedback/{id:long}/franchise")]
    public async Task<IActionResult> MutateFranchise(long id, [FromBody] FranchiseFeedbackCommand command,
        CancellationToken ct)
    {
        try { return Ok(await feedback.HideFranchiseAsync(user.UserId, id, command.Action, command.ClientMutationId, ct)); }
        catch (FeedbackConflictException ex) { return this.Conflict(localizer, ex.Key, ex.Args); }
        catch (FeedbackNotFoundException ex) { return this.NotFoundMessage(localizer, ex.Key, ex.Args); }
        catch (FeedbackMetadataUnavailableException ex) { return this.Unavailable(localizer, ex.Key, ex.Args); }
        catch (FeedbackValidationException ex) { return this.Fail(localizer, ex.Key, ex.Args); }
        catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.changed"); }
        catch (SqliteException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.changed"); }
    }

    [HttpPost("feedback/events/{id:long}/undo")]
    public async Task<IActionResult> Undo(long id, [FromBody] FeedbackUndoCommand command, CancellationToken ct)
    {
        try { return Ok(await feedback.UndoAsync(user.UserId, id, command.ClientMutationId, command.ExpectedRevision, ct)); }
        catch (FeedbackConflictException ex) { return this.Conflict(localizer, ex.Key, ex.Args); }
        catch (FeedbackNotFoundException ex) { return this.NotFoundMessage(localizer, ex.Key, ex.Args); }
        catch (FeedbackValidationException ex) { return this.Fail(localizer, ex.Key, ex.Args); }
        catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.changed"); }
        catch (SqliteException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.changed"); }
    }

    [HttpGet("signal-overrides")]
    public async Task<IActionResult> SignalOverrides(CancellationToken ct) =>
        Ok(await feedback.SignalOverridesAsync(user.UserId, ct));

    [HttpPut("signal-overrides/{id:long}")]
    public async Task<IActionResult> SetSignalOverride(long id, [FromBody] SignalOverrideCommand command, CancellationToken ct)
    {
        try { return Ok(await feedback.SetSignalOverrideAsync(user.UserId, id, command, ct)); }
        catch (FeedbackConflictException ex) { return this.Conflict(localizer, ex.Key, ex.Args); }
        catch (FeedbackNotFoundException ex) { return this.NotFoundMessage(localizer, ex.Key, ex.Args); }
        catch (FeedbackValidationException ex) { return this.Fail(localizer, ex.Key, ex.Args); }
        catch (DbUpdateException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.signalChanged"); }
        catch (SqliteException ex) when (IsWriteConflict(ex)) { return this.Conflict(localizer, "error.feedback.signalChanged"); }
    }

    [HttpDelete("signal-overrides/{id:long}")]
    public async Task<IActionResult> ClearSignalOverride(long id,
        [FromHeader(Name = "X-Client-Mutation-Id")] Guid mutationId,
        [FromHeader(Name = "If-Match")] long expectedRevision, CancellationToken ct) =>
        await SetSignalOverride(id, new SignalOverrideCommand(false, mutationId, expectedRevision), ct);

    public record FeedbackUndoCommand(Guid ClientMutationId, long ExpectedRevision);

    private static bool IsWriteConflict(Exception exception) => exception switch
    {
        DbUpdateConcurrencyException => true,
        SqliteException sqlite => sqlite.SqliteErrorCode is 5 or 6 or 19,
        DbUpdateException update when update.InnerException is not null => IsWriteConflict(update.InnerException),
        _ => false
    };
}

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/series/{id:int}/metadata")]
public class SeriesMetadataController(
    ILocalizer localizer, MakiDbContext db, SeriesMetadataRefreshService metadataRefresh, SeriesMetadataChangeLog changeLog,
    SeriesIdentityService identity, ICurrentUser currentUser, KavitaScanService kavitaScans) : ControllerBase {
    private const int HistoryLimit = 200;
    internal const int MaxTitleLength = 500;
    internal const int MaxOverviewLength = 20_000;
    internal const int MaxGenres = 50;
    internal const int MaxGenreLength = 100;
    internal const int MaxCount = 100_000;
    internal const int MinYear = 1800;
    internal const int MaxYear = 2100;
    internal const int MaxAltTitles = 100;
    internal const int MaxLanguageLength = 20;
    private const SeriesMetadataField Editable =
        SeriesMetadataField.Title | SeriesMetadataField.Overview | SeriesMetadataField.Status |
        SeriesMetadataField.TotalChapters | SeriesMetadataField.TotalVolumes | SeriesMetadataField.Genres |
        SeriesMetadataField.Year | SeriesMetadataField.AuthorStory | SeriesMetadataField.AuthorArt |
        SeriesMetadataField.Publisher | SeriesMetadataField.AltTitles | SeriesMetadataField.SortTitle |
        SeriesMetadataField.Type | SeriesMetadataField.ContentRating;
    public record EditMetadataRequest(
        IReadOnlyList<string>? Fields, string? Title = null, string? Overview = null, string? Status = null,
        int? TotalChapters = null, int? TotalVolumes = null, IReadOnlyList<string>? Genres = null, int? Year = null,
        string? AuthorStory = null, string? AuthorArt = null, string? Publisher = null,
        IReadOnlyList<LocalizedTitleDto>? AltTitles = null, string? SortTitle = null, string? Type = null,
        string? ContentRating = null);
    public record ResetMetadataRequest(IReadOnlyList<string>? Fields);
    private static async Task RematchAfterAsync(Task running, int seriesId, IServiceScopeFactory scopeFactory, SourceMatchQueue sourceMatchQueue) {
        try { await running; } catch {
            // The run's own failure is logged by the worker; the re-match below still goes ahead.
        }
        using var scope = scopeFactory.CreateScope();
        try {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var flagged = await db.Series.IgnoreQueryFilters().Where(s => s.Id == seriesId && s.ArchivedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceMatchPending, true));
            if (flagged > 0) sourceMatchQueue.Enqueue(seriesId);
        } catch (Exception ex) {
            scope.ServiceProvider.GetRequiredService<ILogger<SeriesMetadataController>>()
                .LogWarning(ex, "Could not queue a source re-match for linked series {Id}", seriesId);
        }
    }

    public record LinkMetadataRequest(string? ProviderId);
    public record MetadataStateDto(IReadOnlyList<string> LockedFields, bool Refreshed = false, bool CoverRestored = true);
    public record MetadataChangeDto(int Id, string Field, string? OldValue, string? NewValue, string Source, string? UserName, DateTime ChangedAt);
    [HttpGet("history")]
    public async Task<IActionResult> History(int id, CancellationToken ct, [FromServices] IAppSettings? appSettings = null) {
        var loginNamesVisible = await UserNameVisibility.LoginNamesVisibleAsync(appSettings, ct);
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return NotFound();
        var rows = await db.SeriesMetadataChanges.AsNoTracking().Where(c => c.SeriesId == id).OrderByDescending(c => c.ChangedAtUtc)
            .ThenByDescending(c => c.Id)
            .Take(HistoryLimit)
            .Select(
        c => new { Change = c, Editor = db.Users.Where(u => u.Id == c.UserId).Select(u => new { u.DisplayName, u.UserName }).FirstOrDefault()})
            .ToListAsync(ct);
        return Ok(rows.Select(
        r => new MetadataChangeDto(
            r.Change.Id, SeriesDto.MetadataFieldName(r.Change.Field), r.Change.OldValue, r.Change.NewValue,
            r.Change.Source == MetadataChangeSource.User ? "user" : "refresh",
            r.Editor is null || r.Change.UserId is not { } editorId ? null : UserNameVisibility.For(currentUser, editorId, r.Editor.DisplayName, r.Editor.UserName, loginNamesVisible),
            DateTime.SpecifyKind(r.Change.ChangedAtUtc, DateTimeKind.Utc))));
    }

    [Authorize(Policy = Policies.EditMetadata), HttpPut]
    public async Task<IActionResult> Edit(int id, [FromBody] EditMetadataRequest request, CancellationToken ct) {
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (ParseFields(request.Fields, Editable) is not { } fields) return this.Fail(localizer, "error.metadata.unknownField");
        if (fields == SeriesMetadataField.None) return this.Fail(localizer, "error.metadata.noFields");
        if (Validate(request, fields) is { } error)
            return this.Fail(localizer, error, new { max = MaxCount, minYear = MinYear, maxYear = MaxYear, ratings = string.Join(", ", ContentRating.All) });
        if (Has(fields, SeriesMetadataField.ContentRating) && !MayRate(series.ContentRating, request.ContentRating))
            return this.Fail(localizer, "error.preview.contentRating");
        var before = SeriesMetadataChangeLog.Snapshot.Of(series);
        var oldKey = SeriesIdentity.For(series);
        var overview = series.Overview;
        var genres = string.Join(", ", series.Genres);
        var altTitles = series.AltTitles;
        Apply(series, request, fields);
        var userId = currentUser.UserId;
        const MetadataChangeSource user = MetadataChangeSource.User;
        changeLog.Record(series, SeriesMetadataField.Title, before.Title, series.Title, user, userId);
        changeLog.RecordStatus(series, before.Status, series.Status, user, userId);
        changeLog.Record(series, SeriesMetadataField.TotalChapters,
            SeriesMetadataChangeLog.Text(before.TotalChapters), SeriesMetadataChangeLog.Text(series.TotalChapters), user, userId);
        changeLog.Record(series, SeriesMetadataField.TotalVolumes,
            SeriesMetadataChangeLog.Text(before.TotalVolumes), SeriesMetadataChangeLog.Text(series.TotalVolumes), user, userId);
        changeLog.Record(series, SeriesMetadataField.Genres, genres, string.Join(", ", series.Genres), user, userId);
        changeLog.RecordDetails(series, before, user, userId);
        if (!string.Equals(overview, series.Overview, StringComparison.Ordinal))
            changeLog.RecordReplaced(series, SeriesMetadataField.Overview, userId);
        if (!SeriesMetadataChangeLog.SameTitles(altTitles, series.AltTitles))
            changeLog.RecordReplaced(series, SeriesMetadataField.AltTitles, userId);
        await SaveAsync(series, oldKey, fields, SeriesMetadataField.None, ct);
        await changeLog.PublishAsync(ct);
        return Ok(new MetadataStateDto(SeriesDto.LockedFieldNames(series.LockedFields)));
    }

    [Authorize(Policy = Policies.EditMetadata), HttpPost("reset")]
    public async Task<IActionResult> Reset(int id, [FromBody] ResetMetadataRequest request, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (ParseFields(request.Fields, Editable | SeriesMetadataField.Cover) is not { } fields)
            return this.Fail(localizer, "error.metadata.unknownField");
        if (fields == SeriesMetadataField.None) return this.Fail(localizer, "error.metadata.noFields");
        if (Has(fields, SeriesMetadataField.ContentRating) &&
            !ContentRating.Permits(series.ContentRating, currentUser.MaxContentRating))
            return this.Fail(localizer, "error.preview.contentRating");
        var oldKey = SeriesIdentity.For(series);
        series.LockedFields &= ~fields;
        var resetCover = (fields & SeriesMetadataField.Cover) != 0;
        var result = new SeriesMetadataRefreshService.RefreshResult(false, false);
        if (await metadataRefresh.LookupAsync(series, ct) is { } metadata) {
            // A reset may not hand an editor a rating they could not have typed in themselves.
            if (Has(fields, SeriesMetadataField.ContentRating) &&
                !ContentRating.Permits(metadata.ContentRating, currentUser.MaxContentRating))
                return this.Fail(localizer, "error.metadata.resetAboveRatingLimit");
            result = await metadataRefresh.ApplyAsync(series, metadata, includeCover: resetCover, restore: fields, ct,
                reloadSeries: async () => {
                    if (await SeriesMetadataLocks.ReloadAsync(db, series, ct)) {
                        series.LockedFields &= ~fields;
                        oldKey = SeriesIdentity.For(series);
                    }
                });
            if (db.Entry(series).State == EntityState.Detached) return NotFound();
        }
        var refreshed = result.Refreshed;
        await SaveAsync(series, oldKey, SeriesMetadataField.None, fields, ct);
        await changeLog.PublishAsync(ct);
        if (refreshed && series.RootFolder is { } rootFolder)
            kavitaScans.QueuePush(Path.Combine(rootFolder.Path, series.FolderName), series.Id);
        return Ok(new MetadataStateDto(SeriesDto.LockedFieldNames(series.LockedFields), refreshed, !resetCover || result.CoverReplaced));
    }

    [Authorize(Policy = Policies.EditMetadata), HttpPost("link")]
    public async Task<IActionResult> Link(
        int id, [FromBody] LinkMetadataRequest request, [FromServices] IEnumerable<IMetadataProvider> providers,
        [FromServices] SourceMatchQueue sourceMatchQueue, CancellationToken ct,
        [FromServices] IServiceScopeFactory? scopeFactory = null) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.MangaBakaId is not null) return this.Conflict(localizer, "error.metadata.alreadyLinked");
        var metadata = string.IsNullOrWhiteSpace(request.ProviderId)
            ? null
            : await providers.First().GetAsync(request.ProviderId.Trim(), ct);
        if (metadata?.MangaBakaId is not { } mangaBakaId) return this.Fail(localizer, "error.series.metadataNotFound");
        if (!ContentRating.Permits(metadata.ContentRating, currentUser.MaxContentRating))
            return this.Fail(localizer, "error.preview.contentRating");
        using (await SeriesLocks.ProviderIdAsync(mangaBakaId, ct))
        using (await SeriesLocks.SeriesAsync(id, ct)) {
            // Two links with different ids hold different provider locks, so the series lock is what
            // keeps the second from overwriting the first.
            await db.Entry(series).ReloadAsync(ct);
            if (db.Entry(series).State == EntityState.Detached) return NotFound();
            if (series.MangaBakaId is not null) return this.Conflict(localizer, "error.metadata.alreadyLinked");
            if (await db.Series.IgnoreQueryFilters().AnyAsync(s => s.MangaBakaId == mangaBakaId && s.Id != id, ct))
                return this.Conflict(localizer, "error.metadata.linkTaken");
            var oldKey = SeriesIdentity.For(series);
            await metadataRefresh.ApplyAsync(series, metadata, includeCover: true, SeriesMetadataField.None, ct,
                reloadSeries: async () => {
                    if (await SeriesMetadataLocks.ReloadAsync(db, series, ct)) oldKey = SeriesIdentity.For(series);
                });
            if (db.Entry(series).State == EntityState.Detached) return NotFound();
            series.MangaBakaId = mangaBakaId;
            var rematch = series.ArchivedAt is null && !series.SourceMatchPending;
            series.SourceMatchPending |= rematch;
            await SaveAsync(series, oldKey, SeriesMetadataField.None, SeriesMetadataField.None, ct);
            // History an earlier, deleted copy of this work left under its MangaBaka key, as an add would adopt it.
            await identity.AdoptOrphansAsync(series, ct);
            await changeLog.PublishAsync(ct);
            if (rematch)
                sourceMatchQueue.Enqueue(series.Id);
            else if (series.ArchivedAt is null && scopeFactory is not null &&
                     sourceMatchQueue.MatchInProgress(series.Id) is { IsCompleted: false } running) {
                // A run already going searches under the old title and clears the flag when it ends.
                _ = RematchAfterAsync(running, series.Id, scopeFactory, sourceMatchQueue);
            }
        }
        if (series.RootFolder is { } rootFolder)
            kavitaScans.QueuePush(Path.Combine(rootFolder.Path, series.FolderName), series.Id);
        return Ok(new MetadataStateDto(SeriesDto.LockedFieldNames(series.LockedFields), Refreshed: true));
    }

    private async Task SaveAsync(Series series, string oldKey, SeriesMetadataField set, SeriesMetadataField clear, CancellationToken ct) {
        SeriesMetadataLocks.LeaveToApply(db, series);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        await SeriesMetadataLocks.ApplyAsync(db, series, set, clear, ct);
        if (SeriesIdentity.For(series) != oldKey) await identity.RekeyAsync(series, oldKey, ct);
        await transaction.CommitAsync(ct);
    }

    internal static SeriesMetadataField? ParseFields(IReadOnlyList<string>? names, SeriesMetadataField allowed) {
        var fields = SeriesMetadataField.None;
        foreach (var name in names ?? []) {
            var field = Enum.GetValues<SeriesMetadataField>()
                .FirstOrDefault(f => f != SeriesMetadataField.None &&
                                     string.Equals(SeriesDto.MetadataFieldName(f), name, StringComparison.OrdinalIgnoreCase));
            if (field == SeriesMetadataField.None || (allowed & field) != field) return null;
            fields |= field;
        }
        return fields;
    }

    private static bool Has(SeriesMetadataField fields, SeriesMetadataField field) => (fields & field) == field;
    private static string? Validate(EditMetadataRequest request, SeriesMetadataField fields) {
        if (Has(fields, SeriesMetadataField.Title)) {
            var title = request.Title?.Trim();
            if (string.IsNullOrEmpty(title)) return "error.metadata.titleRequired";
            if (title.Length > MaxTitleLength) return "error.metadata.tooLong";
        }
        if (Has(fields, SeriesMetadataField.Overview) && request.Overview?.Trim().Length > MaxOverviewLength)
            return "error.metadata.tooLong";
        if (Has(fields, SeriesMetadataField.Status) && ParseStatus(request.Status) is null) return "error.metadata.invalidStatus";
        if ((Has(fields, SeriesMetadataField.TotalChapters) && request.TotalChapters is < 0 or > MaxCount) ||
            (Has(fields, SeriesMetadataField.TotalVolumes) && request.TotalVolumes is < 0 or > MaxCount))
            return "error.metadata.invalidCount";
        if (Has(fields, SeriesMetadataField.Genres)) {
            var genres = CleanGenres(request.Genres);
            if (genres.Count > MaxGenres || genres.Any(g => g.Length > MaxGenreLength)) return "error.metadata.tooLong";
        }
        if (Has(fields, SeriesMetadataField.Year) && request.Year is < MinYear or > MaxYear) return "error.metadata.invalidYear";
        if ((Has(fields, SeriesMetadataField.AuthorStory) && request.AuthorStory?.Trim().Length > MaxTitleLength) ||
            (Has(fields, SeriesMetadataField.AuthorArt) && request.AuthorArt?.Trim().Length > MaxTitleLength) ||
            (Has(fields, SeriesMetadataField.Publisher) && request.Publisher?.Trim().Length > MaxTitleLength))
            return "error.metadata.tooLong";
        if (Has(fields, SeriesMetadataField.AltTitles)) {
            var titles = CleanAltTitles(request.AltTitles);
            if (titles.Count > MaxAltTitles ||
                titles.Any(t => t.Title.Length > MaxTitleLength || t.Language?.Length > MaxLanguageLength))
                return "error.metadata.tooLong";
        }
        if (Has(fields, SeriesMetadataField.SortTitle)) {
            var sortTitle = request.SortTitle?.Trim();
            if (string.IsNullOrEmpty(sortTitle)) return "error.metadata.titleRequired";
            if (sortTitle.Length > MaxTitleLength) return "error.metadata.tooLong";
        }
        if (Has(fields, SeriesMetadataField.Type) && !string.IsNullOrWhiteSpace(request.Type) &&
            SeriesTypes.Normalize(request.Type) is null)
            return "error.metadata.unknownType";
        if (Has(fields, SeriesMetadataField.ContentRating) && CleanRating(request.ContentRating) is { } rating &&
            !ContentRating.IsValid(rating))
            return "error.users.invalidContentRating";
        return null;
    }

    private bool MayRate(string? current, string? requested) {
        var max = currentUser.MaxContentRating;
        return ContentRating.Permits(current, max) && ContentRating.Permits(CleanRating(requested), max);
    }

    private static void Apply(Series series, EditMetadataRequest request, SeriesMetadataField fields) {
        if (Has(fields, SeriesMetadataField.Title)) {
            var title = request.Title!.Trim();
            series.Title = title;
            if (!Has(fields, SeriesMetadataField.SortTitle) && !series.IsLocked(SeriesMetadataField.SortTitle))
                series.SortTitle = SeriesMetadataMapper.SortTitleFor(title);
        }
        if (Has(fields, SeriesMetadataField.SortTitle))
            series.SortTitle = SeriesMetadataMapper.SortTitleFromUser(request.SortTitle!);
        if (Has(fields, SeriesMetadataField.Overview))
            series.Overview = string.IsNullOrWhiteSpace(request.Overview) ? null : request.Overview.Trim();
        if (Has(fields, SeriesMetadataField.Status)) series.Status = ParseStatus(request.Status)!.Value;
        if (Has(fields, SeriesMetadataField.TotalChapters)) series.TotalChapters = request.TotalChapters;
        if (Has(fields, SeriesMetadataField.TotalVolumes)) series.TotalVolumes = request.TotalVolumes;
        if (Has(fields, SeriesMetadataField.Genres)) series.Genres = CleanGenres(request.Genres);
        if (Has(fields, SeriesMetadataField.Year)) series.Year = request.Year;
        if (Has(fields, SeriesMetadataField.AuthorStory)) series.AuthorStory = CleanText(request.AuthorStory);
        if (Has(fields, SeriesMetadataField.AuthorArt)) series.AuthorArt = CleanText(request.AuthorArt);
        if (Has(fields, SeriesMetadataField.Publisher)) series.Publisher = CleanText(request.Publisher);
        if (Has(fields, SeriesMetadataField.AltTitles)) series.AltTitles = CleanAltTitles(request.AltTitles);
        if (Has(fields, SeriesMetadataField.Type)) series.Type = SeriesTypes.Normalize(request.Type);
        if (Has(fields, SeriesMetadataField.ContentRating)) series.ContentRating = CleanRating(request.ContentRating);
    }

    private static string? CleanText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? CleanRating(string? value) => CleanText(value)?.ToLowerInvariant();
    private static List<LocalizedTitle> CleanAltTitles(IReadOnlyList<LocalizedTitleDto>? titles) =>
        (titles ?? [])
        .Select(t => new LocalizedTitle((t.Title ?? "").Trim(), CleanText(t.Language)?.ToLowerInvariant()))
        .Where(t => t.Title.Length > 0)
        .DistinctBy(t => (t.Title.ToLowerInvariant(), t.Language))
        .ToList();
    private static SeriesStatus? ParseStatus(string? value) =>
        Enum.GetValues<SeriesStatus>()
            .Where(s => string.Equals(s.ToString(), value, StringComparison.OrdinalIgnoreCase))
            .Select(s => (SeriesStatus?)s)
            .FirstOrDefault();
    private static List<string> CleanGenres(IReadOnlyList<string>? genres) =>
        (genres ?? []).Select(g => g.Trim()).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}

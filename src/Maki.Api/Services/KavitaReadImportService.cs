namespace Maki.Api.Services;

public class KavitaReadImportService(
    IServiceScopeFactory scopeFactory, SettingsService settings, KavitaClient kavita, ExternalReadSyncService externalReads,
    VolumeBoundaryService volumeBoundaries, KavitaUserResolver kavitaUser, ILogger<KavitaReadImportService> logger) {
    public record ImportResult(int SeriesMatched, int ChaptersMarked, int SeriesUnmatched, int SeriesFailed, IReadOnlyList<string> FailedTitles);
    private sealed class KavitaImportError(string key) : Exception {
        public string Key { get; } = key;
    }

    public sealed class ImportState {
        public bool Running { get; set; }
        public DateTime? FinishedAt { get; set; }
        public ImportResult? Result { get; set; }
        public string? ErrorKey { get; set; }
        public string? RawError { get; set; }
    }

    private readonly SemaphoreSlim _lock = new(1, 1);
    public ImportState State { get; } = new();
    public bool Start() {
        if (!_lock.Wait(0)) return false;
        State.Running = true;
        State.ErrorKey = null;
        State.RawError = null;
        State.Result = null;
        State.FinishedAt = null;
        _ = Task.Run(async () => {
            try { State.Result = await RunAsync(CancellationToken.None); } catch (KavitaImportError ke) {
                State.ErrorKey = ke.Key;
                logger.LogWarning(ke, "Kavita read-status import failed");
            } catch (Exception e) {
                State.RawError = e.Message;
                logger.LogWarning(e, "Kavita read-status import failed");
            } finally {
                State.Running = false;
                State.FinishedAt = DateTime.UtcNow;
                _lock.Release();
            }
        });
        return true;
    }

    private async Task<ImportResult> RunAsync(CancellationToken ct) {
        var url = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
            throw new KavitaImportError("error.reader.kavitaNotConfigured");
        // One import for one user, because Kavita is one account — see KavitaUserResolver. Attributing
        // the back catalogue to the wrong reader would be worse than not importing it, so this throws
        // rather than falling back to "whoever asked".
        var userId = await kavitaUser.ResolveAsync(ct) ?? throw new KavitaImportError("error.reader.kavitaNoBoundUser");
        var index = await BuildLibraryIndexAsync(userId, LogLevel.Information, ct);
        var kavitaSeries = await kavita.GetAllSeriesAsync(url, apiKey, ct);
        int matched = 0, marked = 0, unmatched = 0;
        var failedTitles = new List<string>();
        foreach (var series in kavitaSeries) {
            ct.ThrowIfCancellationRequested();
            var title = series.Name ?? "";
            if (!index.TryGetValue(ScrobbleMatching.NormalizeTitle(title), out var localSeriesId) &&
                (series.LocalizedName is null ||
                 !index.TryGetValue(ScrobbleMatching.NormalizeTitle(series.LocalizedName), out localSeriesId))) {
                unmatched++;
                continue;
            }
            List<KavitaProgress.KavitaVolumeDto> volumes;
            try { volumes = await kavita.GetVolumesAsync(url, apiKey, series.Id, ct); } catch (Exception e) {
                logger.LogWarning("Could not read Kavita progress for '{Title}': {Error}", title, e.Message);
                failedTitles.Add(title);
                continue;
            }
            var progress = KavitaProgress.Compute(volumes, await volumeBoundaries.ForSeriesAsync(userId, localSeriesId, ct));
            matched++;
            if (progress.IsEmpty) continue;
            marked += await externalReads.MarkAsync(userId, localSeriesId, progress, ct);
            using var scope = scopeFactory.CreateScope();
            var reading = scope.ServiceProvider.GetRequiredService<ReadingProgressService>();
            await reading.ImportSilentAsync(userId, localSeriesId, series.Id, title, progress.MaxChapter, progress.MaxVolume, ct);
        }
        logger.LogInformation(
            "Kavita read import: {Matched} series matched, {Marked} chapters marked read, {Unmatched} unmatched, {Failed} failed",
            matched, marked, unmatched, failedTitles.Count);
        return new ImportResult(matched, marked, unmatched, failedTitles.Count, failedTitles);
    }

    public record SeriesMarkResult(int SeriesId, int Marked);
    private static readonly TimeSpan UnmatchedFor = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<int, DateTime> _unmatched = new();
    internal bool IsKnownUnmatched(int kavitaSeriesId) =>
        _unmatched.TryGetValue(kavitaSeriesId, out var at) && DateTime.UtcNow - at < UnmatchedFor;
    public async Task<SeriesMarkResult?> MarkSeriesAsync(int userId, string url, string apiKey, int kavitaSeriesId, CancellationToken ct) {
        var localSeriesId = await AdoptedSeriesIdAsync(userId, kavitaSeriesId, ct);
        if (localSeriesId is null) {
            if (IsKnownUnmatched(kavitaSeriesId)) return null;
            var series = await kavita.GetSeriesAsync(url, apiKey, kavitaSeriesId, ct);
            if (series is null) {
                _unmatched[kavitaSeriesId] = DateTime.UtcNow;
                return null;
            }
            var index = await BuildLibraryIndexAsync(userId, LogLevel.Debug, ct);
            if (index.TryGetValue(ScrobbleMatching.NormalizeTitle(series.Name ?? ""), out var byName)) localSeriesId = byName;
            else if (series.LocalizedName is not null &&
                     index.TryGetValue(ScrobbleMatching.NormalizeTitle(series.LocalizedName), out var byLocalized))
                localSeriesId = byLocalized;
            else {
                _unmatched[kavitaSeriesId] = DateTime.UtcNow;
                return null;
            }
        }
        _unmatched.TryRemove(kavitaSeriesId, out _);
        var volumes = await kavita.GetVolumesAsync(url, apiKey, kavitaSeriesId, ct);
        var progress = KavitaProgress.Compute(volumes, await volumeBoundaries.ForSeriesAsync(userId, localSeriesId.Value, ct));
        var marked = await externalReads.MarkAsync(userId, localSeriesId.Value, progress, ct);
        return new SeriesMarkResult(localSeriesId.Value, marked);
    }

    private async Task<int?> AdoptedSeriesIdAsync(int userId, int kavitaSeriesId, CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return await db.ReadingStates.AsNoTracking()
            .Where(r => r.UserId == userId && r.KavitaSeriesId == kavitaSeriesId && r.SeriesId != null)
            .OrderByDescending(r => r.MaxChapter)
            .ThenByDescending(r => r.Id)
            .Select(r => r.SeriesId)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<Dictionary<string, int>> BuildLibraryIndexAsync(int userId, LogLevel collisionLevel, CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var allRootFolders = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.AllRootFolders).FirstOrDefaultAsync(ct);
        db.Scope.SetUser(userId, allRootFolders);
        var rows = await db.Series.AsNoTracking().Select(s => new { s.Id, s.Title, s.FolderName }).ToListAsync(ct);
        return LibraryNameIndex.Build(
                rows, r => r.Id, r => [r.Title, r.FolderName],
                key => logger.Log(collisionLevel, "More than one library series is named '{Name}'; none will match a Kavita series of that name", key))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Id);
    }
}

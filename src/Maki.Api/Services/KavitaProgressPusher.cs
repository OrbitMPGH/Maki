namespace Maki.Api.Services;

public class KavitaProgressPusher(
    IServiceScopeFactory scopeFactory, SettingsService settings, IUserSettingsStore userSettings, KavitaUserResolver kavitaUser,
    KavitaClient kavita, ILogger<KavitaProgressPusher> logger) {
    public virtual void QueuePush(int userId, int seriesId, decimal? chapterNumber) {
        if (chapterNumber is null) return;
        _ = Task.Run(async () => {
            try { await PushAsync(userId, seriesId, chapterNumber.Value, CancellationToken.None); } catch (Exception e) {
                logger.LogWarning("Kavita progress push-back failed for series {SeriesId}: {Error}", seriesId, e.Message);
            }
        });
    }

    async Task PushAsync(int userId, int seriesId, decimal chapterNumber, CancellationToken ct) {
        if (await kavitaUser.ResolveAsync(ct) != userId) return;
        if (await userSettings.GetAsync(userId, ReaderPushToKavita, ct) != "true") return;
        var url = await settings.GetAsync(KavitaUrl, ct);
        var apiKey = await settings.GetAsync(KavitaApiKey, ct);
        if (Blank(url) || Blank(apiKey)) return;
        int kavitaSeriesId;
        using (var scope = scopeFactory.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

            var matched = await db.ReadingStates.Where(r => r.UserId == userId && r.SeriesId == seriesId && r.KavitaSeriesId != null)
                .OrderByDescending(r => r.MaxChapter)
                .ThenByDescending(r => r.Id)
                .Select(r => r.KavitaSeriesId)
                .FirstOrDefaultAsync(ct);
            if (matched is not int id) {

                return;
            }
            kavitaSeriesId = id;
        }
        var volumes = await kavita.GetVolumesAsync(url, apiKey, kavitaSeriesId, ct);
        var target = volumes.SelectMany(v => (v.Chapters ?? []).Select(c => (Volume: v, Chapter: c)))
            .FirstOrDefault(x => x.Chapter.Id > 0 && x.Chapter.Number is { } n && Abs(n - (double)chapterNumber) < 0.001);
        if (target.Chapter is null || target.Chapter.Pages <= 0) {
            logger.LogDebug("No Kavita chapter {Number} for series {SeriesId}", chapterNumber, seriesId);
            return;
        }
        var libraryId = await kavita.GetSeriesLibraryIdAsync(url, apiKey, kavitaSeriesId, ct) ?? 0;
        await kavita.SaveReadingProgressAsync(url, apiKey, libraryId, kavitaSeriesId, target.Volume.Id, target.Chapter.Id, target.Chapter.Pages, ct);
        logger.LogInformation("Marked chapter {Number} read in Kavita for series {SeriesId}", chapterNumber, seriesId);
    }
}

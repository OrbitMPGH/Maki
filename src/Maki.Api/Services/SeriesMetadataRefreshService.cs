using Maki.Core.Entities;
using Maki.Core.Metadata;

namespace Maki.Api.Services;

public class SeriesMetadataRefreshService(IEnumerable<IMetadataProvider> metadataProviders, CoverService coverService,
    SeriesMetadataChangeLog? changeLog = null)
{
    public Task PublishChangesAsync(CancellationToken ct = default) =>
        changeLog?.PublishAsync(ct) ?? Task.CompletedTask;

    public async Task<bool> RefreshCoverAsync(Series series, CancellationToken ct = default)
    {
        if (series.MangaBakaId is null || series.IsLocked(SeriesMetadataField.Cover)) return false;

        var metadata = await metadataProviders.First().GetAsync(series.MangaBakaId.Value.ToString(), ct);
        if (metadata?.CoverUrl is null) return false;

        var coverPath = await coverService.DownloadCoverAsync(series.Id, metadata.CoverUrl, ct);
        if (coverPath is null) return false;

        series.CoverPath = coverPath;
        await coverService.WriteLibraryCoverAsync(series, ct);
        series.LastMetadataRefresh = DateTime.UtcNow;
        return true;
    }

    public readonly record struct RefreshResult(bool Refreshed, bool CoverReplaced);

    public Task<bool> RefreshAsync(Series series, bool includeCover, CancellationToken ct = default) =>
        RefreshAsync(series, includeCover, SeriesMetadataField.None, ct);

    public async Task<bool> RefreshAsync(
        Series series, bool includeCover, SeriesMetadataField restore, CancellationToken ct = default) =>
        (await RefreshWithResultAsync(series, includeCover, restore, ct)).Refreshed;

    public async Task<RefreshResult> RefreshWithResultAsync(
        Series series, bool includeCover, SeriesMetadataField restore, CancellationToken ct = default)
    {
        var metadata = await LookupAsync(series, ct);
        return metadata is null
            ? new RefreshResult(false, false)
            : await ApplyAsync(series, metadata, includeCover, restore, ct);
    }

    public async Task<SeriesMetadata?> LookupAsync(Series series, CancellationToken ct = default) =>
        series.MangaBakaId is null
            ? null
            : await metadataProviders.First().GetAsync(series.MangaBakaId.Value.ToString(), ct);

    public async Task<RefreshResult> ApplyAsync(
        Series series, SeriesMetadata metadata, bool includeCover, SeriesMetadataField restore,
        CancellationToken ct = default, Func<Task>? reloadSeries = null)
    {
        bool Open(SeriesMetadataField field) => !series.IsLocked(field);
        bool Restoring(SeriesMetadataField field) => (restore & field) == field;

        string? coverPath = null;
        var stamp = default(DateTime);
        if (includeCover && Open(SeriesMetadataField.Cover) && metadata.CoverUrl != null)
        {
            stamp = File.GetLastWriteTimeUtc(coverService.CoverPathFor(series.Id));
            coverPath = await coverService.DownloadCoverAsync(series.Id, metadata.CoverUrl, ct);
        }

        if (reloadSeries is not null) await reloadSeries();

        var before = SeriesMetadataChangeLog.Snapshot.Of(series);

        if (Open(SeriesMetadataField.Status)) series.Status = metadata.Status;

        // Not ??-coalesced: a provider that stops reporting a type should clear it rather than
        // pin a reading profile onto a series it no longer classifies.
        if (Open(SeriesMetadataField.Type)) series.Type = metadata.Type;

        if (Open(SeriesMetadataField.Overview))
        {
            series.Overview = Restoring(SeriesMetadataField.Overview)
                ? metadata.Description
                : metadata.Description ?? series.Overview;
        }

        if (Open(SeriesMetadataField.Genres)) series.Genres = [.. metadata.Genres];

        series.Tags = [.. metadata.Tags];
        if (Open(SeriesMetadataField.ContentRating))
        {
            series.ContentRating = Restoring(SeriesMetadataField.ContentRating)
                ? metadata.ContentRating
                : metadata.ContentRating ?? series.ContentRating;
        }

        if (Open(SeriesMetadataField.AltTitles)) series.AltTitles = [.. metadata.AltTitles];

        if (Open(SeriesMetadataField.Year))
            series.Year = Restoring(SeriesMetadataField.Year) ? metadata.Year : metadata.Year ?? series.Year;

        if (Open(SeriesMetadataField.TotalChapters))
        {
            series.TotalChapters = Restoring(SeriesMetadataField.TotalChapters)
                ? metadata.TotalChapters
                : metadata.TotalChapters ?? series.TotalChapters;
        }

        if (Open(SeriesMetadataField.TotalVolumes))
        {
            series.TotalVolumes = Restoring(SeriesMetadataField.TotalVolumes)
                ? metadata.TotalVolumes
                : metadata.TotalVolumes ?? series.TotalVolumes;
        }

        if (Open(SeriesMetadataField.AuthorStory))
        {
            series.AuthorStory = Restoring(SeriesMetadataField.AuthorStory)
                ? metadata.AuthorStory
                : metadata.AuthorStory ?? series.AuthorStory;
        }

        if (Open(SeriesMetadataField.AuthorArt))
        {
            series.AuthorArt = Restoring(SeriesMetadataField.AuthorArt)
                ? metadata.AuthorArt
                : metadata.AuthorArt ?? series.AuthorArt;
        }

        if (Open(SeriesMetadataField.Publisher))
        {
            series.Publisher = Restoring(SeriesMetadataField.Publisher)
                ? metadata.Publisher
                : metadata.Publisher ?? series.Publisher;
        }

        series.HasAnime = metadata.HasAnime;

        series.AnimeName = metadata.AnimeName ?? series.AnimeName;
        series.AnimeStart = metadata.AnimeStart ?? series.AnimeStart;
        series.AnimeEnd = metadata.AnimeEnd ?? series.AnimeEnd;
        series.MalId = metadata.MalId ?? series.MalId;
        series.AniListId = metadata.AniListId ?? series.AniListId;
        series.KitsuId = metadata.KitsuId ?? series.KitsuId;
        series.MangaBakaId = metadata.MangaBakaId ?? series.MangaBakaId;
        series.MangaUpdatesId = metadata.MangaUpdatesId ?? series.MangaUpdatesId;
        series.LastMetadataRefresh = DateTime.UtcNow;
        if (Open(SeriesMetadataField.Title)) series.Title = metadata.Title;

        if (Open(SeriesMetadataField.SortTitle) && (Open(SeriesMetadataField.Title) || Restoring(SeriesMetadataField.SortTitle)))
            series.SortTitle = SeriesMetadataMapper.SortTitleFor(series.Title);

        series.OriginalTitle = metadata.OriginalTitle ?? series.OriginalTitle;
        changeLog?.RecordRefresh(series, before);

        var coverReplaced = false;
        if (coverPath != null && Open(SeriesMetadataField.Cover))
        {
            series.CoverPath = coverPath;
            await coverService.WriteLibraryCoverAsync(series, ct);
            coverReplaced = true;
            if (File.GetLastWriteTimeUtc(coverPath) != stamp)
                changeLog?.RecordReplaced(series, SeriesMetadataField.Cover, null, MetadataChangeSource.Refresh);
        }

        return new RefreshResult(true, coverReplaced);
    }
}

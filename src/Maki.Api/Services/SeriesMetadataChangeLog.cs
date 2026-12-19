using System.Globalization;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Metadata;
using Maki.Core.Notifications;
using Maki.Data;

namespace Maki.Api.Services;

public class SeriesMetadataChangeLog(MakiDbContext db, InboxService inbox, NotificationService notifications,
    IUserLocaleResolver locales, ILocalizer localizer, TimeProvider time, ILogger<SeriesMetadataChangeLog> logger)
{
    private readonly List<StatusChange> _pending = [];

    private sealed record StatusChange(int SeriesId, int RootFolderId, string Title, SeriesStatus From, SeriesStatus To);

    public readonly record struct Snapshot(
        string Title, SeriesStatus Status, int? TotalChapters, int? TotalVolumes, string? Overview, string Genres,
        int? Year = null, string? AuthorStory = null, string? AuthorArt = null, string? Publisher = null,
        string? SortTitle = null, string? Type = null, string? ContentRating = null,
        IReadOnlyList<LocalizedTitle>? AltTitles = null)
    {
        public static Snapshot Of(Series series) =>
            new(series.Title, series.Status, series.TotalChapters, series.TotalVolumes, series.Overview,
                string.Join(", ", series.Genres), series.Year, series.AuthorStory, series.AuthorArt,
                series.Publisher, series.SortTitle, series.Type, series.ContentRating, series.AltTitles);
    }

    public void RecordRefresh(Series series, Snapshot before)
    {
        Record(series, SeriesMetadataField.Title, before.Title, series.Title, MetadataChangeSource.Refresh);
        RecordStatus(series, before.Status, series.Status, MetadataChangeSource.Refresh);
        Record(series, SeriesMetadataField.TotalChapters, Text(before.TotalChapters), Text(series.TotalChapters), MetadataChangeSource.Refresh);
        Record(series, SeriesMetadataField.TotalVolumes, Text(before.TotalVolumes), Text(series.TotalVolumes), MetadataChangeSource.Refresh);
        Record(series, SeriesMetadataField.Genres, before.Genres, string.Join(", ", series.Genres), MetadataChangeSource.Refresh);
        RecordDetails(series, before, MetadataChangeSource.Refresh);
        if (!string.Equals(before.Overview, series.Overview, StringComparison.Ordinal))
            RecordReplaced(series, SeriesMetadataField.Overview, null, MetadataChangeSource.Refresh);

        if (!SameTitles(before.AltTitles, series.AltTitles))
            RecordReplaced(series, SeriesMetadataField.AltTitles, null, MetadataChangeSource.Refresh);
    }

    public void RecordDetails(Series series, Snapshot before, MetadataChangeSource source, int? userId = null)
    {
        Record(series, SeriesMetadataField.Year, Text(before.Year), Text(series.Year), source, userId);
        Record(series, SeriesMetadataField.AuthorStory, before.AuthorStory, series.AuthorStory, source, userId);
        Record(series, SeriesMetadataField.AuthorArt, before.AuthorArt, series.AuthorArt, source, userId);
        Record(series, SeriesMetadataField.Publisher, before.Publisher, series.Publisher, source, userId);
        var derived = before.SortTitle == SeriesMetadataMapper.SortTitleFor(before.Title) &&
                      series.SortTitle == SeriesMetadataMapper.SortTitleFor(series.Title);
        if (!derived)
            Record(series, SeriesMetadataField.SortTitle, before.SortTitle, series.SortTitle, source, userId);

        Record(series, SeriesMetadataField.Type, before.Type, series.Type, source, userId);
        Record(series, SeriesMetadataField.ContentRating, before.ContentRating, series.ContentRating, source, userId);
    }

    public static bool SameTitles(IReadOnlyList<LocalizedTitle>? a, IReadOnlyList<LocalizedTitle>? b) =>
        (a ?? []).SequenceEqual(b ?? []);

    public void RecordStatus(Series series, SeriesStatus from, SeriesStatus to, MetadataChangeSource source, int? userId = null)
    {
        if (from == to) return;

        Record(series, SeriesMetadataField.Status, from.ToString(), to.ToString(), source, userId);
        if (from != SeriesStatus.Unknown && to != SeriesStatus.Unknown)
            _pending.Add(new StatusChange(series.Id, series.RootFolderId, series.Title, from, to));
    }

    public void Record(
        Series series, SeriesMetadataField field, string? from, string? to,
        MetadataChangeSource source, int? userId = null)
    {
        if (!string.Equals(from, to, StringComparison.Ordinal)) Add(series, field, from, to, source, userId);
    }

    public void RecordReplaced(
        Series series, SeriesMetadataField field, int? userId, MetadataChangeSource source = MetadataChangeSource.User) =>
        Add(series, field, null, null, source, userId);

    private void Add(
        Series series, SeriesMetadataField field, string? from, string? to,
        MetadataChangeSource source, int? userId)
    {
        db.SeriesMetadataChanges.Add(new SeriesMetadataChange
        {
            SeriesId = series.Id,
            Field = field,
            OldValue = from,
            NewValue = to,
            Source = source,
            UserId = source == MetadataChangeSource.User ? userId : null,
            ChangedAtUtc = time.GetUtcNow().UtcDateTime,
        });
    }

    public static string? Text(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    public async Task PublishAsync(CancellationToken ct = default)
    {
        if (_pending.Count == 0) return;

        var changes = _pending.ToList();
        _pending.Clear();

        string? locale = null;
        foreach (var change in changes)
        {
            var from = StatusKey(change.From);
            var to = StatusKey(change.To);

            // {series} is filled at read time from SeriesId, so each reader sees their own display title.
            inbox.Raise(InboxEventType.SeriesStatusChanged, new InboxMessage(
                    Key: "inbox.series.statusChanged",
                    Params: InboxMessage.Args(new { from, to }),
                    SeriesId: change.SeriesId,
                    Url: $"/series/{change.SeriesId}"),
                InboxAudience.SeriesTrackers(change.SeriesId, change.RootFolderId));

            try
            {
                locale ??= await locales.DefaultAsync(ct);
                notifications.Dispatch(NotificationEventType.SeriesStatusChanged, new NotificationMessage(
                    NotificationEventType.SeriesStatusChanged,
                    Title: localizer.GetFor(locale, "notify.series.statusChanged.title"),
                    Body: localizer.GetFor(locale, "notify.series.statusChanged.body", new { series = change.Title, from, to }),
                    SeriesTitle: change.Title,
                    SeriesId: change.SeriesId,
                    Url: $"/series/{change.SeriesId}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not send the status change notification for series {SeriesId}", change.SeriesId);
            }
        }
    }

    internal static string StatusKey(SeriesStatus status) => status.ToString().ToLowerInvariant();
}

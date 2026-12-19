using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Metadata;
using Maki.Core.Notifications;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum SeriesRequestSubmitError { MetadataNotFound, SeriesAlreadyExists, AlreadyPending, ContentRatingTooHigh }

public record SeriesRequestSubmitResult(
    SeriesRequest? Request, SeriesRequestSubmitError? Error, int? ExistingSeriesId = null);

public class SeriesRequestSubmitter(MakiDbContext db, IEnumerable<IMetadataProvider> metadataProviders,
    EventBroadcaster events, InboxService inbox, NotificationService notifications, IUserLocaleResolver locales,
    IMessageCatalog catalog, ILogger<SeriesRequestSubmitter> logger)
{
    public async Task<SeriesRequestSubmitResult?> FillNewSeriesAsync(
        SeriesRequest request, string metadataProviderId, CancellationToken ct, string? maxContentRating = null)
    {
        var metadata = await metadataProviders.First().GetAsync(metadataProviderId, ct);
        if (metadata is null) return new(null, SeriesRequestSubmitError.MetadataNotFound);

        if (maxContentRating is not null && !ContentRating.Permits(metadata.ContentRating, maxContentRating))
            return new(null, SeriesRequestSubmitError.ContentRatingTooHigh);

        if (metadata.MangaBakaId is int mangaBakaId)
        {
            // IgnoreQueryFilters: the library is shared, and "already there" is true regardless of
            // whether this user has been granted its root folder.
            var existing = await db.Series
                .IgnoreQueryFilters().Where(s => s.MangaBakaId == mangaBakaId).Select(s => (int?)s.Id)
                .FirstOrDefaultAsync(ct);

            if (existing is not null) return new(null, SeriesRequestSubmitError.SeriesAlreadyExists, existing);
        }

        request.MetadataProviderId = metadataProviderId;
        request.Title = metadata.Title;
        request.CoverUrl = metadata.CoverUrl;
        request.Year = metadata.Year;
        return null;
    }

    public async Task<SeriesRequestSubmitResult> SubmitAsync(
        SeriesRequest request, string userName, CancellationToken ct)
    {
        // A second identical pending (or in-flight) request is noise in the admin queue, not a
        // stronger signal.
        var duplicate = await db.SeriesRequests.AnyAsync(r =>
            (r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing) &&
            r.Kind == request.Kind &&
            r.MetadataProviderId == request.MetadataProviderId &&
            r.SeriesId == request.SeriesId &&
            r.ChapterStart == request.ChapterStart &&
            r.ChapterEnd == request.ChapterEnd, ct);

        if (duplicate) return new(null, SeriesRequestSubmitError.AlreadyPending);

        db.SeriesRequests.Add(request);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            db.Entry(request).State = EntityState.Detached;
            return new(null, SeriesRequestSubmitError.AlreadyPending);
        }

        logger.LogInformation("{User} requested {Kind} '{Title}'", userName, request.Kind, request.Title);

        await events.SeriesRequested(request.Id, request.Title, userName);
        inbox.Raise(InboxEventType.RequestSubmitted, new InboxMessage(
                Key: "inbox.request.submitted",
                Params: InboxMessage.Args(new { user = userName, title = request.Title }),
                Url: "/requests"),
            InboxAudience.Admins);

        var locale = await locales.DefaultAsync(ct);
        notifications.Dispatch(NotificationEventType.RequestSubmitted, new NotificationMessage(
            NotificationEventType.RequestSubmitted,
            Title: catalog.GetFor(locale, "notify.request.submitted.title"),
            Body: catalog.GetFor(locale, "notify.request.submitted.body", new
            {
                user = userName,
                series = request.Title,
                range = RangeKind(request.ChapterStart, request.ChapterEnd),
                start = ChapterLabel(request.ChapterStart),
                end = ChapterLabel(request.ChapterEnd),
            }),
            SeriesTitle: request.Title,
            SeriesId: request.SeriesId,
            Url: "/requests"));

        return new(request, null);
    }

    private static string RangeKind(decimal? start, decimal? end) => (start, end) switch
    {
        (null, null) => "all",
        (not null, null) => "from",
        (null, not null) => "upTo",
        _ => "between",
    };

    private static string ChapterLabel(decimal? number) =>
        number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
}

using System.Data;
using System.Globalization;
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

public enum SeriesRequestSubmitError
{
    MetadataNotFound,
    SeriesAlreadyExists,
    AlreadyPending,
    ContentRatingTooHigh,
}

/// <param name="Joined">Somebody had asked for this already: <paramref name="Request"/> is theirs, with this person added.</param>
public record SeriesRequestSubmitResult(
    SeriesRequest? Request, SeriesRequestSubmitError? Error, int? ExistingSeriesId = null, bool Joined = false);

/// <summary>
/// Files a <see cref="SeriesRequest"/> and tells the admins about it. Shared by
/// <c>SeriesRequestsController.Create</c> and the import list run, which files new-series requests
/// on behalf of a user who cannot add series themselves.
/// </summary>
public class SeriesRequestSubmitter(
    MakiDbContext db,
    IEnumerable<IMetadataProvider> metadataProviders,
    EventBroadcaster events,
    InboxService inbox,
    NotificationService notifications,
    IUserLocaleResolver locales,
    IMessageCatalog catalog,
    ILogger<SeriesRequestSubmitter> logger)
{
    /// <summary>
    /// Fills the display snapshot of a <see cref="SeriesRequestKind.NewSeries"/> request from the
    /// provider. Resolved from the provider rather than taken from the caller: the admin reviewing it
    /// has to see the title that provider id actually resolves to.
    /// </summary>
    public async Task<SeriesRequestSubmitResult?> FillNewSeriesAsync(
        SeriesRequest request, string metadataProviderId, CancellationToken ct, string? maxContentRating = null)
    {
        var metadata = await metadataProviders.First().GetAsync(metadataProviderId, ct);
        if (metadata is null)
        {
            return new(null, SeriesRequestSubmitError.MetadataNotFound);
        }

        if (maxContentRating is not null && !ContentRating.Permits(metadata.ContentRating, maxContentRating))
        {
            return new(null, SeriesRequestSubmitError.ContentRatingTooHigh);
        }

        if (metadata.MangaBakaId is int mangaBakaId)
        {
            if (await ExistingSeriesAsync(mangaBakaId, ct) is { } existing)
            {
                return new(null, SeriesRequestSubmitError.SeriesAlreadyExists, existing);
            }
        }

        request.MetadataProviderId = metadataProviderId;
        request.Title = metadata.Title;
        request.CoverUrl = metadata.CoverUrl;
        request.Year = metadata.Year;
        return null;
    }

    // IgnoreQueryFilters: the library is shared, and "already there" is true regardless of whether this
    // user has been granted its root folder.
    private Task<int?> ExistingSeriesAsync(long mangaBakaId, CancellationToken ct) => db.Series
        .IgnoreQueryFilters()
        .Where(s => s.MangaBakaId == mangaBakaId)
        .Select(s => (int?)s.Id)
        .FirstOrDefaultAsync(ct);

    /// <summary>
    /// As <see cref="SubmitAsync"/>, except that a request for the same thing by somebody else gets this
    /// person added to it instead of a second row beside it.
    /// <para>
    /// The transaction takes SQLite's write lock before the first read, so two people who ask at once end
    /// up on one request, and nobody joins one that was answered or taken back in the meantime.
    /// </para>
    /// </summary>
    public async Task<SeriesRequestSubmitResult> SubmitOrJoinAsync(
        SeriesRequest request, string userName, CancellationToken ct)
    {
        SeriesRequest? theirs;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            // Pending before one that is being approved, then the oldest: there can be doubles from
            // before people could join.
            var open = await Identical(db.SeriesRequests.IgnoreQueryFilters().AsNoTracking(), request)
                .OrderBy(r => r.Status == SeriesRequestStatus.Pending ? 0 : 1).ThenBy(r => r.Id)
                .Select(r => new { Request = r, Mine = r.People.Any(p => p.UserId == request.UserId) })
                .ToListAsync(ct);
            if (open.Any(r => r.Mine))
            {
                return new(null, SeriesRequestSubmitError.AlreadyPending);
            }

            theirs = open.FirstOrDefault()?.Request;
            if (theirs is null)
            {
                // Approved since the caller looked: a new request would wait for something that is here.
                if (request.Kind == SeriesRequestKind.NewSeries &&
                    long.TryParse(request.MetadataProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                    await ExistingSeriesAsync(id, ct) is { } existing)
                {
                    return new(null, SeriesRequestSubmitError.SeriesAlreadyExists, existing);
                }

                db.SeriesRequests.Add(request);
            }
            else
            {
                db.SeriesRequestPeople.Add(new SeriesRequestPerson
                {
                    RequestId = theirs.Id, UserId = request.UserId, Note = request.Note, Created = request.Created,
                });
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        if (theirs is null)
        {
            await AnnounceAsync(request, userName, ct);
            return new(request, null);
        }

        // No message to the admins: they have one about this request, and it is still waiting.
        logger.LogInformation("{User} joined the request for '{Title}'", userName, theirs.Title);
        await SeriesRequestPeople.TellAsync(db, events, theirs.Id, logger);
        return new(theirs, null, Joined: true);
    }

    /// <summary>The open requests for exactly what <paramref name="wanted"/> asks for.</summary>
    private static IQueryable<SeriesRequest> Identical(IQueryable<SeriesRequest> requests, SeriesRequest wanted) =>
        requests.Where(r =>
            (r.Status == SeriesRequestStatus.Pending || r.Status == SeriesRequestStatus.Processing) &&
            r.Kind == wanted.Kind &&
            r.MetadataProviderId == wanted.MetadataProviderId &&
            r.SeriesId == wanted.SeriesId &&
            r.ChapterStart == wanted.ChapterStart &&
            r.ChapterEnd == wanted.ChapterEnd);

    /// <summary>
    /// Saves a filled request unless an identical one is already pending. "Already pending" is read
    /// through the context's query filter, as the controller always did: the requests somebody is on, or
    /// every user's for an admin or a background scope.
    /// <para>
    /// The upfront check narrows the common case, but two submits landing at the same instant can
    /// both pass it before either has saved. The partial unique index on the identity columns
    /// (<c>SeriesRequestPendingUnique</c> migration) is what actually stops the second row, and a
    /// violation here is read back as the same <see cref="SeriesRequestSubmitError.AlreadyPending"/>.
    /// </para>
    /// <para>
    /// The index only covers <see cref="SeriesRequestStatus.Pending"/> rows, so this check also
    /// treats a <see cref="SeriesRequestStatus.Processing"/> one as already pending: a request an
    /// admin is mid-approval on is exactly as much "already asked for" as a plain pending one, and
    /// the index has no way to stop a fresh submit while it's claimed.
    /// </para>
    /// </summary>
    public async Task<SeriesRequestSubmitResult> SubmitAsync(
        SeriesRequest request, string userName, CancellationToken ct)
    {
        // A second identical pending (or in-flight) request is noise in the admin queue, not a
        // stronger signal.
        if (await Identical(db.SeriesRequests, request).AnyAsync(ct))
        {
            return new(null, SeriesRequestSubmitError.AlreadyPending);
        }

        db.SeriesRequests.Add(request);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            foreach (var person in request.People.ToList())
            {
                db.Entry(person).State = EntityState.Detached;
            }

            db.Entry(request).State = EntityState.Detached;
            return new(null, SeriesRequestSubmitError.AlreadyPending);
        }

        await AnnounceAsync(request, userName, ct);
        return new(request, null);
    }

    private async Task AnnounceAsync(SeriesRequest request, string userName, CancellationToken ct)
    {
        logger.LogInformation("{User} requested {Kind} '{Title}'", userName, request.Kind, request.Title);

        await events.SeriesRequested(request.Id, request.Title, userName);
        inbox.Raise(InboxEventType.RequestSubmitted, new InboxMessage(
                Key: "inbox.request.submitted",
                Params: InboxMessage.Args(new { user = userName, title = request.Title }),
                Url: Controllers.SeriesRequestsController.PageOf(request.Id)),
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
    }

    /// <summary>Which shape a chapter range takes, as a select key for <c>notify.request.submitted.body</c>.</summary>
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

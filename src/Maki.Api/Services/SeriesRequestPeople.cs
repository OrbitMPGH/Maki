using Maki.Api.Hubs;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Taking people off requests, on the rule in <see cref="SeriesRequest.Leave"/>, and telling the ones on
/// it that something changed.
/// </summary>
public static class SeriesRequestPeople
{
    /// <summary>
    /// Takes the person off the request, which goes when nobody else is on it. Someone who would become
    /// the first person while already waiting on the same thing in a request of their own is taken off
    /// too: two identical pending requests of one person are refused by the database.
    /// </summary>
    public static async Task LeaveAsync(MakiDbContext db, SeriesRequest request, int userId, CancellationToken ct)
    {
        while (true)
        {
            var first = request.UserId;
            if (!request.Leave(userId))
            {
                db.SeriesRequests.Remove(request);
                break;
            }

            if (request.UserId == first || request.Status != SeriesRequestStatus.Pending ||
                !await db.SeriesRequests.IgnoreQueryFilters().AnyAsync(r =>
                    r.Id != request.Id && r.UserId == request.UserId && r.Status == SeriesRequestStatus.Pending &&
                    r.Kind == request.Kind && r.MetadataProviderId == request.MetadataProviderId &&
                    r.SeriesId == request.SeriesId && r.ChapterStart == request.ChapterStart &&
                    r.ChapterEnd == request.ChapterEnd, ct))
            {
                break;
            }

            userId = request.UserId;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Has the open pages of everybody on the request, and of the admins, read it again. What changed is
    /// saved by now, so a push that fails must not turn it into an error.
    /// </summary>
    /// <param name="people">Who to tell when it is no longer those on it now: a request that was deleted.</param>
    public static async Task TellAsync(
        MakiDbContext db, EventBroadcaster events, int requestId, ILogger logger, IReadOnlyList<int>? people = null)
    {
        try
        {
            people ??= await db.SeriesRequestPeople.IgnoreQueryFilters()
                .Where(p => p.RequestId == requestId)
                .Select(p => p.UserId)
                .ToListAsync(CancellationToken.None);
            await events.RequestChanged(requestId, people);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not push the change of request {Id}", requestId);
        }
    }

    /// <summary>
    /// Before an account is deleted: requests others are on as well pass to them. The rest go with the account.
    /// </summary>
    public static async Task ForgetAsync(MakiDbContext db, int userId, CancellationToken ct)
    {
        var shared = await db.SeriesRequests.IgnoreQueryFilters()
            .Include(r => r.People)
            .Where(r => r.UserId == userId && r.People.Any(p => p.UserId != userId))
            .ToListAsync(ct);
        foreach (var request in shared)
        {
            await LeaveAsync(db, request, userId, ct);
        }
    }
}

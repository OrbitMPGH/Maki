using System.Collections.Concurrent;
using System.Security.Claims;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Hubs;

/// <summary>
/// Pushes queue progress and import events to the UI.
/// <para>
/// Authenticated by the session cookie, which the WebSocket handshake carries because it is
/// same-origin — the connection used to append the instance API key as a query parameter instead,
/// putting a credential into every proxy access log on the way past.
/// </para>
/// <para>
/// Each connection joins a group for its user and, for admins, the admin group. That is what lets
/// <see cref="EventBroadcaster"/> address an audience instead of shouting at
/// <c>Clients.All</c>, which in a multi-user instance would tell every reader what every other
/// reader is downloading.
/// </para>
/// </summary>
[Authorize]
public class EventsHub(MakiDbContext db) : Hub
{
    public const string AdminGroup = "admins";

    public static string UserGroup(int userId) => $"user-{userId}";

    /// <summary>
    /// Live connections by id. Static because a hub instance lives for one call, and it is what lets
    /// <see cref="DisconnectUserAsync"/> reach a connection from outside the hub. One process, one
    /// registry: there is no scale-out backplane here to keep in step with.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (int UserId, HubCallerContext Context)> Connections = new();

    /// <summary>
    /// Drops a user's connections after their account changed under them. Group membership is fixed
    /// when a connection opens, so a demoted admin would otherwise keep receiving admin events until
    /// they reloaded. The client reconnects on its own and joins the groups that are right now, or
    /// is refused by <c>CurrentUserMiddleware</c> if the account is disabled or gone.
    /// </summary>
    public static async Task DisconnectUserAsync(IHubContext<EventsHub> hub, int userId)
    {
        foreach (var (connectionId, entry) in Connections.Where(c => c.Value.UserId == userId).ToList())
        {
            // Out of the admin group first, so nothing further reaches it while the abort lands.
            await hub.Groups.RemoveFromGroupAsync(connectionId, AdminGroup);
            entry.Context.Abort();
            Connections.TryRemove(connectionId, out _);
        }
    }

    public override async Task OnConnectedAsync()
    {
        if (int.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            Connections[Context.ConnectionId] = (userId, Context);
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));

            // Read from the database rather than from a claim on the principal: a claim is baked at
            // sign-in, so an account promoted to admin an hour ago would still be in the wrong group.
            // Group membership is fixed for the life of the connection; DisconnectUserAsync is what
            // ends a connection whose account has since changed.
            var isAdmin = await db.Users
                .Where(u => u.Id == userId)
                .Select(u => (u.Permissions & MakiPermission.Admin) != 0)
                .FirstOrDefaultAsync();

            if (isAdmin)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, AdminGroup);
            }
        }

        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        Connections.TryRemove(Context.ConnectionId, out _);
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary>
/// Fans events out to the audience that should see them.
/// <para>
/// Instance-wide machinery — the download queue, library imports, update availability — goes to
/// admins only; a chapter import goes to the readers who hold that series' root folder.
/// Nothing here is a security boundary for library <em>data</em> (an event carries an id and a
/// status, not content), but a household instance where every member sees every download notification
/// is a privacy problem regardless.
/// </para>
/// </summary>
public class EventBroadcaster(IHubContext<EventsHub> hubContext, IServiceScopeFactory scopeFactory)
{
    public Task QueueUpdated(object queueItem) =>
        hubContext.Clients.Group(EventsHub.AdminGroup).SendAsync("queueUpdated", queueItem);

    /// <summary>
    /// The dispatch order of a series' queued rows changed without a row's own state changing. Carries
    /// only the series id: clients refetch the queue, which is already filtered per viewer.
    /// </summary>
    public virtual Task QueueReordered(int seriesId) =>
        hubContext.Clients.Group(EventsHub.AdminGroup).SendAsync("queueReordered", new { seriesId });

    /// <summary>
    /// The download pause changed, by a person or because a resume time passed. Goes to everyone
    /// who may pause and resume (<see cref="MakiPermission.ManageDownloadQueue"/>), not just admins,
    /// so their pause controls do not wait for the poll. Rare enough to resolve the audience each time.
    /// It carries nothing: the state names series and root folders each manager may or may not see,
    /// so every client refetches <c>GET queue/pause</c> under its own scope.
    /// </summary>
    public async Task QueuePauseChanged()
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var users = await db.Users
            .Where(u => !u.Disabled && !u.PendingSetup)
            .Select(u => new { u.Id, u.Permissions })
            .ToListAsync();
        var groups = users
            .Where(u => u.Permissions.Grants(MakiPermission.ManageDownloadQueue))
            .Select(u => EventsHub.UserGroup(u.Id))
            .ToList();
        if (groups.Count == 0)
        {
            return;
        }

        await hubContext.Clients.Groups(groups).SendAsync("queuePauseChanged", new { });
    }

    /// <summary>
    /// A chapter finished importing. Unlike the rest of this class the audience is not "admins" —
    /// a reader with a grant on the folder genuinely wants to know their series just gained a
    /// chapter — so it is resolved from the grants each time.
    /// <para>
    /// The caller passes the root folder rather than letting this look it up, because the lookup
    /// would go through the <c>Series</c> query filter and this runs on a download worker whose
    /// scope is unrestricted only by convention. Taking the id as a parameter removes the question.
    /// </para>
    /// </summary>
    public virtual async Task ChapterImported(int seriesId, int chapterId, int rootFolderId)
    {
        var groups = await AudienceForAsync(rootFolderId);
        if (groups.Count == 0)
        {
            return;
        }

        await hubContext.Clients.Groups(groups).SendAsync("chapterImported", new { seriesId, chapterId });
    }

    /// <summary>
    /// A shared note on a chapter was added, changed or removed. The payload names the chapter and
    /// nothing else, no author, visibility or text: clients refetch through the filtered notes
    /// endpoints, so the broadcast cannot leak what was written or by whom.
    /// </summary>
    public virtual async Task ChapterNotesChanged(int seriesId, int chapterId, int rootFolderId)
    {
        var groups = await AudienceForAsync(rootFolderId);
        if (groups.Count == 0)
        {
            return;
        }

        await hubContext.Clients.Groups(groups).SendAsync("chapterNotesChanged", new { seriesId, chapterId });
    }

    /// <summary>
    /// The user groups allowed to see anything in <paramref name="rootFolderId"/>. Opens its own
    /// scope because this class is a singleton and the callers are background workers with no
    /// request scope of their own.
    /// </summary>
    private async Task<IReadOnlyList<string>> AudienceForAsync(int rootFolderId)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        var ids = await db.Users
            .Where(u => !u.Disabled && !u.PendingSetup &&
                        (u.AllRootFolders ||
                         db.UserRootFolders.Any(g => g.UserId == u.Id && g.RootFolderId == rootFolderId)))
            .Select(u => u.Id)
            .ToListAsync();

        return ids.Select(EventsHub.UserGroup).ToList();
    }

    /// <summary>
    /// Background auto source matching finished for a series. Same audience as
    /// <see cref="ChapterImported"/> and for the same reason: whoever can see the series is who is
    /// staring at its Sources card waiting for the spinner to go away.
    /// </summary>
    /// <param name="failedSources">Names of the sources whose search failed, so the card can say so rather than "no match".</param>
    public async Task SourceMatchFinished(
        int seriesId, int rootFolderId, int mappedCount, IReadOnlyList<string>? failedSources = null)
    {
        var groups = await AudienceForAsync(rootFolderId);
        if (groups.Count == 0)
        {
            return;
        }

        await hubContext.Clients.Groups(groups).SendAsync("sourceMatchFinished", new { seriesId, mappedCount, failedSources = failedSources ?? [] });
    }

    /// <summary>
    /// Source discovery linked new sources to a series. Same audience as
    /// <see cref="SourceMatchFinished"/>; an open series page reloads its sources and chapters.
    /// </summary>
    public async Task SourcesDiscovered(int seriesId, int rootFolderId)
    {
        var groups = await AudienceForAsync(rootFolderId);
        if (groups.Count == 0)
        {
            return;
        }

        await hubContext.Clients.Groups(groups).SendAsync("sourcesDiscovered", new { seriesId });
    }

    /// <summary>
    /// The files a library import registered for a series are linked to its chapters, after its
    /// background source match. Same audience as <see cref="SourceMatchFinished"/>; the import page
    /// counts these to show how far the background linking has got.
    /// </summary>
    public async Task SeriesFilesLinked(int seriesId, int rootFolderId, int linked, int total)
    {
        var groups = await AudienceForAsync(rootFolderId);
        if (groups.Count == 0)
        {
            return;
        }

        await hubContext.Clients.Groups(groups).SendAsync("seriesFilesLinked", new { seriesId, linked, total });
    }

    /// <summary>
    /// One source's progress inside a match that is still running, so the Sources card can show the
    /// sources resolving instead of one spinner for the whole run. Same audience as
    /// <see cref="SourceMatchFinished"/>.
    /// <para>
    /// Purely informational: the mapping rows are all written in one go at the end of the run, and
    /// <see cref="SourceMatchFinished"/> is still what tells the client to refetch them. A client
    /// that misses these (a hub connection that dropped mid-match) sees the finished table appear
    /// as it always did.
    /// </para>
    /// </summary>
    public async Task SourceMatchProgress(int seriesId, int rootFolderId, string sourceName, string state)
    {
        var groups = await AudienceForAsync(rootFolderId);
        if (groups.Count == 0)
        {
            return;
        }

        await hubContext.Clients.Groups(groups)
            .SendAsync("sourceMatchProgress", new { seriesId, sourceName, state });
    }

    /// <summary>
    /// Chapters were marked read outside Maki's own reader (Kavita's live sync). Goes only to the
    /// reader whose progress it is, so their open series page and Home rails refetch.
    /// </summary>
    public Task ReadProgressChanged(int userId, int seriesId) =>
        hubContext.Clients.Group(EventsHub.UserGroup(userId)).SendAsync("readProgressChanged", new { seriesId });

    /// <summary>Progress of a queued Library bulk action, to the user who queued it. Errors are already
    /// worded in that user's language.</summary>
    public virtual Task SeriesBulkProgress(int userId, object status) =>
        hubContext.Clients.Group(EventsHub.UserGroup(userId)).SendAsync("seriesBulkProgress", status);

    /// <summary>Per-folder progress while a library import runs. Stage is a machine key (see
    /// <see cref="Maki.Api.Services.ImportStage"/>), not display text; this reaches every admin
    /// connection at once and they don't share a language, so the client words it; current/total
    /// are set for per-file stages; done/success/error mark completion. <paramref name="operationId"/>
    /// is the id the client generated for this import run, so two admins importing at the same time
    /// can tell their own run's events apart from each other's on the shared broadcast.</summary>
    public virtual Task ImportProgress(
        string folderName, string stage, int? current = null, int? total = null,
        bool done = false, bool success = false, string? error = null, string? operationId = null) =>
        hubContext.Clients.Group(EventsHub.AdminGroup).SendAsync("importProgress",
            new { folderName, stage, current, total, done, success, error, operationId });

    /// <summary>
    /// Somebody asked for a series or a chapter range. Admins only — they are the audience that can
    /// action it, and it names another user's reading interest.
    /// </summary>
    public virtual Task SeriesRequested(int requestId, string title, string requestedBy) =>
        hubContext.Clients.Group(EventsHub.AdminGroup).SendAsync("seriesRequested",
            new { requestId, title, requestedBy });

    /// <summary>
    /// A request was answered or changed, or somebody joined or left it. For the people on it and the
    /// admins. It carries the id alone: each of them reads the request through the filtered list, so the
    /// broadcast cannot tell one member about another.
    /// </summary>
    public virtual Task RequestChanged(int requestId, IEnumerable<int> userIds) =>
        hubContext.Clients.Groups([EventsHub.AdminGroup, .. userIds.Select(EventsHub.UserGroup)])
            .SendAsync("requestChanged", new { requestId });

    /// <summary>
    /// Progress of the MangaBaka dump refresh. Admins only, like the rest of the instance
    /// machinery: it is a 350 MB transfer nobody else can start, stop or act on.
    /// </summary>
    public Task DumpProgress(object progress) =>
        hubContext.Clients.Group(EventsHub.AdminGroup).SendAsync("dumpProgress", progress);

    public Task UpdateAvailable(string latestVersion, string? releaseUrl) =>
        hubContext.Clients.Group(EventsHub.AdminGroup).SendAsync("updateAvailable", new { latestVersion, releaseUrl });

    /// <summary>
    /// An in-app notification landed in one person's inbox. The first thing here addressed to a
    /// single user rather than a group of them — everything above is instance machinery or a
    /// folder-wide fact, and this is somebody's own mail.
    /// <para>
    /// The payload carries the recipient's new unread count alongside the row so the bell's badge
    /// updates from the push instead of chasing it with a second request.
    /// </para>
    /// </summary>
    public virtual Task InboxNotification(int userId, object notification) =>
        hubContext.Clients.Group(EventsHub.UserGroup(userId)).SendAsync("inboxNotification", notification);

    /// <summary>
    /// A page this reader asked the server to upscale finished. <paramref name="state"/> is
    /// <c>ready</c>, <c>failed</c> or <c>skipped</c>; chapter and page are the ones the reader asked with.
    /// </summary>
    public virtual Task PageEnhanced(int userId, int chapterId, int page, string model, string state) =>
        hubContext.Clients.Group(EventsHub.UserGroup(userId)).SendAsync("pageEnhanced", new { chapterId, page, model, state });
}

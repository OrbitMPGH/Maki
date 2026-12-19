using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;

namespace Maki.Api.Hubs;

[Authorize]
public class EventsHub(MakiDbContext db) : Hub
{
    public const string AdminGroup = "admins";
    public static string UserGroup(int userId) => $"user-{userId}";

    private static readonly ConcurrentDictionary<string, (int UserId, HubCallerContext Context)> Connections = new();

    /// <summary>Drops a user's connections after an account or permission change so they rejoin with current groups.</summary>
    public static async Task DisconnectUserAsync(IHubContext<EventsHub> hub, int userId)
    {
        foreach (var (connectionId, entry) in Connections.Where(c => c.Value.UserId == userId).ToList())
        {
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

            // Check DB rather than baked sign-in claims so recent role changes take effect immediately.
            var isAdmin = await db.Users
                .Where(u => u.Id == userId)
                .Select(u => (u.Permissions & MakiPermission.Admin) != 0)
                .FirstOrDefaultAsync();
            if (isAdmin) await Groups.AddToGroupAsync(Context.ConnectionId, AdminGroup);
        }

        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        Connections.TryRemove(Context.ConnectionId, out _);
        return base.OnDisconnectedAsync(exception);
    }
}

public class EventBroadcaster(IHubContext<EventsHub> hubContext, IServiceScopeFactory scopeFactory)
{
    private Task SendAdmin(string method, object payload) =>
        hubContext.Clients.Group(EventsHub.AdminGroup).SendAsync(method, payload);

    private Task SendUser(int userId, string method, object payload) =>
        hubContext.Clients.Group(EventsHub.UserGroup(userId)).SendAsync(method, payload);

    private async Task SendToFolderAsync(int rootFolderId, string method, object payload)
    {
        var groups = await AudienceForAsync(rootFolderId);
        if (groups.Count > 0) await hubContext.Clients.Groups(groups).SendAsync(method, payload);
    }

    public Task QueueUpdated(object queueItem) => SendAdmin("queueUpdated", queueItem);
    public virtual Task QueueReordered(int seriesId) => SendAdmin("queueReordered", new { seriesId });

    public async Task QueuePauseChanged()
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var users = await db.Users.Where(u => !u.Disabled && !u.PendingSetup)
            .Select(u => new { u.Id, u.Permissions }).ToListAsync();
        var groups = users.Where(u => u.Permissions.Grants(MakiPermission.ManageDownloadQueue))
            .Select(u => EventsHub.UserGroup(u.Id)).ToList();
        if (groups.Count > 0) await hubContext.Clients.Groups(groups).SendAsync("queuePauseChanged", new { });
    }

    public virtual Task ChapterImported(int seriesId, int chapterId, int rootFolderId) =>
        SendToFolderAsync(rootFolderId, "chapterImported", new { seriesId, chapterId });

    public virtual Task ChapterNotesChanged(int seriesId, int chapterId, int rootFolderId) =>
        SendToFolderAsync(rootFolderId, "chapterNotesChanged", new { seriesId, chapterId });

    private async Task<IReadOnlyList<string>> AudienceForAsync(int rootFolderId)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var ids = await db.Users
            .Where(u => !u.Disabled && !u.PendingSetup &&
                        (u.AllRootFolders || db.UserRootFolders.Any(g => g.UserId == u.Id && g.RootFolderId == rootFolderId)))
            .Select(u => u.Id).ToListAsync();
        return ids.Select(EventsHub.UserGroup).ToList();
    }

    public Task SourceMatchFinished(int seriesId, int rootFolderId, int mappedCount, IReadOnlyList<string>? failedSources = null) =>
        SendToFolderAsync(rootFolderId, "sourceMatchFinished", new { seriesId, mappedCount, failedSources = failedSources ?? [] });

    public Task SeriesFilesLinked(int seriesId, int rootFolderId, int linked, int total) =>
        SendToFolderAsync(rootFolderId, "seriesFilesLinked", new { seriesId, linked, total });

    public Task SourceMatchProgress(int seriesId, int rootFolderId, string sourceName, string state) =>
        SendToFolderAsync(rootFolderId, "sourceMatchProgress", new { seriesId, sourceName, state });

    public Task ReadProgressChanged(int userId, int seriesId) =>
        SendUser(userId, "readProgressChanged", new { seriesId });

    public virtual Task SeriesBulkProgress(int userId, object status) =>
        SendUser(userId, "seriesBulkProgress", status);

    public virtual Task ImportProgress(
        string folderName, string stage, int? current = null, int? total = null,
        bool done = false, bool success = false, string? error = null, string? operationId = null) =>
        SendAdmin("importProgress", new { folderName, stage, current, total, done, success, error, operationId });

    public virtual Task SeriesRequested(int requestId, string title, string requestedBy) =>
        SendAdmin("seriesRequested", new { requestId, title, requestedBy });

    public Task DumpProgress(object progress) => SendAdmin("dumpProgress", progress);

    public Task UpdateAvailable(string latestVersion, string? releaseUrl) =>
        SendAdmin("updateAvailable", new { latestVersion, releaseUrl });

    public virtual Task InboxNotification(int userId, object notification) =>
        SendUser(userId, "inboxNotification", notification);

    public virtual Task PageEnhanced(int userId, int chapterId, int page, string model, string state) =>
        SendUser(userId, "pageEnhanced", new { chapterId, page, model, state });
}

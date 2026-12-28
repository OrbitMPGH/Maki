using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Security;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>
/// Single-request shell bootstrap for signed-in SPA loads. Returns the same payloads as the
/// individual shell endpoints so the client can seed its query cache in one round trip.
/// </summary>
[ApiController]
[Route("api/v1/bootstrap")]
public class BootstrapController(ICurrentUser currentUser) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(
        [FromHeader(Name = "X-Maki-TimeZone")] string? timeZone,
        CancellationToken ct)
    {
        var isAdmin = currentUser.Has(MakiPermission.Admin);
        var canAddSeries = currentUser.Has(MakiPermission.AddSeries);
        var sp = HttpContext.RequestServices;

        var auth = ScopedBundleRunner.CreateInline<AuthController>(HttpContext);
        var me = ScopedBundleRunner.UnwrapResult(await auth.Me(
            timeZone,
            sp.GetRequiredService<IUserSettingsStore>(),
            sp.GetRequiredService<IAppSettings>(),
            ct));

        var settings = ScopedBundleRunner.CreateInline<SettingsController>(HttpContext);
        var ui = ScopedBundleRunner.UnwrapResult(await settings.GetUi(ct));
        var metadata = ScopedBundleRunner.UnwrapResult(await settings.GetMetadata(ct));
        var setup = ScopedBundleRunner.UnwrapResult(await settings.GetSetup(ct));
        var shortcuts = ScopedBundleRunner.UnwrapResult(await settings.GetShortcuts(ct));
        var announcements = ScopedBundleRunner.UnwrapResult(await settings.GetAnnouncements(ct));
        var dumpProgress = isAdmin
            ? ScopedBundleRunner.UnwrapResult(settings.GetMetadataDumpProgress())
            : null;

        var unreadCount = await ScopedBundleRunner.RunInlineAsync<InboxController>(HttpContext, (c, _) => c.UnreadCount(ct));
        var queueSummary = await ScopedBundleRunner.RunInlineAsync<QueueController>(HttpContext, (c, _) => c.Summary(ct));

        var system = ScopedBundleRunner.CreateInline<SystemController>(HttpContext);
        var systemStatus = ScopedBundleRunner.UnwrapResult(await system.Status(ct));
        var updateStatus = ScopedBundleRunner.UnwrapResult(system.UpdateStatus());

        var progressSummary = await ScopedBundleRunner.RunInlineAsync<ProgressController>(HttpContext, (c, _) => c.Summary(null, ct));
        var readerUsed = await ScopedBundleRunner.RunInlineAsync<ReaderController>(HttpContext, (c, _) => c.Used(ct));
        var rootFolders = canAddSeries
            ? await ScopedBundleRunner.RunInlineAsync<RootFolderController>(HttpContext, (c, _) => c.List(ct))
            : null;
        var seriesLookup = await ScopedBundleRunner.RunInlineAsync<SeriesController>(HttpContext, (c, _) => c.Lookup(ct));
        var customRails = await ScopedBundleRunner.RunInlineAsync<CustomRailsController>(HttpContext, (c, _) => c.List(null, ct));
        var pendingRequests = isAdmin
            ? await ScopedBundleRunner.RunInlineAsync<SeriesRequestsController>(HttpContext, (c, _) => c.PendingCount(ct))
            : null;

        return Ok(new
        {
            me,
            ui,
            metadata,
            setup,
            shortcuts,
            announcements,
            dumpProgress,
            unreadCount,
            queueSummary,
            systemStatus,
            updateStatus,
            progressSummary,
            readerUsed,
            rootFolders,
            seriesLookup,
            customRails,
            pendingRequests,
        });
    }
}

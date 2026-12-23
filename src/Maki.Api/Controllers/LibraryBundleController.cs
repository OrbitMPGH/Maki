using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Security;
using Maki.Data;
using Maki.Sources.Custom;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>
/// Aggregates the Library page's initial read-only queries into a single response so entering
/// /library does not fire six separate API calls after React mounts.
/// </summary>
[ApiController]
[Route("api/v1/library")]
public class LibraryBundleController(
    IServiceScopeFactory scopeFactory,
    ICurrentUser currentUser,
    IRequestLocale requestLocale) : ControllerBase
{
    [HttpGet("bundle")]
    public async Task<IActionResult> GetBundle(CancellationToken ct)
    {
        var locale = requestLocale.Locale;

        var lookupsTask = ScopedBundleRunner.RunServiceAsync(
            scopeFactory, currentUser, locale,
            async s =>
            {
                var ctx = new DefaultHttpContext
                {
                    RequestServices = s,
                    User = HttpContext.User,
                    RequestAborted = ct,
                };
                var filters = await ScopedBundleRunner.RunInlineAsync<LibraryFiltersController>(ctx, (c, _) => c.List(ct));
                var tags = await ScopedBundleRunner.RunInlineAsync<TagsController>(ctx, (c, _) => c.List(ct));
                var ratings = await ScopedBundleRunner.RunInlineAsync<SettingsController>(ctx, (c, _) => c.GetRatings(ct));
                var sources = await ScopedBundleRunner.RunInlineAsync<SearchController>(
                    ctx,
                    (c, sp) => c.ListSources(
                        sp.GetRequiredService<MakiDbContext>(),
                        sp.GetRequiredService<CustomRepositoryStore>(),
                        ct));
                var upgradeProfiles = await ScopedBundleRunner.RunInlineAsync<UpgradeProfilesController>(ctx, (c, _) => c.List(ct));
                // Nothing in the list depends on these, and this lane is done with the rest in a moment.
                var newChapters = await LibraryListRows.NewChapterCountsAsync(s.GetRequiredService<MakiDbContext>(), null, ct);
                return (filters, tags, ratings, sources, upgradeProfiles, newChapters);
            });

        var newChaptersTask = NewChaptersAsync();
        // A list that fails first leaves these two unawaited.
        ScopedBundleRunner.ObserveFaults(lookupsTask);
        ScopedBundleRunner.ObserveFaults(newChaptersTask);
        var series = await ScopedBundleRunner.RunInlineAsync<SeriesController>(HttpContext, (c, _) => c.ListAsync(newChaptersTask, ct));
        var (filters, tags, ratings, sources, upgradeProfiles, _) = await lookupsTask;

        return Ok(new
        {
            series,
            filters,
            tags,
            ratings,
            sources,
            upgradeProfiles,
        });

        async Task<Dictionary<int, int>> NewChaptersAsync() => (await lookupsTask).newChapters;
    }
}

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/library")]
public class LibraryBundleController(IServiceScopeFactory scopeFactory, ICurrentUser currentUser, IRequestLocale requestLocale) : ControllerBase {
    [HttpGet("bundle")]
    public async Task<IActionResult> GetBundle(CancellationToken ct) {
        var locale = requestLocale.Locale;
        var lookupsTask = ScopedBundleRunner.RunServiceAsync(
            scopeFactory, currentUser, locale,
            async s => {
                var ctx = new DefaultHttpContext { RequestServices = s, User = HttpContext.User, RequestAborted = ct, };
                var filters = await ScopedBundleRunner.RunInlineAsync<LibraryFiltersController>(ctx, (c, _) => c.List(ct));
                var tags = await ScopedBundleRunner.RunInlineAsync<TagsController>(ctx, (c, _) => c.List(ct));
                var ratings = await ScopedBundleRunner.RunInlineAsync<SettingsController>(ctx, (c, _) => c.GetRatings(ct));
                var sources = await ScopedBundleRunner.RunInlineAsync<SearchController>(
                    ctx,
                    (c, sp) => c.ListSources(sp.GetRequiredService<MakiDbContext>(), sp.GetRequiredService<CustomRepositoryStore>(), ct));
                var upgradeProfiles = await ScopedBundleRunner.RunInlineAsync<UpgradeProfilesController>(ctx, (c, _) => c.List(ct));
                return (filters, tags, ratings, sources, upgradeProfiles);
            });
        var series = await ScopedBundleRunner.RunInlineAsync<SeriesController>(HttpContext, (c, _) => c.List(ct));
        var (filters, tags, ratings, sources, upgradeProfiles) = await lookupsTask;
        return Ok(new { series, filters, tags, ratings, sources, upgradeProfiles, });
    }
}

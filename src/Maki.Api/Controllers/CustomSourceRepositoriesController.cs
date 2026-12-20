namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/custom-sources")]
public class CustomSourceRepositoriesController(ILocalizer localizer, CustomRepositoryService repositories) : MakiControllerBase(localizer) {
    public record UrlRequest(string? Url);
    public record AutoUpdateRequest(string? Url, bool AutoUpdate);
    public record InstallRequest(string? Url, string? Id);
    [AdminOnly, HttpGet("repositories")]
    public async Task<IActionResult> List(CancellationToken ct) => Ok(Rendered(await repositories.ListAsync(ct)));
    [AdminOnly, HttpPost("repositories")]
    public async Task<IActionResult> Add(UrlRequest request, CancellationToken ct) =>
        Result(await repositories.AddAsync(request.Url, ct));
    [AdminOnly, HttpDelete("repositories")]
    public async Task<IActionResult> Remove(string url, CancellationToken ct) =>
        await repositories.RemoveAsync(url, ct) is var result && result is int detached ? Ok(new { detached }) : Result(result);
    [AdminOnly, HttpPut("repositories/autoupdate")]
    public async Task<IActionResult> SetAutoUpdate(AutoUpdateRequest request, CancellationToken ct) =>
        Result(await repositories.SetAutoUpdateAsync(request.Url ?? "", request.AutoUpdate, ct));
    [AdminOnly, HttpPost("repositories/refresh")]
    public async Task<IActionResult> Refresh(UrlRequest request, CancellationToken ct) {
        await repositories.RefreshAsync(request.Url, ct);
        return Ok(Rendered(await repositories.ListAsync(ct)));
    }

    [AdminOnly, HttpPost("repositories/install")]
    public async Task<IActionResult> Install(InstallRequest request, bool confirm, CancellationToken ct) =>
        Result(await repositories.InstallAsync(request.Url ?? "", request.Id ?? "", confirm, ct));
    [AdminOnly, HttpGet("{id}/update")]
    public async Task<IActionResult> PreviewUpdate(string id, CancellationToken ct) =>
        Result(await repositories.PreviewUpdateAsync(id, ct));
    [AdminOnly, HttpPost("{id}/update")]
    public async Task<IActionResult> ApplyUpdate(string id, bool confirm, CancellationToken ct) =>
        Result(await repositories.ApplyUpdateAsync(id, confirm, ct));
    [AdminOnly, HttpPost("{id}/revert")]
    public async Task<IActionResult> Revert(string id, bool confirm, CancellationToken ct) =>
        Result(await repositories.RevertAsync(id, confirm, ct));
    IActionResult Result(object result) => result switch {
        CustomRepositoryService.Refused refused => Fail(refused.Key, Args(refused.Args)),
        CustomRepositoryService.TestFailed failed => BadRequest(
        new { code = "error.customRepository.installTestFailed", error = Localizer.Get("error.customRepository.installTestFailed"), steps = failed.Report.Steps.Select(s => new { s.Name, s.Status, Error = s.ErrorKey is { } key ? Localizer.Get(key) : s.Error, s.Detail })}),
        CustomSourceService.Refused refused => BadRequest(
        new { code = refused.Problems[0].Key, error = Localizer.Get(refused.Problems[0].Key, refused.Problems[0].Args), problems = refused.Problems.Select(p => new CustomSourcesController.RenderedProblem(p.Key, Localizer.Get(p.Key, p.Args)))}),
        CustomSourceService.NeedsConfirmation needs => Conflict(
        new { code = "error.customSource.identityChange", error = Localizer.Get("error.customSource.identityChange", new { count = needs.LinkedSeries }), needs.Reasons, needs.LinkedSeries, needs.Changes}),
        CustomSourceService.Saved saved => Ok(new { saved.Created, SourceName = saved.Definition.SourceName }),
        CustomRepositoryService.RepositoryView view => Ok(Rendered([view])[0]),
        _ => Ok(result)
    };
    object[] Rendered(IReadOnlyList<CustomRepositoryService.RepositoryView> views) =>
        views.Select(
        v => (object)new { v.Url, v.Name, v.AutoUpdate, v.Secure, v.LastCheckedUtc, LastError = v.LastError is { } e ? Localizer.Get(e.Key, Args(e.Args)) : null, v.Definitions}).ToArray();
    static IReadOnlyDictionary<string, object?>? Args(Dictionary<string, string>? args) =>
        args?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
}

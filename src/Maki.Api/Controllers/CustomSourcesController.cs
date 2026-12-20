namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/custom-sources")]
public class CustomSourcesController(ILocalizer localizer, CustomSourceService service, CustomSourceProbe probe) : MakiControllerBase(localizer) {
    public record RenderedProblem(string Code, string Error);
    public record ProbeSiteRequest(string? SeriesUrl, string? ChapterUrl);
    public record ProbeSearchRequest(string? BaseUrl, string? SeriesTemplate, string? SeriesUrl, string? Query);
    [AdminOnly, HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) {
        var entries = await service.ListAsync(ct);
        List<object> rows = [];
        foreach (var entry in entries) {
            var name = entry.Id is null ? null : Core.Sources.Custom.CustomSourceDefinition.NamePrefix + entry.Id;
            rows.Add(
        new { entry.Id, SourceName = name, Name = entry.Definition?.Name ?? entry.Raw["name"]?.ToString() ?? entry.Id, Valid = entry.Definition is not null, entry.Problem, LinkedSeries = name is null ? 0 : await service.LinkedSeriesAsync(name, ct), Definition = entry.Raw});
        }
        return Ok(rows);
    }

    [AdminOnly, HttpGet("{id}")]
    public async Task<IActionResult> Export(string id, CancellationToken ct) =>
        await service.FindAsync(id, ct) is { } entry
            ? Ok(CustomSourceService.Export(entry))
            : NotFoundMsg("error.customSource.notFound", new { id });
    [AdminOnly, HttpPost("test")]
    public async Task<IActionResult> Test(JsonElement body, CancellationToken ct) {
        var (definition, parseProblem) = CustomSourceService.Parse(body);
        if (definition is null) return Problems([parseProblem!]);
        var problems = service.Validate(definition);
        if (problems.Count > 0) return Problems(problems);
        var report = await CustomSourceTester.RunAsync(service.Build(definition), ct);
        return Ok(
        new { report.Passed, Steps = report.Steps.Select(s => new { s.Name, s.Status, Error = s.ErrorKey is { } key ? Localizer.Get(key) : s.Error, s.Detail })});
    }

    [AdminOnly, HttpPost("probe")]
    public async Task<IActionResult> Probe(ProbeSiteRequest request, CancellationToken ct) {
        try {
            var result = await probe.ProbeSiteAsync(request.SeriesUrl, request.ChapterUrl, ct);
            return Ok(
        new { result.Draft, result.ViaFlareSolverr, result.Title, result.SeriesId, result.Engine, result.Chapters, result.Pages, result.ChapterError, HostTaken = HostTaken(result.Draft)});
        } catch (CustomSourceProbe.ProbeFailed ex) { return Fail(ex.Key, ex.Args); }
    }

    [AdminOnly, HttpPost("probe/search")]
    public async Task<IActionResult> ProbeSearch(ProbeSearchRequest request, CancellationToken ct) {
        try {
            return Ok(await probe.ProbeSearchAsync(request.BaseUrl, request.SeriesTemplate, request.SeriesUrl, request.Query, ct));
        } catch (CustomSourceProbe.ProbeFailed ex) { return Fail(ex.Key, ex.Args); }
    }

    object? HostTaken(Core.Sources.Custom.CustomSourceDefinition draft) =>
        service.SourceForHost(draft.BaseUrl) is { } source
            ? new { source.Name, source.DisplayName, Custom = source is CustomSource custom ? custom.Definition.Id : null }
            : null;
    [AdminOnly, HttpPut("{id}")]
    public async Task<IActionResult> Save(string id, JsonElement body, bool confirm, CancellationToken ct) {
        var (definition, parseProblem) = CustomSourceService.Parse(body);
        if (definition is null) return Problems([parseProblem!]);
        if (!Eq(definition.Id, id))
            return Fail("error.customSource.idMismatch");
        return await service.SaveAsync(definition, confirm, ct) switch {
            CustomSourceService.Refused refused => Problems(refused.Problems),
            CustomSourceService.NeedsConfirmation needs => Conflict(
        new { code = "error.customSource.identityChange", error = Localizer.Get("error.customSource.identityChange", new { count = needs.LinkedSeries }), needs.Reasons, needs.LinkedSeries, needs.Changes}),
            CustomSourceService.Saved saved => Ok(new { saved.Created, SourceName = saved.Definition.SourceName }),
            _ => throw new InvalidOperationException("Unexpected save result")
        };
    }

    [AdminOnly, HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct) =>
        await service.DeleteAsync(id, ct)
            ? NoContent()
            : NotFoundMsg("error.customSource.notFound", new { id });
    BadRequestObjectResult Problems(IReadOnlyList<CustomSourceProblem> problems) {
        var rendered = problems.Select(p => new RenderedProblem(p.Key, Localizer.Get(p.Key, p.Args))).ToList();
        return BadRequest(new { code = rendered[0].Code, error = rendered[0].Error, problems = rendered });
    }
}

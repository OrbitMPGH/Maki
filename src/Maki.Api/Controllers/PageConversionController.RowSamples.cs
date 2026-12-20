namespace Maki.Api.Controllers;

public partial class PageConversionController {
    public record RowSamplesRequest(ScopeRequest? Plan, int Row, string? Kind);
    [HttpPost("samples/row")]
    public async Task<IActionResult> RowSamples([FromBody] RowSamplesRequest request, CancellationToken ct) {
        if (request.Plan is null || request.Kind is not ("greyscale" or "colour"))
            return this.Fail(localizer, "error.pageConversion.ruleInvalid");
        if (UnsavedPlan(request.Plan, out var plan) is { } refused) return refused;
        var rules = plan!.Rules.OrderBy(r => r.Order).ToList();
        if (request.Row < -1 || request.Row >= rules.Count) return this.Fail(localizer, "error.pageConversion.ruleInvalid");
        var files = await plans.ScopeFilesAsync(ct);
        var series = await PageConversionPlanService.SeriesFactsAsync(db, null, ct);
        var ids = files.Where(f => !f.PendingImport)
            .Where(
            f => PageConversionPlanService.Classify(plan, rules, f, series.GetValueOrDefault(f.SeriesId)) is { Action: PlanAction.Convert } placement && (request.Row < 0 ? placement.Place == PageConversionPlanService.Place.Default : placement.Place == PageConversionPlanService.Place.Rule && placement.Rule == request.Row))
            .Select(f => f.Id)
            .ToList();
        return Ok(new SamplesDto(await previews.SamplesFromAsync(ids, request.Kind == "colour", ct)));
    }
}

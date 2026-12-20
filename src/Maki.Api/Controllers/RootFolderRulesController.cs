namespace Maki.Api.Controllers;

public record RootFolderRuleDto(int Id, int RootFolderId, int Position, bool Enabled, IReadOnlyList<IReadOnlyList<AutoTagConditionDto>> Groups);
public record SaveRootFolderRuleRequest(int RootFolderId, bool Enabled, List<List<AutoTagConditionDto>>? Groups);
public record ReorderRootFolderRulesRequest(List<int>? Ids);
public record RootFolderRouteDto(int? RootFolderId, int? RuleId);

[ApiController, Route("api/v1/rootfolder")]
public class RootFolderRulesController(
    ILocalizer localizer, MakiDbContext db, RootFolderRoutingService routing, ICurrentUser currentUser,
    IEnumerable<IMetadataProvider> metadataProviders) : ControllerBase {
    [Authorize(Policy = Policies.Admin), HttpGet("rules")]
    public async Task<IActionResult> List(CancellationToken ct) {
        var rows = await db.RootFolderRules.AsNoTracking().OrderBy(r => r.Position).ThenBy(r => r.Id).ToListAsync(ct);
        return Ok(rows.Select(ToDto));
    }

    [Authorize(Policy = Policies.Admin), HttpPost("rules")]
    public async Task<IActionResult> Create([FromBody] SaveRootFolderRuleRequest request, CancellationToken ct) {
        var last = await db.RootFolderRules.MaxAsync(r => (int?)r.Position, ct) ?? -1;
        var rule = new RootFolderRule { CreatedAt = DateTime.UtcNow, Position = last + 1 };
        if (await ApplyAsync(rule, request, ct) is { } error) return error;
        db.RootFolderRules.Add(rule);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(rule));
    }

    [Authorize(Policy = Policies.Admin), HttpPut("rules/{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] SaveRootFolderRuleRequest request, CancellationToken ct) {
        var rule = await db.RootFolderRules.FindAsync([id], ct);
        if (rule is null) return NotFound();
        if (await ApplyAsync(rule, request, ct) is { } error) return error;
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(rule));
    }

    [Authorize(Policy = Policies.Admin), HttpDelete("rules/{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var rule = await db.RootFolderRules.FindAsync([id], ct);
        if (rule is null) return NotFound();
        db.RootFolderRules.Remove(rule);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [Authorize(Policy = Policies.Admin), HttpPut("rules/order")]
    public async Task<IActionResult> Reorder([FromBody] ReorderRootFolderRulesRequest request, CancellationToken ct) {
        var ids = request.Ids ?? [];
        var rules = await db.RootFolderRules.OrderBy(r => r.Position).ThenBy(r => r.Id).ToListAsync(ct);
        var ordered = ids.Distinct().Select(id => rules.FirstOrDefault(r => r.Id == id)).OfType<RootFolderRule>()
            .Concat(rules.Where(r => !ids.Contains(r.Id)))
            .ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Position = i;
        await db.SaveChangesAsync(ct);
        return Ok(ordered.Select(ToDto));
    }

    [Authorize(Policy = Policies.Admin), HttpGet("rules/test")]
    public async Task<IActionResult> Test([FromQuery] int seriesId, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return NotFound();
        var (via, by) = (await AutoTagRuleService.ProvenanceAsync(db, seriesId, ct)).GetValueOrDefault(seriesId);
        var subject = new AutoTagSubject(series.Genres, series.Type, series.ContentRating, series.RootFolderId, via, by);
        var route = await routing.MatchAsync(subject, null, ct);
        return Ok(new RootFolderRouteDto(route?.RootFolderId, route?.RuleId));
    }

    [Authorize(Policy = Policies.AddSeries), HttpGet("route")]
    public async Task<IActionResult> Route([FromQuery] string? providerId, [FromQuery] string? addedFrom, [FromQuery] int? addedBy, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(providerId)) return NotFound();
        var metadata = await metadataProviders.First().GetAsync(providerId, ct);
        if (metadata is null) return NotFound();
        var admin = currentUser.Has(MakiPermission.Admin);
        var series = SeriesMetadataMapper.NewFromMetadata(metadata);
        var subject = RootFolderRoutingService.SubjectFor(series, addedFrom, admin && addedBy is > 0 ? addedBy : currentUser.UserId);
        IReadOnlyCollection<int>? usable = currentUser.AllRootFolders || admin ? null : currentUser.RootFolderIds;
        var route = await routing.MatchAsync(subject, usable, ct);
        return Ok(new RootFolderRouteDto(route?.RootFolderId, route?.RuleId));
    }

    private async Task<IActionResult?> ApplyAsync(RootFolderRule rule, SaveRootFolderRuleRequest request, CancellationToken ct) {
        if (!await db.RootFolders.AnyAsync(f => f.Id == request.RootFolderId, ct))
            return this.Fail(localizer, "error.rootFolderRules.unknownRootFolder");
        var groups = ConditionGroups.Normalize(RuleConditionDtos.Groups(request.Groups, null), AutoTagFields.ForRootFolderRules);
        if (groups is null) return this.Fail(localizer, "error.rootFolderRules.invalidConditions");
        rule.RootFolderId = request.RootFolderId;
        rule.Enabled = request.Enabled;
        rule.ConditionsJson = ConditionGroups.Serialize(groups);
        return null;
    }

    private static RootFolderRuleDto ToDto(RootFolderRule rule) => new(
        rule.Id, rule.RootFolderId, rule.Position, rule.Enabled,
        RuleConditionDtos.From(ConditionGroups.Parse(rule.ConditionsJson)));
}

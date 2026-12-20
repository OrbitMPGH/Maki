namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/tags/rules"), Authorize(ManageTags)]
public class AutoTagRulesController(ILocalizer localizer, MakiDbContext db, AutoTagRuleService rules) : MakiControllerBase(localizer) {
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) {
        var rows = await db.AutoTagRules.AsNoTracking().OrderBy(r => r.Id).ToListAsync(ct);
        return Ok(rows.Select(ToDto));
    }

    [HttpPost]
    public async Task<IActionResult> Create(SaveAutoTagRuleRequest request, CancellationToken ct) {
        var rule = new AutoTagRule { CreatedAt = UtcNow };
        if (await ApplyAsync(rule, request, ct) is { } error) return error;
        db.AutoTagRules.Add(rule);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(rule));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, SaveAutoTagRuleRequest request, CancellationToken ct) {
        var rule = await db.AutoTagRules.FindAsync([id], ct);
        if (rule is null) return NotFound();
        if (await ApplyAsync(rule, request, ct) is { } error) return error;
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(rule));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var rule = await db.AutoTagRules.FindAsync([id], ct);
        if (rule is null) return NotFound();
        db.AutoTagRules.Remove(rule);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpGet("{id:int}/preview")]
    public async Task<IActionResult> Preview(int id, CancellationToken ct) {
        var rule = await db.AutoTagRules.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null) return NotFound();
        return Ok(new { count = (await rules.MatchingExistingAsync(rule, ct)).Count });
    }

    [HttpPost("{id:int}/apply")]
    public async Task<IActionResult> Apply(int id, CancellationToken ct) {
        var rule = await db.AutoTagRules.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null) return NotFound();
        return Ok(new { tagged = await rules.ApplyToExistingAsync(rule, ct) });
    }

    async Task<IActionResult?> ApplyAsync(AutoTagRule rule, SaveAutoTagRuleRequest request, CancellationToken ct) {
        if (!await db.Tags.AnyAsync(t => t.Id == request.TagId, ct)) return Fail("error.tags.unknownTagIds");
        var submitted = RuleConditionDtos.Groups(request.Groups, request.Conditions);

        if (request.Groups is null && request.Conditions is not null &&
            ConditionGroups.Parse(rule.ConditionsJson) is { Count: > 1 } stored)
            submitted = submitted!.Concat(stored.Skip(1));
        var groups = ConditionGroups.Normalize(submitted, AutoTagFields.All);
        if (groups is null) return Fail("error.autoTagRules.invalidConditions");
        rule.TagId = request.TagId;
        rule.Enabled = request.Enabled;
        rule.ConditionsJson = ConditionGroups.Serialize(groups);
        return null;
    }

    static AutoTagRuleDto ToDto(AutoTagRule rule) {
        var groups = RuleConditionDtos.From(ConditionGroups.Parse(rule.ConditionsJson));
        return new AutoTagRuleDto(rule.Id, rule.TagId, rule.Enabled, groups.FirstOrDefault() ?? [], groups);
    }
}

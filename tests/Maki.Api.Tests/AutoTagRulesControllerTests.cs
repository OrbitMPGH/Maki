using Maki.Core.Tags;
namespace Maki.Api.Tests;
public sealed class AutoTagRulesControllerTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    [Fact] public async Task A_save_without_groups_changes_the_first_group_and_keeps_the_others() {
        int tagId, ruleId;
        using (var db = _db.NewContext()) {
            var tag = new Tag { Label = "Webtoons" };
            db.Tags.Add(tag);
            db.SaveChanges();
            var rule = new AutoTagRule { TagId = tag.Id, ConditionsJson = ConditionGroups.Serialize([[new AutoTagCondition(AutoTagFields.Type, "manga")], [new AutoTagCondition(AutoTagFields.Genre, "Ecchi")],]), };
            db.AutoTagRules.Add(rule);
            db.SaveChanges();
            (tagId, ruleId) = (tag.Id, rule.Id);
        }
        using (var db = _db.NewContext()) { var result = await new AutoTagRulesController(Loc, db, null!).Update(ruleId, new SaveAutoTagRuleRequest(tagId, false, [new AutoTagConditionDto(AutoTagFields.Type, "manhwa")]), default); IsType<OkObjectResult>(result); }
        using var check = _db.NewContext();
        var groups = ConditionGroups.Parse(check.AutoTagRules.Single(r => r.Id == ruleId).ConditionsJson);
        Equal(2, groups.Count);
        Equal("manhwa", Single(groups[0]).Value);
        Equal("Ecchi", Single(groups[1]).Value);
    }
    [Fact] public void RuleConditionDtos_handles_null_conditions_without_throwing() { Null(ConditionGroups.Normalize(RuleConditionDtos.Groups([[null!]], null), AutoTagFields.All)); Null(ConditionGroups.Normalize(RuleConditionDtos.Groups(null, [null!]), AutoTagFields.All)); }
}

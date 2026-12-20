namespace Maki.Api.Tests;
public class TagsControllerTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private TagsController Controller() => NewController(_db.NewContext());
    private static TagsController NewController(MakiDbContext db) => new(Loc, db, new TagService(db));
    private static T Body<T>(IActionResult result) => (T)((OkObjectResult)result).Value!;
    private async Task<TagDto> CreateTag(string label) { var result = await Controller().Create(new CreateTagRequest(label), default); return Body<TagDto>(result); }
    [Fact] public async Task Create_rejects_a_blank_label() { var result = await Controller().Create(new CreateTagRequest("  "), default); BadReq(result); }
    [Fact] public async Task Create_returns_the_existing_tag_for_a_duplicate_label() { var first = await CreateTag("Action"); var second = await CreateTag("action"); Equal(first.Id, second.Id); Equal("Action", second.Label); using var db = _db.NewContext(); Equal(1, await db.Tags.CountAsync()); }
    [Fact] public async Task List_leaves_out_a_tag_used_only_on_series_the_caller_cannot_see() {
        var tag = await CreateTag("Action");
        var unused = await CreateTag("Unused");
        var seriesId = _db.SeedSeries("Berserk");
        var restricted = _db.SeedUser("restricted", allRootFolders: false);
        using (var db = _db.NewContext()) {
            db.SeriesTags.Add(new SeriesTag { SeriesId = seriesId, TagId = tag.Id });
            await db.SaveChangesAsync();
        }
        var controller = NewController(_db.NewContext(restricted, allRootFolders: false));
        var tags = Body<IEnumerable<TagDto>>(await controller.List(default)).ToList();
        DoesNotContain(tags, t => t.Id == tag.Id);
        Equal(0, tags.Single(t => t.Id == unused.Id).SeriesCount);
    }
    [Fact] public async Task List_reports_how_many_series_carry_each_tag() {
        var tag = await CreateTag("Action");
        var other = await CreateTag("Hiatus");
        var seriesId = _db.SeedSeries("Berserk");
        _db.SeedSeries("Vagabond");
        using (var db = _db.NewContext()) {
            db.SeriesTags.Add(new SeriesTag { SeriesId = seriesId, TagId = tag.Id });
            await db.SaveChangesAsync();
        }
        var tags = Body<IEnumerable<TagDto>>(await Controller().List(default)).ToList();
        Equal(1, tags.Single(t => t.Id == tag.Id).SeriesCount);
        Equal(0, tags.Single(t => t.Id == other.Id).SeriesCount);
    }
    [Fact] public async Task Update_rejects_a_label_another_tag_already_uses() { await CreateTag("Action"); var second = await CreateTag("Drama"); var result = await Controller().Update(second.Id, new UpdateTagRequest(Label: "action"), default); BadReq(result); }
    [Fact] public async Task Update_renames_and_recolours() { var tag = await CreateTag("Action"); var updated = Body<TagDto>(await Controller().Update(tag.Id, new UpdateTagRequest("Shounen", "teal"), default)); Equal("Shounen", updated.Label); Equal("teal", updated.Color); }
    [Fact] public async Task Bulk_adds_and_removes_in_one_pass() {
        var keep = await CreateTag("Keep");
        var drop = await CreateTag("Drop");
        var first = _db.SeedSeries("Berserk");
        var second = _db.SeedSeries("Vagabond");
        using (var db = _db.NewContext()) {
            db.SeriesTags.Add(new SeriesTag { SeriesId = first, TagId = drop.Id });
            await db.SaveChangesAsync();
        }
        await Controller().Bulk(new BulkTagRequest([first, second], Add: [keep.Id], Remove: [drop.Id]), default);
        using var check = _db.NewContext();
        var links = await check.SeriesTags.ToListAsync();
        Equal(2, links.Count);
        All(links, l => Equal(keep.Id, l.TagId));
    }
    [Fact] public async Task Bulk_is_idempotent_for_a_tag_the_series_already_has() {
        var tag = await CreateTag("Action");
        var seriesId = _db.SeedSeries("Berserk");
        await Controller().Bulk(new BulkTagRequest([seriesId], Add: [tag.Id]), default);
        await Controller().Bulk(new BulkTagRequest([seriesId], Add: [tag.Id]), default);
        using var db = _db.NewContext();
        Equal(1, await db.SeriesTags.CountAsync());
    }
    [Fact] public async Task Bulk_rejects_unknown_tag_ids() { var seriesId = _db.SeedSeries("Berserk"); var result = await Controller().Bulk(new BulkTagRequest([seriesId], Add: [404]), default); BadReq(result); }
    [Fact] public async Task Delete_unlinks_the_tag_from_every_series() {
        var tag = await CreateTag("Action");
        var seriesId = _db.SeedSeries("Berserk");
        await Controller().Bulk(new BulkTagRequest([seriesId], Add: [tag.Id]), default);
        await Controller().Delete(tag.Id, default);
        using var db = _db.NewContext();
        Empty(await db.Tags.ToListAsync());
        Empty(await db.SeriesTags.ToListAsync());
        NotNull(await db.Series.FindAsync(seriesId));
    }
}

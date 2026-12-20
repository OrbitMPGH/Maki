namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/tags")]
public class TagsController(ILocalizer localizer, MakiDbContext db, TagService tagService) : MakiControllerBase(localizer) {
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) {

        var counts = await db.SeriesTags.GroupBy(x => x.TagId).Select(g => new { TagId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TagId, x => x.Count, ct);
        var tags = await db.Tags.OrderBy(t => t.Label).ToListAsync(ct);
        if (!db.Scope.AllRootFolders) {

            var used = (await db.SeriesTags.IgnoreQueryFilters().Select(x => x.TagId).Distinct().ToListAsync(ct)).ToHashSet();
            tags = tags.Where(t => counts.ContainsKey(t.Id) || !used.Contains(t.Id)).ToList();
        }
        return Ok(tags.Select(t => new TagDto(t.Id, t.Label, t.Color, counts.GetValueOrDefault(t.Id))));
    }

    [Authorize(ManageTags), HttpPost]
    public async Task<IActionResult> Create(CreateTagRequest request, CancellationToken ct) {
        var label = request.Label?.Trim();
        if (Empty(label)) return Fail("error.tags.labelRequired");
        var (tag, created) = await tagService.FindOrCreateAsync(label, request.Color, ct);
        return Ok(new TagDto(tag.Id, tag.Label, tag.Color, created ? 0 : await SeriesCount(tag.Id, ct)));
    }

    [Authorize(ManageTags), HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, UpdateTagRequest request, CancellationToken ct) {
        var tag = await db.Tags.FindAsync([id], ct);
        if (tag is null) return NotFound();
        if (request.Label?.Trim() is { Length: > 0 } label && !EqI(label, tag.Label)) {
            if (await db.Tags.AnyAsync(t => t.Label == label && t.Id != id, ct))
                return Fail("error.tags.labelExists", new { label });
            tag.Label = label;
        }
        if (request.Color is { Length: > 0 } color) tag.Color = color;
        await db.SaveChangesAsync(ct);
        return Ok(new TagDto(tag.Id, tag.Label, tag.Color, await SeriesCount(tag.Id, ct)));
    }

    [Authorize(ManageTags), HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var tag = await db.Tags.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tag is null) return NotFound();
        db.Tags.Remove(tag);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [Authorize(ManageTags), HttpPost("bulk")]
    public async Task<IActionResult> Bulk(BulkTagRequest request, CancellationToken ct) {
        var add = request.Add ?? [];
        var remove = request.Remove ?? [];
        if (request.SeriesIds.Count == 0 || (add.Count == 0 && remove.Count == 0)) return Ok(new { updated = 0 });
        var wanted = add.Concat(remove).Distinct().ToList();
        var tags = await db.Tags.Where(t => wanted.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        if (tags.Count != wanted.Count) return Fail("error.tags.unknownTagIds");
        var series = await db.Series.Include(s => s.UserTags).Where(s => request.SeriesIds.Contains(s.Id)).ToListAsync(ct);
        foreach (var s in series) {
            foreach (var tagId in add)
                if (s.UserTags.All(t => t.Id != tagId)) s.UserTags.Add(tags[tagId]);
            s.UserTags.RemoveAll(t => remove.Contains(t.Id));
        }
        await db.SaveChangesAsync(ct);
        return Ok(new { updated = series.Count });
    }

    Task<int> SeriesCount(int tagId, CancellationToken ct) => db.SeriesTags.CountAsync(x => x.TagId == tagId, ct);
}

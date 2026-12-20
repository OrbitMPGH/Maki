namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/discover/filters")]
public class DiscoverFiltersController(ILocalizer localizer, MakiDbContext db) : MakiControllerBase(localizer) {
    const int MaxPresets = 50;
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) {
        var filters = await Presets().OrderBy(f => f.SortOrder).ThenBy(f => f.Id).ToListAsync(ct);
        return Ok(filters.Select(ToDto));
    }

    [HttpPost]
    public async Task<IActionResult> Create(SaveDiscoverFilterRequest request, CancellationToken ct) {
        var name = request.Name?.Trim();
        if (Empty(name)) return Fail("error.libraryFilters.nameRequired");

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var count = await Presets().CountAsync(ct);
        if (count >= MaxPresets) return Fail("error.discoverFilters.tooMany", new { max = MaxPresets });
        var filter = new SavedFilter {
            Name = name, Scope = SavedFilter.DiscoverScope,
            Spec = SearchDefaultsSpec.Serialize(request.Spec ?? SearchDefaultsSpec.Empty), SortOrder = count,
            Created = UtcNow};
        db.SavedFilters.Add(filter);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Ok(ToDto(filter));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, SaveDiscoverFilterRequest request, CancellationToken ct) {
        var filter = await Presets().FirstOrDefaultAsync(f => f.Id == id, ct);
        if (filter is null) return NotFound();
        if (request.Name?.Trim() is { Length: > 0 } name) filter.Name = name;
        if (request.Spec is { } spec) filter.Spec = SearchDefaultsSpec.Serialize(spec);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(filter));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var filter = await Presets().FirstOrDefaultAsync(f => f.Id == id, ct);
        if (filter is null) return NotFound();
        db.SavedFilters.Remove(filter);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    IQueryable<SavedFilter> Presets() => db.SavedFilters.Where(f => f.Scope == SavedFilter.DiscoverScope);
    static DiscoverFilterDto ToDto(SavedFilter f) => new(f.Id, f.Name, SearchDefaultsSpec.Parse(f.Spec), f.SortOrder);
}

public record DiscoverFilterDto(int Id, string Name, SearchDefaultsSpec Spec, int SortOrder);
public record SaveDiscoverFilterRequest(string? Name, SearchDefaultsSpec? Spec);

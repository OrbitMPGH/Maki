namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/library/filters")]
public class LibraryFiltersController(ILocalizer localizer, MakiDbContext db, ILogger<LibraryFiltersController> logger) : ControllerBase {
    private static readonly JsonSerializerOptions SpecJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) {
        var filters = await db.SavedFilters.Where(f => f.Scope == SavedFilter.LibraryScope).OrderBy(f => f.SortOrder).ThenBy(f => f.Id)
            .ToListAsync(ct);
        return Ok(filters.Select(ToDto));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SaveFilterRequest request, CancellationToken ct) {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) return this.Fail(localizer, "error.libraryFilters.nameRequired");
        var filter = new SavedFilter {
            Name = name,
            Spec = JsonSerializer.Serialize(request.Spec, SpecJson),
            // Per-user count: the query filter narrows it, so two users' presets don't interleave
            // their sort order.
            SortOrder = await db.SavedFilters.CountAsync(f => f.Scope == SavedFilter.LibraryScope, ct),
            Created = DateTime.UtcNow,
        };
        db.SavedFilters.Add(filter);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(filter));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] SaveFilterRequest request, CancellationToken ct) {
        var filter = await db.SavedFilters.FindAsync([id], ct);
        if (filter is null || filter.Scope != SavedFilter.LibraryScope) return NotFound();
        if (request.Name?.Trim() is { Length: > 0 } name) filter.Name = name;
        filter.Spec = JsonSerializer.Serialize(request.Spec, SpecJson);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(filter));
    }

    [HttpPut("{id:int}/default")]
    public async Task<IActionResult> SetDefault(int id, [FromBody] SetDefaultFilterRequest request, CancellationToken ct) {
        var owned = await db.SavedFilters.Where(f => f.Scope == SavedFilter.LibraryScope).ToListAsync(ct);
        var filter = owned.FirstOrDefault(f => f.Id == id);
        if (filter is null) return NotFound();
        foreach (var other in owned) other.IsDefault = request.IsDefault && other.Id == id;
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(filter));
    }

    [HttpPut("order")]
    public async Task<IActionResult> Reorder([FromBody] ReorderFiltersRequest request, CancellationToken ct) {
        var owned = await db.SavedFilters.Where(f => f.Scope == SavedFilter.LibraryScope).OrderBy(f => f.SortOrder).ThenBy(f => f.Id)
            .ToListAsync(ct);
        var ids = (request.Ids ?? []).Distinct().ToList();
        if (ids.Any(id => owned.All(f => f.Id != id))) return NotFound();
        var ordered = ids.Select(id => owned.First(f => f.Id == id)).Concat(owned.Where(f => !ids.Contains(f.Id))).ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].SortOrder = i;
        await db.SaveChangesAsync(ct);
        return Ok(ordered.Select(ToDto));
    }

    [HttpPost("restore")]
    public async Task<IActionResult> Restore([FromBody] RestoreFilterRequest request, CancellationToken ct) {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) return this.Fail(localizer, "error.libraryFilters.nameRequired");
        var owned = await db.SavedFilters.Where(f => f.Scope == SavedFilter.LibraryScope).OrderBy(f => f.SortOrder).ThenBy(f => f.Id)
            .ToListAsync(ct);
        // Only an id the table has issued: one past it would move the AUTOINCREMENT sequence there, and at
        // int.MaxValue every later preset insert, anyone's, would fail.
        var issued = await db.Database.SqlQueryRaw<long>("SELECT seq AS \"Value\" FROM sqlite_sequence WHERE name = 'SavedFilters'")
            .FirstOrDefaultAsync(ct);
        var idTaken = request.Id <= 0 || request.Id > issued ||
                      await db.SavedFilters.IgnoreQueryFilters().AnyAsync(f => f.Id == request.Id, ct);
        var filter = new SavedFilter {
            Id = idTaken ? 0 : request.Id, Name = name, Spec = JsonSerializer.Serialize(request.Spec, SpecJson),
            IsDefault = request.IsDefault, Created = DateTime.UtcNow};
        owned.Insert(Math.Clamp(request.SortOrder, 0, owned.Count), filter);
        for (var i = 0; i < owned.Count; i++) {
            owned[i].SortOrder = i;
            if (request.IsDefault && owned[i] != filter) owned[i].IsDefault = false;
        }
        db.SavedFilters.Add(filter);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(filter));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var filter = await db.SavedFilters.FindAsync([id], ct);
        if (filter is null || filter.Scope != SavedFilter.LibraryScope) return NotFound();
        db.SavedFilters.Remove(filter);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private SavedFilterDto ToDto(SavedFilter f) {
        LibraryFilterSpec spec;
        try { spec = JsonSerializer.Deserialize<LibraryFilterSpec>(f.Spec, SpecJson) ?? new LibraryFilterSpec(); } catch (JsonException ex) {
            // A spec written by an older/newer build shouldn't take the whole filter bar down.
            logger.LogWarning(ex, "Saved filter {Id} has an unreadable spec; serving an empty one", f.Id);
            spec = new LibraryFilterSpec();
        }
        return new SavedFilterDto(f.Id, f.Name, spec, f.SortOrder, f.IsDefault);
    }
}

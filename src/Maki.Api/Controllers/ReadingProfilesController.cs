namespace Maki.Api.Controllers;

public record ReadingProfileDto(int Id, string Name, ReaderPrefsSpec Prefs, List<string> SeriesTypes);
public record ReadingProfileRequest(string? Name, ReaderPrefsSpec? Prefs, List<string>? SeriesTypes);

[ApiController, Route("api/v1/readingprofiles")]
public class ReadingProfilesController(ILocalizer localizer, MakiDbContext db, ReadingProfileService profiles) : MakiControllerBase(localizer) {
    const int MaxNameLength = 60;
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => Ok((await profiles.ListAsync(ct)).Select(ToDto));
    [HttpGet("types")]
    public IActionResult Types() => Ok(SeriesTypes.All);
    [HttpPost]
    public async Task<IActionResult> Create(ReadingProfileRequest request, CancellationToken ct) {
        if (Validate(request) is { } invalid) return invalid;
        var name = request.Name!.Trim();
        if (await db.ReadingProfiles.AnyAsync(p => p.Name == name, ct))
            return ConflictMsg("error.readingProfiles.duplicateName", new { name });
        var types = NormalizeTypes(request.SeriesTypes);
        if (await profiles.ConflictingClaimAsync(types, null, ct) is { } clash)
            return ConflictMsg("error.readingProfiles.typeAlreadyClaimed",
                new { profileName = clash.ProfileName, type = clash.Type });
        var now = UtcNow;
        var profile = new ReadingProfile {
            Name = name, PrefsJson = ReaderPrefsSpec.Serialize(request.Prefs ?? new ReaderPrefsSpec()),
            SeriesTypes = string.Join(',', types), CreatedAt = now, UpdatedAt = now};
        db.ReadingProfiles.Add(profile);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(profile));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, ReadingProfileRequest request, CancellationToken ct) {
        var profile = await db.ReadingProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null) return NotFound();
        if (Validate(request) is { } invalid) return invalid;
        var name = request.Name!.Trim();
        if (await db.ReadingProfiles.AnyAsync(p => p.Id != id && p.Name == name, ct))
            return ConflictMsg("error.readingProfiles.duplicateName", new { name });
        var types = NormalizeTypes(request.SeriesTypes);
        if (await profiles.ConflictingClaimAsync(types, id, ct) is { } clash)
            return ConflictMsg("error.readingProfiles.typeAlreadyClaimed",
                new { profileName = clash.ProfileName, type = clash.Type });
        profile.Name = name;
        profile.PrefsJson = ReaderPrefsSpec.Serialize((request.Prefs ?? new ReaderPrefsSpec()).KeepingPick(profile.PrefsJson));
        profile.SeriesTypes = string.Join(',', types);
        profile.UpdatedAt = UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(profile));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var profile = await db.ReadingProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null) return NotFound();
        db.ReadingProfiles.Remove(profile);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    IActionResult? Validate(ReadingProfileRequest request) {
        var name = request.Name?.Trim();
        if (Empty(name)) return Fail("error.readingProfiles.nameRequired");
        if (name.Length > MaxNameLength)
            return Fail("error.readingProfiles.nameTooLong", new { maxLength = MaxNameLength });
        var unknown = (request.SeriesTypes ?? []).FirstOrDefault(t => SeriesTypes.Normalize(t) is null);
        return unknown is null
            ? null
            : Fail("error.readingProfiles.unknownType",
                new { type = unknown, knownTypes = string.Join(", ", SeriesTypes.All) });
    }

    static List<string> NormalizeTypes(List<string>? types) =>
        [.. (types ?? []).Select(SeriesTypes.Normalize).OfType<string>().Distinct(Ord)];
    static ReadingProfileDto ToDto(ReadingProfile p) =>
        new(p.Id, p.Name, ReaderPrefsSpec.Parse(p.PrefsJson).WithAutoWebtoon(false), [.. p.Types()]);
}

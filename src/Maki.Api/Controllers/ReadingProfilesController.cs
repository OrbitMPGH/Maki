using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

public record ReadingProfileDto(int Id, string Name, ReaderPrefsSpec Prefs, List<string> SeriesTypes);

/// <param name="SeriesTypes">
/// Which <see cref="Maki.Core.Entities.SeriesTypes"/> this profile is picked for automatically.
/// Empty is legitimate and means "only when I pin it to a series".
/// </param>
public record ReadingProfileRequest(string? Name, ReaderPrefsSpec? Prefs, List<string>? SeriesTypes);

/// <summary>
/// A user's named reader presets. Private per account — the query filter narrows every read, and
/// nothing here is admin-gated: a profile is a display preference, and one that could be withheld
/// would just push people back to re-tuning the reader per series.
/// </summary>
[ApiController]
[Route("api/v1/readingprofiles")]
public class ReadingProfilesController(
    ILocalizer localizer, MakiDbContext db, ReadingProfileService profiles) : ControllerBase
{
    private const int MaxNameLength = 60;

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok((await profiles.ListAsync(ct)).Select(ToDto));

    /// <summary>The vocabulary the client's type picker offers, so it can't drift from the server's.</summary>
    [HttpGet("types")]
    public IActionResult Types() => Ok(SeriesTypes.All);

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] ReadingProfileRequest request, CancellationToken ct)
    {
        if (Validate(request) is { } invalid)
        {
            return invalid;
        }

        var name = request.Name!.Trim();
        if (await db.ReadingProfiles.AnyAsync(p => p.Name == name, ct))
        {
            return this.Conflict(localizer, "error.readingProfiles.duplicateName", new { name });
        }

        var types = NormalizeTypes(request.SeriesTypes);
        if (await profiles.ConflictingClaimAsync(types, null, ct) is { } clash)
        {
            return this.Conflict(localizer, "error.readingProfiles.typeAlreadyClaimed",
                new { profileName = clash.ProfileName, type = clash.Type });
        }

        var now = DateTime.UtcNow;
        var profile = new ReadingProfile
        {
            Name = name,
            PrefsJson = ReaderPrefsSpec.Serialize(request.Prefs ?? new ReaderPrefsSpec()),
            SeriesTypes = string.Join(',', types),
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.ReadingProfiles.Add(profile);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(profile));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] ReadingProfileRequest request, CancellationToken ct)
    {
        var profile = await db.ReadingProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null)
        {
            return NotFound();
        }

        if (Validate(request) is { } invalid)
        {
            return invalid;
        }

        var name = request.Name!.Trim();
        if (await db.ReadingProfiles.AnyAsync(p => p.Id != id && p.Name == name, ct))
        {
            return this.Conflict(localizer, "error.readingProfiles.duplicateName", new { name });
        }

        var types = NormalizeTypes(request.SeriesTypes);
        if (await profiles.ConflictingClaimAsync(types, id, ct) is { } clash)
        {
            return this.Conflict(localizer, "error.readingProfiles.typeAlreadyClaimed",
                new { profileName = clash.ProfileName, type = clash.Type });
        }

        profile.Name = name;
        profile.PrefsJson = ReaderPrefsSpec.Serialize((request.Prefs ?? new ReaderPrefsSpec()).KeepingPick(profile.PrefsJson));
        profile.SeriesTypes = string.Join(',', types);
        profile.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(profile));
    }

    /// <summary>
    /// Deletes a profile. Series pinned to it fall back to whatever their type resolves to — the
    /// FK is <c>SetNull</c>, so this cannot take a rating or a per-series override with it.
    /// </summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var profile = await db.ReadingProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null)
        {
            return NotFound();
        }

        db.ReadingProfiles.Remove(profile);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private IActionResult? Validate(ReadingProfileRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return this.Fail(localizer, "error.readingProfiles.nameRequired");
        }

        if (name.Length > MaxNameLength)
        {
            return this.Fail(localizer, "error.readingProfiles.nameTooLong", new { maxLength = MaxNameLength });
        }

        var unknown = (request.SeriesTypes ?? [])
            .FirstOrDefault(t => SeriesTypes.Normalize(t) is null);
        return unknown is null
            ? null
            : this.Fail(localizer, "error.readingProfiles.unknownType",
                new { type = unknown, knownTypes = string.Join(", ", SeriesTypes.All) });
    }

    private static List<string> NormalizeTypes(List<string>? types) =>
        [.. (types ?? []).Select(SeriesTypes.Normalize).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static ReadingProfileDto ToDto(ReadingProfile p) =>
        new(p.Id, p.Name, ReaderPrefsSpec.Parse(p.PrefsJson).WithAutoWebtoon(false), [.. p.Types()]);
}

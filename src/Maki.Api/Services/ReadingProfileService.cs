namespace Maki.Api.Services;

public enum ReaderPrefsSource { Global, Profile, Series }
public record ResolvedReaderPrefs(ReaderPrefsSpec Prefs, ReaderPrefsSource Source, int? ProfileId, int? PinnedProfileId, int? AutoProfileId);

public class ReadingProfileService(MakiDbContext db, IUserSettings userSettings) {
    public Task<List<ReadingProfile>> ListAsync(CancellationToken ct) =>
        db.ReadingProfiles.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
    public async Task<ResolvedReaderPrefs> ResolveAsync(int seriesId, CancellationToken ct) {
        // Through the Series query filter, so a series in a root folder this user was never granted
        // resolves to their plain defaults rather than leaking that it exists.
        var type = await db.Series.Where(s => s.Id == seriesId).Select(s => s.Type).FirstOrDefaultAsync(ct);
        var state = await db.UserSeriesStates.Where(s => s.SeriesId == seriesId)
            .Select(s => new { s.ReaderPrefsJson, s.ReadingProfileId })
            .FirstOrDefaultAsync(ct);
        return await ResolveForAsync(type, state?.ReaderPrefsJson, state?.ReadingProfileId, ct);
    }

    public async Task<ResolvedReaderPrefs> ResolveForAsync(string? type, string? readerPrefsJson, int? readingProfileId, CancellationToken ct) {
        var profiles = await ListAsync(ct);
        var auto = type is null ? null : profiles.FirstOrDefault(p => p.Types().Contains(type, StringComparer.Ordinal));
        if (readerPrefsJson is { Length: > 0 } own)
            return new ResolvedReaderPrefs(ReaderPrefsSpec.Parse(own).WithAutoWebtoon(false), ReaderPrefsSource.Series, null, null, auto?.Id);
        // A pinned id that no longer resolves means the profile was deleted between the SetNull and
        // this read, or the row belongs to another user; either way fall through to auto.
        var pinned = readingProfileId is int id ? profiles.FirstOrDefault(p => p.Id == id) : null;
        var effective = pinned ?? auto;
        if (effective is not null)
            return new ResolvedReaderPrefs(
                ReaderPrefsSpec.Parse(effective.PrefsJson).WithAutoWebtoon(false), ReaderPrefsSource.Profile,
                effective.Id, pinned?.Id, auto?.Id);
        var global = ReaderPrefsSpec.Parse(await userSettings.GetAsync(SettingKeys.ReaderPrefs, ct)).WithAutoWebtoon(true);
        return new ResolvedReaderPrefs(global, ReaderPrefsSource.Global, null, null, auto?.Id);
    }

    public async Task<(string Type, string ProfileName)?> ConflictingClaimAsync(IEnumerable<string> types, int? excludeProfileId, CancellationToken ct) {
        var wanted = types.ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return null;
        foreach (var profile in await ListAsync(ct)) {
            if (profile.Id == excludeProfileId) continue;
            foreach (var claimed in profile.Types())
                if (wanted.Contains(claimed)) return (claimed, profile.Name);
        }
        return null;
    }
}

public static class ReadingProfileSeeder {
    public static async Task SeedAsync(MakiDbContext db, int userId, CancellationToken ct) {
        var now = DateTime.UtcNow;
        foreach (var seed in ReadingProfileDefaults.All) {
            // UserId explicit: the SaveChanges hook only fills a zero, and here the ambient scope
            // is the admin's (or nobody's), which is exactly the wrong owner.
            db.ReadingProfiles.Add(
        new ReadingProfile {
                UserId = userId, Name = seed.Name, PrefsJson = ReaderPrefsSpec.Serialize(seed.Prefs),
                SeriesTypes = string.Join(',', seed.Types), CreatedAt = now, UpdatedAt = now});
        }
        await db.SaveChangesAsync(ct);
    }
}

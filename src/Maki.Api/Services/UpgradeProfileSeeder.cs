namespace Maki.Api.Services;

public class UpgradeProfileSeeder(MakiDbContext db, ILogger<UpgradeProfileSeeder> logger) {
    public const string MarkerKey = "upgrades.seeded.v3";
    public const string PreviousMarkerKey = "upgrades.seeded.v2";
    public const string AnySourceMarkerKey = "upgrades.seeded.anysource";
    public const string ShortDescriptionsMarkerKey = "upgrades.described.short";
    public const int MeasuredWeight = 10;
    public const int MaxTierScoreDrop = 10;
    public const int NeverStopScore = 10000;
    public const string RawOrMachineTranslated = "Raw or machine translated";
    public const string TrustedDigitalRipper = "Trusted digital ripper";
    public const string NeverUpgrade = "Never upgrade";
    public const string ReplaceAggregatorCopies = "Replace aggregator copies";
    public const string UpgradeToOfficial = "Upgrade to official releases";
    public const string UpgradeToVolumes = "Upgrade to digital volumes";
    public const string BestCopyFromAnySource = "Best copy from any source";
    static readonly (string Name, FormatCondition[] Conditions)[] Formats =
    [
        (RawOrMachineTranslated, [new(FormatConditionType.ReleaseNameMatches, @"[\[(]\s*(raws?|mtl|machine[ ._-]?translat\w*)\s*[\])]", Required: true, Negate: false)]),
        (TrustedDigitalRipper, [new(FormatConditionType.GroupMatches, "^(1r0n|danke-Empire|LuCaZ|Oak)$", Required: true, Negate: false)])];
    static readonly (string Format, int Score)[] Scores = [(RawOrMachineTranslated, -100), (TrustedDigitalRipper, 20)];
    record Starter(string Name, string? LegacyName, QualityTier Cutoff, bool Upgrades, string Description);
    static readonly Starter[] Profiles =
    [
        new(NeverUpgrade, null, QualityTier.Aggregator, false, "Keeps the first copy. Pin a series here to skip upgrades."),
        new(ReplaceAggregatorCopies, "Balanced", QualityTier.Scanlator, true, "Takes a scanlator or official copy, then stops."),
        new(UpgradeToOfficial, "Official releases", QualityTier.Official, true, "Replaces scanlations once MANGA Plus or Webtoons has it."),
        new(UpgradeToVolumes, "Digital volumes", QualityTier.Volume, true, "Needs an indexer and a torrent client. Volumes lag by months.")];
    const string AnySourceDescription = "Takes the sharpest copy from any site and keeps looking.";
    static readonly Dictionary<string, string[]> LongDescriptions = new(OrdIgnoreCase) {
        [NeverUpgrade] = ["Keeps whatever was downloaded first. Pin a series to this to keep it out of upgrades while another profile is the default."],
        [ReplaceAggregatorCopies] = ["Swaps chapters from aggregator sites for a copy from a scanlator or an official source, then stops. Scanlations you already have are kept."],
        [UpgradeToOfficial] = ["Keeps upgrading until each chapter comes from an official source such as MANGA Plus or Webtoons, replacing scanlations once an official copy exists."],
        [UpgradeToVolumes] = ["Keeps upgrading until chapters are covered by a digital volume release. Needs an indexer (Prowlarr or Jackett) and a torrent client. Volumes come out months after chapters, so ongoing series keep being checked, and a volume file takes over the single chapter files it covers.", "Keeps upgrading until chapters are covered by a digital volume release. Needs Prowlarr and a torrent client. Volumes come out months after chapters, so ongoing series keep being checked, and a volume file takes over the single chapter files it covers."],
        [BestCopyFromAnySource] = ["Ignores where a chapter came from and keeps whichever copy scores highest on sharpness, compression and formats, so it never stops looking for a better one. A digital volume still wins outright."]};
    public async Task RunOnceAsync(CancellationToken ct = default) {
        await SeedStartersAsync(ct);
        await AddAnySourceAsync(ct);
        await ShortenDescriptionsAsync(ct);
    }

    async Task SeedStartersAsync(CancellationToken ct) {
        if (await db.AppConfig.AnyAsync(c => c.Key == MarkerKey, ct)) return;
        var seededBefore = await db.AppConfig.AnyAsync(c => c.Key == PreviousMarkerKey, ct);
        var formats = await db.QualityFormats.ToDictionaryAsync(f => f.Name, OrdIgnoreCase, ct);
        if (!seededBefore) {
            foreach (var (name, conditions) in Formats)
                if (!formats.ContainsKey(name)) {
                    var format = new QualityFormat { Name = name, Conditions = [.. conditions] };
                    db.QualityFormats.Add(format);
                    formats[name] = format;
                }
            await db.SaveChangesAsync(ct);
        }
        var scores = Scores.Where(s => formats.ContainsKey(s.Format)).Select(s => new FormatScore(formats[s.Format].Id, s.Score))
            .ToList();
        var profiles = await db.UpgradeProfiles.ToListAsync(ct);
        UpgradeProfile? Named(string? name) =>
            name is null ? null : profiles.FirstOrDefault(p => EqI(p.Name, name));
        foreach (var starter in Profiles) {
            if ((Named(starter.Name) ?? Named(starter.LegacyName)) is { } existing) {
                if (seededBefore && existing.Version == 1) {
                    existing.Name = starter.Name;
                    existing.Description ??= starter.Description;
                    existing.FormatScores = [.. scores];
                    existing.Version++;
                }
                continue;
            }
            if (seededBefore) continue;
            var profile = NewProfile(starter.Name, starter.Description, starter.Cutoff, starter.Upgrades, scores);
            db.UpgradeProfiles.Add(profile);
            profiles.Add(profile);
        }
        db.AppConfig.Add(new AppConfigEntry { Key = MarkerKey, Value = UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            seededBefore ? "Renamed and described the untouched starter upgrade profiles" : "Seeded the starter quality formats and upgrade profiles");
    }

    async Task AddAnySourceAsync(CancellationToken ct) {
        if (await db.AppConfig.AnyAsync(c => c.Key == AnySourceMarkerKey, ct)) return;
        if (!await db.UpgradeProfiles.AnyAsync(p => p.Name.ToLower() == BestCopyFromAnySource.ToLower(), ct)) {
            var formats = await db.QualityFormats.ToDictionaryAsync(f => f.Name, OrdIgnoreCase, ct);
            var scores = Scores.Where(s => formats.ContainsKey(s.Format)).Select(s => new FormatScore(formats[s.Format].Id, s.Score))
                .ToList();
            var profile = NewProfile(BestCopyFromAnySource, AnySourceDescription, QualityTier.Official, true, scores);
            profile.UpgradeUntilScore = NeverStopScore;
            profile.Tiers =
            [
                new(QualityTier.Volume, true), new(QualityTier.Official, true), new(QualityTier.Scanlator, true, Grouped: true),
                new(QualityTier.Aggregator, true, Grouped: true), new(QualityTier.Unknown, true, Grouped: true)];
            db.UpgradeProfiles.Add(profile);
            await db.SaveChangesAsync(ct);
            var defaultId = await db.AppConfig.FirstOrDefaultAsync(c => c.Key == UpgradesDefaultProfileId, ct);
            if (defaultId is null)
                db.AppConfig.Add(new AppConfigEntry { Key = UpgradesDefaultProfileId, Value = profile.Id.ToString(Inv) });
            else if (Blank(defaultId.Value)) defaultId.Value = profile.Id.ToString(Inv);
        }
        db.AppConfig.Add(new AppConfigEntry { Key = AnySourceMarkerKey, Value = UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
    }

    async Task ShortenDescriptionsAsync(CancellationToken ct) {
        if (await db.AppConfig.AnyAsync(c => c.Key == ShortDescriptionsMarkerKey, ct)) return;
        var shortText = Profiles.ToDictionary(p => p.Name, p => p.Description, OrdIgnoreCase);
        shortText[BestCopyFromAnySource] = AnySourceDescription;
        foreach (var profile in await db.UpgradeProfiles.ToListAsync(ct))
            if (profile.Description is { } text && LongDescriptions.TryGetValue(profile.Name, out var old)
                && old.Contains(text, Ord))
                profile.Description = shortText[profile.Name];
        db.AppConfig.Add(new AppConfigEntry { Key = ShortDescriptionsMarkerKey, Value = UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
    }

    static UpgradeProfile NewProfile(string name, string description, QualityTier cutoff, bool upgrades, List<FormatScore> scores) {
        var profile = new UpgradeProfile {
            Name = name, Description = description, Cutoff = cutoff, UpgradesEnabled = upgrades, MinScoreDelta = 5,
            MaxTierScoreDrop = MaxTierScoreDrop, AllowReplacingUnknown = false, ResolutionWeight = MeasuredWeight,
            CompressionWeight = MeasuredWeight, FormatScores = [.. scores]};
        UpgradeProfileDefaults.Normalise(profile);
        return profile;
    }
}

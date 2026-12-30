using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class UpgradeProfilesApiTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static UpgradeProfilesController Profiles(MakiDbContext db) => new(new TestLocalizer(), db);

    private static QualityFormatsController Formats(MakiDbContext db) => new(new TestLocalizer(), db);

    private static UpgradeEvaluationService Evaluation(MakiDbContext db) => new(db, TestQuality.Create());

    private SettingsService Settings() => new(_db.ScopeFactory());

    [Fact]
    public void A_candidate_is_never_scored_on_the_current_files_name()
    {
        var penalty = new QualityFormat
        {
            Id = 1, Name = "LowQ",
            Conditions = [new FormatCondition(FormatConditionType.ReleaseNameMatches, @"\[LowQ\]", Required: true, Negate: false)]
        };
        var profile = new UpgradeProfile { Name = "P", FormatScores = [new FormatScore(1, -50)] };
        UpgradeProfileDefaults.Normalise(profile);
        var evaluator = new UpgradeEvaluator(profile, [penalty], TestQuality.Create());

        var candidate = evaluator.CandidateFor("Somewhere", null, null, "[LowQ] Series c001.cbz", 20, 1200, "jpg", null, "en");

        Assert.Null(candidate.ReleaseName);
        Assert.Equal(0, evaluator.Score(candidate).Score);
    }

    private static SeriesController Series(MakiDbContext db) =>
        new(new TestLocalizer(), db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);

    private SettingsController Settings(MakiDbContext db) => new(
        localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(),
        settings: new SettingsService(_db.ScopeFactory()), naming: null!, flareSolverr: null!, indexers: null!,
        torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!,
        mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
        embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
        recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
        readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
        modelSwitcher: null!, db: db, updateCheck: null!, currentUser: new TestCurrentUser(1),
        userSettings: null!, kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
        logger: NullLogger<SettingsController>.Instance);

    private static UpgradeProfileWriteDto ProfileBody(
        string name = "Strict", string cutoff = "official", List<ProfileTierDto>? tiers = null,
        List<FormatScoreDto>? scores = null, int minScoreDelta = 1, int pageTolerance = 10,
        int upgradeUntilScore = 0) =>
        new(name, tiers ?? [], cutoff, true, minScoreDelta, upgradeUntilScore, scores ?? [], pageTolerance, true);

    [Fact]
    public async Task A_negative_upgrade_until_score_is_rejected_on_create_and_update()
    {
        var id = SeedProfile("Existing");
        using var db = _db.NewContext();

        var created = await Profiles(db).Create(ProfileBody(upgradeUntilScore: -1), default);
        var updated = await Profiles(db).Update(id, ProfileBody(name: "Existing", upgradeUntilScore: -5), default);

        Assert.Equal("error.upgrades.upgradeUntilScoreRange", Code(created));
        Assert.Equal("error.upgrades.upgradeUntilScoreRange", Code(updated));
        using var check = _db.NewContext();
        var stored = Assert.Single(check.UpgradeProfiles.ToList());
        Assert.Equal((0, 1), (stored.UpgradeUntilScore, stored.Version));
    }

    private static QualityFormatWriteDto FormatBody(string name = "Wide", params FormatConditionDto[] conditions) =>
        new(name, conditions.Length == 0 ? [new FormatConditionDto("minWidth", "1400", true, false)] : [.. conditions]);

    private static T Value<T>(IActionResult result) => result switch
    {
        ObjectResult { Value: T value } => value,
        _ => throw new Xunit.Sdk.XunitException($"Unexpected result {result}")
    };

    private static string Code(IActionResult result) =>
        JsonSerializer.SerializeToElement(((ObjectResult)result).Value).GetProperty("code").GetString()!;

    private int SeedProfile(string name = "Profile", QualityTier cutoff = QualityTier.Official,
        List<FormatScore>? scores = null, int upgradeUntilScore = 0)
    {
        using var db = _db.NewContext();
        var profile = new UpgradeProfile
        {
            Name = name, Cutoff = cutoff, FormatScores = scores ?? [], UpgradeUntilScore = upgradeUntilScore
        };
        UpgradeProfileDefaults.Normalise(profile);
        db.UpgradeProfiles.Add(profile);
        db.SaveChanges();
        return profile.Id;
    }

    private int SeedFormat(string name, params FormatCondition[] conditions)
    {
        using var db = _db.NewContext();
        var format = new QualityFormat { Name = name, Conditions = [.. conditions] };
        db.QualityFormats.Add(format);
        db.SaveChanges();
        return format.Id;
    }

    private int SeedFile(int seriesId, decimal number, QualityTier tier, bool measured = true, int width = 1000)
    {
        using var db = _db.NewContext();
        var file = new ChapterFile
        {
            SeriesId = seriesId,
            RelativePath = $"Series/{number}.cbz",
            SourceName = "import",
            Size = 10_000_000,
            Tier = tier,
            PageCount = measured ? 20 : null,
            MedianWidth = measured ? width : null,
            ImageFormat = measured ? "jpg" : null,
            MeasuredAtUtc = measured ? DateTime.UtcNow : null,
            DateAdded = DateTime.UtcNow
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = number, NumberRaw = number.ToString(), ChapterFileId = file.Id });
        db.SaveChanges();
        return file.Id;
    }

    [Fact]
    public async Task Create_normalises_tiers_and_returns_201()
    {
        using var db = _db.NewContext();

        var result = await Profiles(db).Create(
            ProfileBody(tiers: [new("scanlator", true), new("official", true), new("scanlator", false)]), default);

        Assert.Equal(201, ((ObjectResult)result).StatusCode);
        var dto = Value<UpgradeProfileDto>(result);
        Assert.Equal(["scanlator", "official", "volume", "aggregator", "unknown"], dto.Tiers.Select(t => t.Tier));
        Assert.Equal("official", dto.Cutoff);
        Assert.Equal(1, dto.Version);
    }

    [Fact]
    public async Task Update_bumps_the_version_and_list_reports_series_counts()
    {
        var id = SeedProfile("Old");
        _db.SeedSeries(configure: s => s.UpgradeProfileId = id);
        using var db = _db.NewContext();

        var updated = Value<UpgradeProfileDto>(await Profiles(db).Update(id, ProfileBody(name: "New"), default));
        var listed = Assert.Single(Value<IEnumerable<UpgradeProfileDto>>(await Profiles(db).List(default)));

        Assert.Equal(2, updated.Version);
        Assert.Equal("New", listed.Name);
        Assert.Equal(1, listed.SeriesCount);
    }

    [Fact]
    public async Task A_duplicate_name_is_a_conflict_whatever_its_case()
    {
        SeedProfile("Strict");
        using var db = _db.NewContext();

        var result = await Profiles(db).Create(ProfileBody(name: "STRICT"), default);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("error.upgrades.profileNameTaken", Code(result));
    }

    [Fact]
    public async Task Validation_rejects_a_disallowed_cutoff_bad_ranges_and_unknown_formats()
    {
        using var db = _db.NewContext();
        var controller = Profiles(db);

        var cutoff = await controller.Create(ProfileBody(tiers: [new("official", false)]), default);
        var delta = await controller.Create(ProfileBody(minScoreDelta: -1), default);
        var drop = await controller.Create(ProfileBody() with { MaxTierScoreDrop = -1 }, default);
        var tolerance = await controller.Create(ProfileBody(pageTolerance: 101), default);
        var format = await controller.Create(ProfileBody(scores: [new(999, 5)]), default);
        var tier = await controller.Create(ProfileBody(cutoff: "legendary"), default);

        Assert.Equal("error.upgrades.cutoffNotAllowed", Code(cutoff));
        Assert.Equal("error.upgrades.minScoreDeltaRange", Code(delta));
        Assert.Equal("error.upgrades.maxTierScoreDropRange", Code(drop));
        Assert.Equal("error.upgrades.pageToleranceRange", Code(tolerance));
        Assert.Equal("error.upgrades.formatNotFound", Code(format));
        Assert.Equal("error.upgrades.unknownTier", Code(tier));
        Assert.Empty(db.UpgradeProfiles);
    }

    [Fact]
    public async Task Delete_refuses_a_profile_a_series_uses()
    {
        var id = SeedProfile();
        _db.SeedSeries(configure: s => s.UpgradeProfileId = id);
        using var db = _db.NewContext();

        var result = await Profiles(db).Delete(id, default);

        Assert.Equal("error.upgrades.profileInUse", Code(result));
        Assert.Equal(409, ((ObjectResult)result).StatusCode);
    }

    [Fact]
    public async Task Delete_refuses_the_default_profile_and_removes_an_unused_one()
    {
        var used = SeedProfile("Default");
        var unused = SeedProfile("Spare");
        _db.SetConfig((SettingKeys.UpgradesDefaultProfileId, used.ToString()));
        using var db = _db.NewContext();

        var refused = await Profiles(db).Delete(used, default);
        var deleted = await Profiles(db).Delete(unused, default);

        Assert.Equal("error.upgrades.profileInUse", Code(refused));
        Assert.IsType<NoContentResult>(deleted);
        Assert.Equal(["Default"], db.UpgradeProfiles.Select(p => p.Name));
    }

    [Fact]
    public async Task Format_validation_rejects_bad_regex_bad_numbers_empty_lists_and_duplicates()
    {
        SeedFormat("Taken", new FormatCondition(FormatConditionType.MinPages, "1", true, false));
        using var db = _db.NewContext();
        var controller = Formats(db);

        var regex = await controller.Create(FormatBody("A", new FormatConditionDto("groupMatches", "([", true, false)), default);
        var number = await controller.Create(FormatBody("B", new FormatConditionDto("minWidth", "-5", true, false)), default);
        var empty = await controller.Create(new QualityFormatWriteDto("C", []), default);
        var taken = await controller.Create(FormatBody("taken"), default);
        var created = await controller.Create(
            FormatBody("D", new FormatConditionDto("releaseNameMatches", "digital", false, true)), default);

        Assert.Equal("error.upgrades.invalidRegex", Code(regex));
        Assert.Equal("error.upgrades.invalidNumber", Code(number));
        Assert.Equal("error.upgrades.conditionsRequired", Code(empty));
        Assert.Equal("error.upgrades.formatNameTaken", Code(taken));
        var dto = Value<QualityFormatDto>(created);
        Assert.Equal("releaseNameMatches", Assert.Single(dto.Conditions).Type);
    }

    [Fact]
    public async Task Deleting_a_format_removes_it_from_profile_scores_and_bumps_their_version()
    {
        var wide = SeedFormat("Wide", new FormatCondition(FormatConditionType.MinWidth, "1400", true, false));
        var png = SeedFormat("Png", new FormatCondition(FormatConditionType.ImageFormatIs, "png", true, false));
        var scoring = SeedProfile("Scoring", scores: [new(wide, 10), new(png, 3)]);
        var other = SeedProfile("Other", scores: [new(png, 3)]);
        using var db = _db.NewContext();

        Assert.IsType<NoContentResult>(await Formats(db).Delete(wide, default));

        using var check = _db.NewContext();
        var profiles = check.UpgradeProfiles.ToDictionary(p => p.Id);
        Assert.Equal([new FormatScore(png, 3)], profiles[scoring].FormatScores);
        Assert.Equal(2, profiles[scoring].Version);
        Assert.Equal(1, profiles[other].Version);
        Assert.Equal(["Png"], check.QualityFormats.Select(f => f.Name));
    }

    [Fact]
    public async Task Editing_a_formats_conditions_bumps_every_profile_scoring_it_and_a_rename_bumps_none()
    {
        var wide = SeedFormat("Wide", new FormatCondition(FormatConditionType.MinWidth, "1400", true, false));
        var png = SeedFormat("Png", new FormatCondition(FormatConditionType.ImageFormatIs, "png", true, false));
        var first = SeedProfile("First", scores: [new(wide, 10)]);
        var second = SeedProfile("Second", scores: [new(wide, 5), new(png, 3)]);
        var other = SeedProfile("Other", scores: [new(png, 3)]);

        using (var db = _db.NewContext())
        {
            Value<QualityFormatDto>(await Formats(db).Update(wide, FormatBody("Wider", new FormatConditionDto("minWidth", "1400", true, false)), default));
        }

        using (var check = _db.NewContext())
        {
            Assert.All(check.UpgradeProfiles.ToList(), p => Assert.Equal(1, p.Version));
        }

        using (var db = _db.NewContext())
        {
            Value<QualityFormatDto>(await Formats(db).Update(wide, FormatBody("Wider", new FormatConditionDto("minWidth", "1600", true, false)), default));
        }

        using var after = _db.NewContext();
        var profiles = after.UpgradeProfiles.ToDictionary(p => p.Id, p => p.Version);
        Assert.Equal((2, 2, 1), (profiles[first], profiles[second], profiles[other]));
    }

    [Fact]
    public async Task Settings_default_must_reference_an_existing_profile()
    {
        var id = SeedProfile();
        using var db = _db.NewContext();
        var controller = Settings(db);

        var rejected = await controller.SetUpgrades(new SettingsController.UpgradeSettings(true, id + 100), default);
        var accepted = await controller.SetUpgrades(new SettingsController.UpgradeSettings(true, id), default);
        var read = Value<SettingsController.UpgradeSettings>(await controller.GetUpgrades(default));
        await controller.SetUpgrades(new SettingsController.UpgradeSettings(false, null), default);
        var cleared = Value<SettingsController.UpgradeSettings>(await controller.GetUpgrades(default));

        Assert.Equal("error.upgrades.profileNotFound", Code(rejected));
        Assert.IsType<OkObjectResult>(accepted);
        Assert.Equal(new SettingsController.UpgradeSettings(true, id), read);
        Assert.Equal(new SettingsController.UpgradeSettings(false, null), cleared);
    }

    [Fact]
    public async Task Unread_only_survives_a_save_and_turns_off_again()
    {
        using var db = _db.NewContext();
        var controller = Settings(db);

        Assert.False(Value<SettingsController.UpgradeSettings>(await controller.GetUpgrades(default)).UnreadOnly);
        await controller.SetUpgrades(new SettingsController.UpgradeSettings(true, null) { UnreadOnly = true }, default);
        Assert.True(Value<SettingsController.UpgradeSettings>(await controller.GetUpgrades(default)).UnreadOnly);
        await controller.SetUpgrades(new SettingsController.UpgradeSettings(true, null), default);
        Assert.False(Value<SettingsController.UpgradeSettings>(await controller.GetUpgrades(default)).UnreadOnly);
    }

    [Fact]
    public async Task Series_pin_accepts_an_existing_profile_clears_with_null_and_rejects_an_unknown_one()
    {
        var id = SeedProfile();
        var seriesId = _db.SeedSeries();
        using var db = _db.NewContext();
        var controller = Series(db);

        var rejected = await controller.SetUpgradeProfile(seriesId, new(id + 100), default);
        Assert.Equal("error.upgrades.profileNotFound", Code(rejected));

        Assert.IsType<OkObjectResult>(await controller.SetUpgradeProfile(seriesId, new(id), default));
        using (var check = _db.NewContext())
        {
            Assert.Equal(id, check.Series.Single().UpgradeProfileId);
            Assert.Equal(id, SeriesDto.FromEntity(check.Series.Single()).UpgradeProfileId);
        }

        Assert.IsType<OkObjectResult>(await controller.SetUpgradeProfile(seriesId, new(null), default));
        using var cleared = _db.NewContext();
        Assert.Null(cleared.Series.Single().UpgradeProfileId);
    }

    [Fact]
    public async Task Bulk_pin_sets_and_clears_many_series_at_once_and_rejects_an_unknown_profile()
    {
        var id = SeedProfile();
        var first = _db.SeedSeries("First");
        var second = _db.SeedSeries("Second");
        using var db = _db.NewContext();
        var controller = Series(db);

        var rejected = await controller.SetUpgradeProfileBulk(new([first, second], id + 100), default);
        var set = await controller.SetUpgradeProfileBulk(new([first, second, 999_999], id), default);

        Assert.Equal("error.upgrades.profileNotFound", Code(rejected));
        var body = ((OkObjectResult)set).Value!;
        Assert.Equal(2, body.GetType().GetProperty("updated")!.GetValue(body));
        using (var check = _db.NewContext())
        {
            Assert.All(check.Series.ToList(), s => Assert.Equal(id, s.UpgradeProfileId));
        }

        await controller.SetUpgradeProfileBulk(new([first], null), default);
        using var cleared = _db.NewContext();
        Assert.Null(cleared.Series.Single(s => s.Id == first).UpgradeProfileId);
        Assert.Equal(id, cleared.Series.Single(s => s.Id == second).UpgradeProfileId);
    }

    [Fact]
    public async Task Adding_a_series_rejects_an_unknown_profile_before_creating_anything()
    {
        using var db = _db.NewContext();

        var result = await Series(db).Add(
            new AddSeriesRequest("123", 1, ClientMutationId: Guid.NewGuid(), UpgradeProfileId: 42), default);

        Assert.Equal("error.upgrades.profileNotFound", Code(result));
    }

    [Fact]
    public async Task Cutoff_unmet_skips_unmeasured_files_met_files_and_series_without_a_profile()
    {
        var profile = SeedProfile("Strict", QualityTier.Official);
        var pinned = _db.SeedSeries("Pinned", configure: s => s.UpgradeProfileId = profile);
        var unpinned = _db.SeedSeries("Unpinned");
        var low = SeedFile(pinned, 2, QualityTier.Aggregator);
        SeedFile(pinned, 1, QualityTier.Official);
        SeedFile(pinned, 3, QualityTier.Aggregator, measured: false);
        SeedFile(unpinned, 1, QualityTier.Aggregator);
        using var db = _db.NewContext();

        var page = await Evaluation(db).CutoffUnmetAsync(null, 1, 50, default);
        var summary = await Evaluation(db).SummaryAsync(default);

        var row = Assert.Single(page.Rows);
        Assert.Equal(low, row.FileId);
        Assert.Equal(2m, row.ChapterNumber);
        Assert.Equal("official", row.Cutoff);
        Assert.Equal("Strict", row.ProfileName);
        Assert.False(row.Quality.CutoffMet);
        Assert.Equal(0, row.Quality.Score);
        Assert.Equal(new UpgradeSummaryDto(true), summary);
    }

    [Fact]
    public async Task Cutoff_unmet_falls_back_to_the_default_profile_and_sorts_by_title_then_chapter()
    {
        var wide = SeedFormat("Wide", new FormatCondition(FormatConditionType.MinWidth, "1400", true, false));
        var profile = SeedProfile("Default", QualityTier.Scanlator, scores: [new(wide, 10)], upgradeUntilScore: 10);
        _db.SetConfig((SettingKeys.UpgradesDefaultProfileId, profile.ToString()));
        var zeta = _db.SeedSeries("Zeta");
        var alpha = _db.SeedSeries("Alpha");
        SeedFile(zeta, 1, QualityTier.Aggregator);
        SeedFile(alpha, 5, QualityTier.Scanlator, width: 1000);
        SeedFile(alpha, 4, QualityTier.Scanlator, width: 1600);
        SeedFile(alpha, 2, QualityTier.Aggregator, width: 1600);
        using var db = _db.NewContext();

        var page = await Evaluation(db).CutoffUnmetAsync(null, 1, 2, default);

        Assert.Equal(3, page.Total);
        Assert.Equal([("Alpha", 2m), ("Alpha", 5m)], page.Rows.Select(r => (r.SeriesTitle, r.ChapterNumber!.Value)));
        Assert.Equal(10, page.Rows[0].Quality.Score);
        var second = await Evaluation(db).CutoffUnmetAsync(null, 2, 2, default);
        Assert.Equal("Zeta", Assert.Single(second.Rows).SeriesTitle);
        var onlyZeta = await Evaluation(db).CutoffUnmetAsync(zeta, 1, 50, default);
        Assert.Equal(1, onlyZeta.Total);
    }

    private async Task<UpgradePreviewDto> Preview(MakiDbContext db, UpgradeProfileWriteDto body, int? id) =>
        Value<UpgradePreviewDto>(await Profiles(db).Preview(body, id, Evaluation(db), default));

    private static UpgradeProfileWriteDto BodyOf(UpgradeProfile p) => new(
        p.Name, [.. p.Tiers.Select(t => new ProfileTierDto(QualityNames.Tier(t.Tier), t.Allowed, t.Grouped))],
        QualityNames.Tier(p.Cutoff), p.UpgradesEnabled, p.MinScoreDelta, p.UpgradeUntilScore,
        [.. p.FormatScores.Select(f => new FormatScoreDto(f.FormatId, f.Score))], p.PageTolerancePercent,
        p.AllowReplacingUnknown, p.ResolutionWeight, p.CompressionWeight, p.Description, p.MaxTierScoreDrop);

    [Fact]
    public async Task Preview_of_the_saved_default_counts_what_cutoff_unmet_lists()
    {
        var wide = SeedFormat("Wide", new FormatCondition(FormatConditionType.MinWidth, "1400", true, false));
        var profile = SeedProfile("Default", QualityTier.Scanlator, scores: [new(wide, 10)], upgradeUntilScore: 10);
        _db.SetConfig((SettingKeys.UpgradesDefaultProfileId, profile.ToString()));
        var alpha = _db.SeedSeries("Alpha");
        var zeta = _db.SeedSeries("Zeta");
        SeedFile(alpha, 1, QualityTier.Aggregator);
        SeedFile(alpha, 2, QualityTier.Scanlator, width: 1000);
        SeedFile(alpha, 3, QualityTier.Scanlator, width: 1600);
        SeedFile(alpha, 4, QualityTier.Aggregator, measured: false);
        SeedFile(zeta, 1, QualityTier.Unknown);
        var protectedFile = SeedFile(zeta, 2, QualityTier.Aggregator);
        using (var setup = _db.NewContext())
        {
            setup.ChapterFiles.Single(f => f.Id == protectedFile).Trusted = true;
            setup.SaveChanges();
        }

        using var db = _db.NewContext();
        var body = BodyOf(db.UpgradeProfiles.Single());
        var preview = await Preview(db, body, profile);
        var listed = await Evaluation(db).CutoffUnmetAsync(null, 1, 50, default);

        Assert.Equal(3, listed.Total);
        Assert.Equal((2, 1, 3, 0, 1, 1),
            (preview.SeriesCount, preview.GoodEnough, preview.ToGo, preview.KeptUnknown, preview.Trusted, preview.Unmeasured));
        Assert.Equal([("volume", 0), ("official", 0), ("scanlator", 2), ("aggregator", 3), ("unknown", 1)],
            preview.Tiers.Select(t => (t.Tier, t.Files)));
        // One of each kind first, and no target for a file whose kind already does.
        Assert.Equal([("Alpha", 1m, "aggregator", "scanlator"), ("Zeta", 1m, "unknown", "scanlator")],
            preview.Examples.Select(e => (e.SeriesTitle, e.ChapterNumber!.Value, e.Tier, e.Target!)));

        var leavesUnknown = await Preview(db, body with { AllowReplacingUnknown = false }, profile);
        Assert.Equal((2, 1), (leavesUnknown.ToGo, leavesUnknown.KeptUnknown));
    }

    [Fact]
    public async Task Preview_names_no_target_when_only_the_score_is_short()
    {
        var profile = SeedProfile("Never satisfied", QualityTier.Official, upgradeUntilScore: 10000);
        var series = _db.SeedSeries("Pinned", configure: s => s.UpgradeProfileId = profile);
        SeedFile(series, 1, QualityTier.Official);
        using var db = _db.NewContext();

        var preview = await Preview(db, BodyOf(db.UpgradeProfiles.Single()), profile);

        var example = Assert.Single(preview.Examples);
        Assert.Equal(("official", null, 0), (example.Tier, example.Target, example.Score));
    }

    [Fact]
    public async Task Preview_covers_only_the_series_of_the_profile_and_an_unused_one_counts_as_the_default()
    {
        var pinnedProfile = SeedProfile("Pinned", QualityTier.Official);
        var defaultProfile = SeedProfile("Default", QualityTier.Official);
        var spare = SeedProfile("Spare", QualityTier.Official);
        _db.SetConfig((SettingKeys.UpgradesDefaultProfileId, defaultProfile.ToString()));
        var pinned = _db.SeedSeries("Pinned", configure: s => s.UpgradeProfileId = pinnedProfile);
        var follower = _db.SeedSeries("Follower");
        SeedFile(pinned, 1, QualityTier.Aggregator);
        SeedFile(follower, 1, QualityTier.Aggregator);
        SeedFile(follower, 2, QualityTier.Scanlator);
        using var db = _db.NewContext();

        async Task<(int, int)> Counted(int? id)
        {
            var p = await Preview(db, ProfileBody(name: ""), id);
            return (p.SeriesCount, p.ToGo);
        }

        Assert.Equal((1, 1), await Counted(pinnedProfile));
        Assert.Equal((1, 2), await Counted(defaultProfile));
        Assert.Equal((0, 2), await Counted(spare));
        Assert.Equal((0, 2), await Counted(null));
        Assert.Equal((0, 2), await Counted(999));
    }

    [Fact]
    public async Task Preview_checks_the_rules_and_changes_nothing()
    {
        var id = SeedProfile("Strict", QualityTier.Official);
        using var db = _db.NewContext();

        var refused = await Profiles(db).Preview(ProfileBody(pageTolerance: 101), id, Evaluation(db), default);
        await Preview(db, ProfileBody(name: "Other", cutoff: "aggregator", minScoreDelta: 7), id);

        Assert.Equal("error.upgrades.pageToleranceRange", Code(refused));
        Assert.False(db.ChangeTracker.HasChanges());
        using var check = _db.NewContext();
        var stored = Assert.Single(check.UpgradeProfiles.ToList());
        Assert.Equal(("Strict", QualityTier.Official, 1, 1), (stored.Name, stored.Cutoff, stored.MinScoreDelta, stored.Version));
    }

    [Fact]
    public async Task Preview_leaves_out_series_the_caller_cannot_see()
    {
        var profile = SeedProfile("P", QualityTier.Official);
        var visible = _db.SeedSeries("Visible", configure: s => s.UpgradeProfileId = profile);
        var hidden = _db.SeedSeries("Hidden", configure: s => s.UpgradeProfileId = profile);
        SeedFile(visible, 1, QualityTier.Aggregator);
        SeedFile(hidden, 1, QualityTier.Aggregator);
        var reader = _db.SeedUser("reader", allRootFolders: false);
        using (var setup = _db.NewContext())
        {
            var rootFolderId = setup.Series.Single(s => s.Id == visible).RootFolderId;
            setup.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = rootFolderId });
            setup.SaveChanges();
        }

        using var db = _db.NewContext(reader, allRootFolders: false);
        var preview = await Preview(db, ProfileBody(), profile);

        Assert.Equal((1, 1), (preview.SeriesCount, preview.ToGo));
        Assert.Equal("Visible", Assert.Single(preview.Examples).SeriesTitle);
    }

    [Fact]
    public async Task Preview_sees_a_file_that_changed_since_the_last_one()
    {
        var profile = SeedProfile("P", QualityTier.Official);
        var series = _db.SeedSeries("S", configure: s => s.UpgradeProfileId = profile);
        var file = SeedFile(series, 1, QualityTier.Aggregator);
        SeedFile(series, 2, QualityTier.Aggregator);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        async Task<(int, int, int)> Counted(string cutoff)
        {
            using var db = _db.NewContext();
            var evaluation = new UpgradeEvaluationService(db, TestQuality.Create(), cache);
            var p = Value<UpgradePreviewDto>(await Profiles(db).Preview(ProfileBody(cutoff: cutoff), profile, evaluation, default));
            return (p.GoodEnough, p.ToGo, p.Trusted);
        }

        Assert.Equal((0, 2, 0), await Counted("official"));
        Assert.Equal((2, 0, 0), await Counted("aggregator"));
        using (var setup = _db.NewContext())
        {
            setup.ChapterFiles.Single(f => f.Id == file).Trusted = true;
            setup.SaveChanges();
        }

        Assert.Equal((0, 1, 1), await Counted("official"));
        SeedFile(series, 3, QualityTier.Aggregator);
        Assert.Equal((0, 2, 1), await Counted("official"));
    }

    [Fact]
    public async Task Saving_a_profile_as_it_was_read_keeps_every_value()
    {
        var format = SeedFormat("Wide", new FormatCondition(FormatConditionType.MinWidth, "1400", true, false));
        int id;
        using (var setup = _db.NewContext())
        {
            // The cutoff in the middle of a tie, a tie of three and a kind that isn't allowed above it.
            var profile = new UpgradeProfile
            {
                Name = "Tied", Description = "Note", Cutoff = QualityTier.Scanlator, UpgradesEnabled = true,
                MinScoreDelta = 0, MaxTierScoreDrop = null, UpgradeUntilScore = 10000,
                FormatScores = [new FormatScore(format, -100)], ResolutionWeight = 3, CompressionWeight = 4,
                PageTolerancePercent = 0, AllowReplacingUnknown = false,
                Tiers =
                [
                    new(QualityTier.Volume, false), new(QualityTier.Official, true),
                    new(QualityTier.Scanlator, true, Grouped: true), new(QualityTier.Aggregator, true, Grouped: true),
                    new(QualityTier.Unknown, false)
                ]
            };
            setup.UpgradeProfiles.Add(profile);
            setup.SaveChanges();
            id = profile.Id;
        }

        using var db = _db.NewContext();
        var before = UpgradeProfileDto.From(db.UpgradeProfiles.AsNoTracking().Single(), 0);
        await Profiles(db).Update(id, BodyOf(db.UpgradeProfiles.AsNoTracking().Single()), default);

        using var check = _db.NewContext();
        var after = UpgradeProfileDto.From(check.UpgradeProfiles.Single(), 0);
        Assert.Equal(JsonSerializer.Serialize(before with { Version = 2 }), JsonSerializer.Serialize(after));
    }

    [Fact]
    public async Task Cutoff_unmet_reuses_its_evaluation_until_the_library_changes()
    {
        var profile = SeedProfile("Strict", QualityTier.Official);
        var pinned = _db.SeedSeries("Pinned", configure: s => s.UpgradeProfileId = profile);
        var low = SeedFile(pinned, 1, QualityTier.Aggregator);
        SeedFile(pinned, 2, QualityTier.Aggregator);
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(
            new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

        using (var db = _db.NewContext())
        {
            Assert.Equal(2, (await new UpgradeEvaluationService(db, TestQuality.Create(), cache)
                .CutoffUnmetAsync(null, 1, 50, default)).Total);
            Assert.Equal(2, (await new UpgradeEvaluationService(db, TestQuality.Create(), cache)
                .CutoffUnmetAsync(null, 2, 1, default)).Total);
        }

        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Single(f => f.Id == low).Trusted = true;
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            var page = await new UpgradeEvaluationService(db, TestQuality.Create(), cache)
                .CutoffUnmetAsync(null, 1, 50, default);
            Assert.Equal(1, page.Total);
            Assert.DoesNotContain(page.Rows, r => r.FileId == low);
        }
    }

    [Fact]
    public async Task Cutoff_unmet_hides_series_in_root_folders_the_caller_cannot_see()
    {
        var profile = SeedProfile();
        var visible = _db.SeedSeries("Visible", configure: s => s.UpgradeProfileId = profile);
        var hidden = _db.SeedSeries("Hidden", configure: s => s.UpgradeProfileId = profile);
        SeedFile(visible, 1, QualityTier.Aggregator);
        SeedFile(hidden, 1, QualityTier.Aggregator);
        var reader = _db.SeedUser("reader", allRootFolders: false);
        using (var setup = _db.NewContext())
        {
            var rootFolderId = setup.Series.Single(s => s.Id == visible).RootFolderId;
            setup.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = rootFolderId });
            setup.SaveChanges();
        }

        using var db = _db.NewContext(reader, allRootFolders: false);
        var page = await Evaluation(db).CutoffUnmetAsync(null, 1, 50, default);

        Assert.Equal(["Visible"], page.Rows.Select(r => r.SeriesTitle));
    }

    [Fact]
    public async Task Cutoff_unmet_is_empty_and_unconfigured_when_nothing_resolves_to_a_profile()
    {
        SeedProfile();
        var seriesId = _db.SeedSeries();
        SeedFile(seriesId, 1, QualityTier.Aggregator);
        using var db = _db.NewContext();

        var page = await Evaluation(db).CutoffUnmetAsync(null, 1, 50, default);
        var summary = await Evaluation(db).SummaryAsync(default);

        Assert.Empty(page.Rows);
        Assert.Equal(new UpgradeSummaryDto(false), summary);
    }

    [Fact]
    public async Task Chapter_list_fills_score_and_cutoff_only_for_measured_files_under_a_profile()
    {
        var profile = SeedProfile(cutoff: QualityTier.Official);
        var pinned = _db.SeedSeries("Pinned", configure: s => s.UpgradeProfileId = profile);
        var plain = _db.SeedSeries("Plain");
        SeedFile(pinned, 1, QualityTier.Aggregator);
        SeedFile(pinned, 2, QualityTier.Aggregator, measured: false);
        SeedFile(plain, 1, QualityTier.Aggregator);
        using var db = _db.NewContext();
        var controller = ChapterController(db);

        var pinnedRows = Qualities(await controller.List(pinned, Evaluation(db), Settings(), default));
        var plainRows = Qualities(await controller.List(plain, Evaluation(db), Settings(), default));

        Assert.Equal([(0, false), (null, null)], pinnedRows.Select(q => (q.Score, q.CutoffMet)));
        Assert.Equal([(null, null)], plainRows.Select(q => (q.Score, q.CutoffMet)));
    }

    [Fact]
    public async Task Chapter_list_scores_formats_under_the_default_profile()
    {
        var wide = SeedFormat("Wide", new FormatCondition(FormatConditionType.MinWidth, "1400", true, false));
        SeedFormat("Unscored", new FormatCondition(FormatConditionType.MinPages, "1", true, false));
        var profile = SeedProfile(cutoff: QualityTier.Aggregator, scores: [new(wide, 7)], upgradeUntilScore: 7);
        _db.SetConfig((SettingKeys.UpgradesDefaultProfileId, profile.ToString()));
        var seriesId = _db.SeedSeries();
        SeedFile(seriesId, 1, QualityTier.Aggregator, width: 1600);
        SeedFile(seriesId, 2, QualityTier.Aggregator, width: 800);
        using var db = _db.NewContext();

        var rows = Qualities(await ChapterController(db).List(seriesId, Evaluation(db), Settings(), default));

        Assert.Equal([(7, true), (0, false)], rows.Select(q => (q.Score, q.CutoffMet)));
    }

    private static List<ChapterFileQualityDto> Qualities(IActionResult result) =>
        [.. ((IEnumerable<object>)((OkObjectResult)result).Value!)
            .Select(row => (ChapterFileQualityDto)row.GetType().GetProperty("FileQuality")!.GetValue(row)!)];

    private ChapterController ChapterController(MakiDbContext db) => new(
        new TestLocalizer(),
        db,
        new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
        new SourceRegistry([]),
        new SourceAvailability(new FakeAppSettings(), new SourceRegistry([])),
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(),
            new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance),
        new TestCurrentUser(1),
        NullLogger<ChapterController>.Instance);

    [Fact]
    public async Task Seeding_runs_once_and_does_not_come_back_after_the_profiles_are_deleted()
    {
        using (var db = _db.NewContext())
        {
            var seeder = new UpgradeProfileSeeder(db, NullLogger<UpgradeProfileSeeder>.Instance);
            await seeder.RunOnceAsync();
            await seeder.RunOnceAsync();
        }

        using (var db = _db.NewContext())
        {
            var profiles = db.UpgradeProfiles.ToDictionary(p => p.Name);
            Assert.Equal(2, db.QualityFormats.Count());
            Assert.Equal(
                [UpgradeProfileSeeder.BestCopyFromAnySource, UpgradeProfileSeeder.NeverUpgrade,
                    UpgradeProfileSeeder.ReplaceAggregatorCopies, UpgradeProfileSeeder.UpgradeToVolumes,
                    UpgradeProfileSeeder.UpgradeToOfficial],
                profiles.Keys.Order());
            Assert.False(profiles[UpgradeProfileSeeder.NeverUpgrade].UpgradesEnabled);
            Assert.Equal(QualityTier.Scanlator, profiles[UpgradeProfileSeeder.ReplaceAggregatorCopies].Cutoff);
            Assert.Equal(QualityTier.Official, profiles[UpgradeProfileSeeder.UpgradeToOfficial].Cutoff);
            Assert.Equal(QualityTier.Volume, profiles[UpgradeProfileSeeder.UpgradeToVolumes].Cutoff);
            var anySource = profiles[UpgradeProfileSeeder.BestCopyFromAnySource];
            Assert.Equal(UpgradeProfileSeeder.NeverStopScore, anySource.UpgradeUntilScore);
            Assert.Equal(
                QualityScorer.Rank(anySource, QualityTier.Official), QualityScorer.Rank(anySource, QualityTier.Aggregator));
            Assert.True(QualityScorer.Rank(anySource, QualityTier.Volume) > QualityScorer.Rank(anySource, QualityTier.Official));
            var scores = profiles[UpgradeProfileSeeder.NeverUpgrade].FormatScores;
            Assert.Equal(2, scores.Count);
            Assert.All(profiles.Values, p =>
            {
                Assert.False(string.IsNullOrWhiteSpace(p.Description));
                Assert.Equal(scores, p.FormatScores);
                Assert.False(p.AllowReplacingUnknown);
                Assert.Equal(UpgradeProfileSeeder.MeasuredWeight, p.ResolutionWeight);
                Assert.Equal(UpgradeProfileSeeder.MeasuredWeight, p.CompressionWeight);
                Assert.Equal(UpgradeProfileDefaults.DefaultOrder, p.Tiers.Select(t => t.Tier));
            });
            Assert.Equal(anySource.Id.ToString(), db.AppConfig.Single(c => c.Key == SettingKeys.UpgradesDefaultProfileId).Value);

            db.UpgradeProfiles.RemoveRange(profiles.Values);
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            await new UpgradeProfileSeeder(db, NullLogger<UpgradeProfileSeeder>.Instance).RunOnceAsync();
            Assert.Empty(db.UpgradeProfiles);
        }
    }

    [Fact]
    public async Task Seeding_the_any_source_profile_keeps_a_default_the_admin_already_picked()
    {
        using (var db = _db.NewContext())
        {
            var mine = new UpgradeProfile { Name = "Mine", Cutoff = QualityTier.Official };
            db.UpgradeProfiles.Add(mine);
            db.SaveChanges();
            db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.UpgradesDefaultProfileId, Value = mine.Id.ToString() });
            db.SaveChanges();

            await new UpgradeProfileSeeder(db, NullLogger<UpgradeProfileSeeder>.Instance).RunOnceAsync();

            Assert.Contains(db.UpgradeProfiles.ToList(), p => p.Name == UpgradeProfileSeeder.BestCopyFromAnySource);
            Assert.Equal(mine.Id.ToString(), db.AppConfig.Single(c => c.Key == SettingKeys.UpgradesDefaultProfileId).Value);
        }
    }

    [Fact]
    public async Task Seeding_leaves_a_profile_or_format_whose_name_is_taken_alone()
    {
        using (var db = _db.NewContext())
        {
            db.QualityFormats.Add(new QualityFormat
            {
                Name = UpgradeProfileSeeder.RawOrMachineTranslated,
                Conditions = [new FormatCondition(FormatConditionType.ReleaseNameMatches, "RAW", true, false)]
            });
            db.UpgradeProfiles.Add(new UpgradeProfile { Name = UpgradeProfileSeeder.ReplaceAggregatorCopies, Cutoff = QualityTier.Official });
            db.SaveChanges();

            await new UpgradeProfileSeeder(db, NullLogger<UpgradeProfileSeeder>.Instance).RunOnceAsync();
        }

        using (var db = _db.NewContext())
        {
            var raw = Assert.Single(db.QualityFormats.ToList(), f => f.Name == UpgradeProfileSeeder.RawOrMachineTranslated);
            Assert.Equal("RAW", raw.Conditions[0].Value);
            var mine = Assert.Single(db.UpgradeProfiles.ToList(), p => p.Name == UpgradeProfileSeeder.ReplaceAggregatorCopies);
            Assert.Equal(QualityTier.Official, mine.Cutoff);
            Assert.Null(mine.Description);
            Assert.Contains(db.UpgradeProfiles.ToList(), p => p.Name == UpgradeProfileSeeder.UpgradeToOfficial &&
                p.FormatScores.Contains(new FormatScore(raw.Id, -100)));
        }
    }

    [Fact]
    public async Task Untouched_starters_from_the_previous_seed_are_renamed_and_edited_or_deleted_ones_are_left_alone()
    {
        using (var db = _db.NewContext())
        {
            var raw = new QualityFormat { Name = UpgradeProfileSeeder.RawOrMachineTranslated, Conditions = [new(FormatConditionType.MinPages, "1", true, false)] };
            var ripper = new QualityFormat { Name = UpgradeProfileSeeder.TrustedDigitalRipper, Conditions = [new(FormatConditionType.MinPages, "1", true, false)] };
            db.QualityFormats.AddRange(raw, ripper);
            db.SaveChanges();
            db.UpgradeProfiles.AddRange(
                new UpgradeProfile { Name = "Balanced", Cutoff = QualityTier.Scanlator, FormatScores = [new(raw.Id, -100)] },
                new UpgradeProfile { Name = "Official releases", Cutoff = QualityTier.Official, Version = 4 });
            db.AppConfig.Add(new AppConfigEntry { Key = UpgradeProfileSeeder.PreviousMarkerKey, Value = "x" });
            db.SaveChanges();

            await new UpgradeProfileSeeder(db, NullLogger<UpgradeProfileSeeder>.Instance).RunOnceAsync();
        }

        using (var db = _db.NewContext())
        {
            var profiles = db.UpgradeProfiles.ToDictionary(p => p.Name);
            Assert.Equal(
                [UpgradeProfileSeeder.BestCopyFromAnySource, "Official releases", UpgradeProfileSeeder.ReplaceAggregatorCopies],
                profiles.Keys.Order());
            var renamed = profiles[UpgradeProfileSeeder.ReplaceAggregatorCopies];
            Assert.NotNull(renamed.Description);
            Assert.Equal(2, renamed.FormatScores.Count);
            Assert.Equal(2, renamed.Version);
            Assert.Null(profiles["Official releases"].Description);
            Assert.Equal(2, db.QualityFormats.Count());
        }
    }

    [Fact]
    public async Task Starters_with_their_old_long_description_get_the_short_one_and_edited_text_stays()
    {
        const string oldVolumes =
            "Keeps upgrading until chapters are covered by a digital volume release. Needs Prowlarr and a torrent client. Volumes come out months after chapters, so ongoing series keep being checked, and a volume file takes over the single chapter files it covers.";
        using (var db = _db.NewContext())
        {
            db.UpgradeProfiles.AddRange(
                new UpgradeProfile { Name = UpgradeProfileSeeder.UpgradeToVolumes, Cutoff = QualityTier.Volume, Description = oldVolumes },
                new UpgradeProfile { Name = UpgradeProfileSeeder.NeverUpgrade, Cutoff = QualityTier.Aggregator, Description = "My own words." });
            db.AppConfig.AddRange(
                new AppConfigEntry { Key = UpgradeProfileSeeder.MarkerKey, Value = "x" },
                new AppConfigEntry { Key = UpgradeProfileSeeder.AnySourceMarkerKey, Value = "x" });
            db.SaveChanges();

            await new UpgradeProfileSeeder(db, NullLogger<UpgradeProfileSeeder>.Instance).RunOnceAsync();
        }

        using (var db = _db.NewContext())
        {
            var profiles = db.UpgradeProfiles.ToDictionary(p => p.Name);
            Assert.Equal("Needs an indexer and a torrent client. Volumes lag by months.",
                profiles[UpgradeProfileSeeder.UpgradeToVolumes].Description);
            Assert.Equal("My own words.", profiles[UpgradeProfileSeeder.NeverUpgrade].Description);
        }
    }

    [Fact]
    public async Task The_starter_profiles_rank_typical_files_by_what_they_are()
    {
        using var db = _db.NewContext();
        await new UpgradeProfileSeeder(db, NullLogger<UpgradeProfileSeeder>.Instance).RunOnceAsync();
        var profile = db.UpgradeProfiles.Single(p => p.Name == UpgradeProfileSeeder.UpgradeToVolumes);
        var formats = db.QualityFormats.ToList();

        int Score(string? releaseName, string? group, int width, double bitsPerPixel)
        {
            const int height = 1500, pages = 20;
            var size = (long)(bitsPerPixel * width * height / 8) * pages;
            var candidate = new QualityCandidate(
                QualityTier.Volume, null, null, group, releaseName, pages, width, "jpg", size, "en", height);
            return QualityScorer.Score(profile, formats, candidate).Score;
        }

        const int width = MeasuredQuality.ReferenceWidth;
        const double bpp = MeasuredQuality.ReferenceBitsPerPixel;
        var plain = Score("Some Series v01 (Digital).cbz", null, width, bpp);

        Assert.True(Score("Some Series v01 (Digital) (1r0n).cbz", "1r0n", width, bpp) > plain);
        Assert.True(Score("Some Series c012 (Raw).cbz", null, width, bpp) < plain);
        Assert.True(Score("Some Series c012 [MTL].cbz", null, width, bpp) < plain);
        Assert.True(Score(null, null, width * 2, bpp) > plain);
        Assert.True(Score(null, null, width / 2, bpp) < plain);
        Assert.True(Score(null, null, width, bpp * 2) > plain);
        Assert.True(Score(null, null, width, bpp / 2) < plain);

        var bestRaw = Score("Some Series c012 (Raw).cbz", null, MeasuredQuality.MaxWidth, MeasuredQuality.MaxBitsPerPixel);
        var worstClean = Score(null, null, MeasuredQuality.MinWidth, MeasuredQuality.MinBitsPerPixel);
        Assert.True(bestRaw < worstClean);
    }

    [Fact]
    public async Task Cutoff_unmet_scores_an_upscaled_file_at_the_width_it_was_made_from()
    {
        int profileId;
        using (var seed = _db.NewContext())
        {
            var profile = new UpgradeProfile { Name = "Width", Cutoff = QualityTier.Official, ResolutionWeight = 10 };
            UpgradeProfileDefaults.Normalise(profile);
            profile.ResolutionWeight = 10;
            seed.UpgradeProfiles.Add(profile);
            seed.SaveChanges();
            profileId = profile.Id;
        }

        var series = _db.SeedSeries("Upscaled", configure: s => s.UpgradeProfileId = profileId);
        var native = SeedFile(series, 1, QualityTier.Aggregator, width: 2000);
        var upscaled = SeedFile(series, 2, QualityTier.Aggregator, width: 2000);
        using (var seed = _db.NewContext())
        {
            seed.ChapterFiles.Single(f => f.Id == upscaled).UpscaleFactor = UpscaleDetector.Upscaled;
            seed.SaveChanges();
        }

        using var db = _db.NewContext();
        var page = await Evaluation(db).CutoffUnmetAsync(null, 1, 50, default);

        Assert.Equal(10, page.Rows.Single(r => r.FileId == native).Quality.Score);
        Assert.Equal(0, page.Rows.Single(r => r.FileId == upscaled).Quality.Score);
    }
}

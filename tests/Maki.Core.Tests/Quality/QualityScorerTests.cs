using Maki.Core.Entities;
using Maki.Core.Quality;
using Maki.Core.Sources;

namespace Maki.Core.Tests.Quality;

public class QualityScorerTests
{
    private static QualityCandidate Candidate(
        QualityTier tier = QualityTier.Aggregator,
        string? source = "mangadex",
        SourceKind? kind = SourceKind.Aggregator,
        string? group = "Some Group",
        string? releaseName = "Series 012.cbz",
        int? pages = 20,
        int? width = 1000,
        string? imageFormat = "jpg",
        long? size = 20_000_000,
        string? language = "en") =>
        new(tier, source, kind, group, releaseName, pages, width, imageFormat, size, language);

    private static QualityFormat Format(int id, params FormatCondition[] conditions) =>
        new() { Id = id, Name = $"f{id}", Conditions = [.. conditions] };

    private static FormatCondition Req(FormatConditionType type, string value, bool negate = false) =>
        new(type, value, Required: true, Negate: negate);

    private static FormatCondition Opt(FormatConditionType type, string value, bool negate = false) =>
        new(type, value, Required: false, Negate: negate);

    private static UpgradeProfile Profile(Action<UpgradeProfile>? configure = null)
    {
        var profile = new UpgradeProfile { UpgradesEnabled = true, Cutoff = QualityTier.Official };
        UpgradeProfileDefaults.Normalise(profile);
        configure?.Invoke(profile);
        return profile;
    }

    [Fact]
    public void Required_only_format_matches_when_every_condition_does()
    {
        var format = Format(1, Req(FormatConditionType.MinWidth, "900"), Req(FormatConditionType.MinPages, "10"));

        Assert.True(QualityScorer.Matches(format, Candidate()));
        Assert.False(QualityScorer.Matches(format, Candidate(pages: 5)));
    }

    [Fact]
    public void Optional_conditions_need_at_least_one_hit()
    {
        var format = Format(1,
            Req(FormatConditionType.MinWidth, "900"),
            Opt(FormatConditionType.ImageFormatIs, "png"),
            Opt(FormatConditionType.ImageFormatIs, "webp"));

        Assert.False(QualityScorer.Matches(format, Candidate(imageFormat: "jpg")));
        Assert.True(QualityScorer.Matches(format, Candidate(imageFormat: "webp")));
    }

    [Fact]
    public void A_failed_required_condition_beats_a_matching_optional_one()
    {
        var format = Format(1, Req(FormatConditionType.MinWidth, "1400"), Opt(FormatConditionType.ImageFormatIs, "jpg"));

        Assert.False(QualityScorer.Matches(format, Candidate(width: 1000)));
    }

    [Fact]
    public void Empty_condition_list_never_matches()
    {
        Assert.False(QualityScorer.Matches(Format(1), Candidate()));
    }

    [Fact]
    public void Negate_inverts_a_known_attribute()
    {
        var format = Format(1, Req(FormatConditionType.SourceIs, "mangadex", negate: true));

        Assert.False(QualityScorer.Matches(format, Candidate(source: "mangadex")));
        Assert.True(QualityScorer.Matches(format, Candidate(source: "mangaplus")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_null_attribute_never_matches_negated_or_not(bool negate)
    {
        var width = Format(1, Req(FormatConditionType.MinWidth, "100", negate));
        var group = Format(2, Req(FormatConditionType.GroupMatches, "x", negate));

        Assert.False(QualityScorer.Matches(width, Candidate(width: null)));
        Assert.False(QualityScorer.Matches(group, Candidate(group: null)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Invalid_regex_and_unparsable_numbers_never_match(bool negate)
    {
        Assert.False(QualityScorer.Matches(Format(1, Req(FormatConditionType.GroupMatches, "([", negate)), Candidate()));
        Assert.False(QualityScorer.Matches(Format(2, Req(FormatConditionType.MinWidth, "wide", negate)), Candidate()));
        Assert.False(QualityScorer.Matches(Format(3, Req(FormatConditionType.MinPages, "-1", negate)), Candidate()));
    }

    [Fact]
    public void A_pattern_that_times_out_never_matches_and_is_not_retried()
    {
        var regexes = new RegexCache(TimeSpan.FromMilliseconds(5));
        var format = Format(1, Req(FormatConditionType.GroupMatches, "(a+)+$"));
        var negated = Format(2, Req(FormatConditionType.GroupMatches, "(a+)+$", negate: true));
        var evil = Candidate(group: new string('a', 40) + "!");

        Assert.False(QualityScorer.Matches(format, evil, regexes));
        Assert.True(regexes.HasTimedOut("(a+)+$"));
        Assert.False(QualityScorer.Matches(negated, evil, regexes));
        Assert.False(QualityScorer.Matches(format, Candidate(group: "aaa"), regexes));
    }

    [Fact]
    public void List_values_are_case_insensitive_and_trimmed()
    {
        Assert.True(QualityScorer.Matches(Format(1, Req(FormatConditionType.SourceIs, "MangaPlus, MangaDex")), Candidate()));
        Assert.True(QualityScorer.Matches(Format(2, Req(FormatConditionType.SourceKindIs, "official,aggregator")), Candidate()));
        Assert.True(QualityScorer.Matches(Format(3, Req(FormatConditionType.ImageFormatIs, "PNG, JPG")), Candidate()));
        Assert.True(QualityScorer.Matches(Format(4, Req(FormatConditionType.LanguageIs, "EN")), Candidate()));
        Assert.False(QualityScorer.Matches(Format(5, Req(FormatConditionType.LanguageIs, "ja,ko")), Candidate()));
    }

    [Theory]
    [InlineData("zh", "zh-Hans")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("pt-br", "pt-BR")]
    [InlineData("pt-BR", "pt-br")]
    public void Language_conditions_match_any_spelling_of_the_language(string condition, string chapterLanguage)
    {
        var format = Format(1, Req(FormatConditionType.LanguageIs, condition));

        Assert.True(QualityScorer.Matches(format, Candidate(language: chapterLanguage)));
        Assert.False(QualityScorer.Matches(format, Candidate(language: "ja")));
    }

    [Fact]
    public void Regex_conditions_are_case_insensitive()
    {
        Assert.True(QualityScorer.Matches(Format(1, Req(FormatConditionType.GroupMatches, "^some")), Candidate()));
        Assert.True(QualityScorer.Matches(Format(2, Req(FormatConditionType.ReleaseNameMatches, "SERIES \\d+")), Candidate()));
    }

    [Fact]
    public void Bytes_per_page_divides_size_by_pages_and_needs_both()
    {
        var format = Format(1, Req(FormatConditionType.MinBytesPerPage, "1000000"));

        Assert.True(QualityScorer.Matches(format, Candidate(size: 20_000_000, pages: 20)));
        Assert.False(QualityScorer.Matches(format, Candidate(size: 19_999_999, pages: 20)));
        Assert.False(QualityScorer.Matches(format, Candidate(size: 20_000_000, pages: 0)));
        Assert.False(QualityScorer.Matches(format, Candidate(size: null)));
    }

    [Fact]
    public void Score_sums_the_profile_scores_of_matching_formats()
    {
        var formats = new[]
        {
            Format(1, Req(FormatConditionType.MinWidth, "900")),
            Format(2, Req(FormatConditionType.ImageFormatIs, "jpg")),
            Format(3, Req(FormatConditionType.ImageFormatIs, "png")),
            Format(4, Req(FormatConditionType.MinPages, "1"))
        };
        var profile = Profile(p => p.FormatScores = [new(1, 10), new(2, -3), new(3, 50)]);

        var score = QualityScorer.Score(profile, formats, Candidate());

        Assert.Equal(7, score.Score);
        Assert.Equal(QualityTier.Aggregator, score.Tier);
        Assert.Equal([1, 2, 4], score.MatchedFormatIds);
    }

    [Fact]
    public void Rank_follows_a_reordered_profile()
    {
        var profile = Profile(p => p.Tiers =
        [
            new(QualityTier.Scanlator, true), new(QualityTier.Official, true), new(QualityTier.Volume, true),
            new(QualityTier.Aggregator, true), new(QualityTier.Unknown, true)
        ]);

        Assert.Equal(4, QualityScorer.Rank(profile, QualityTier.Scanlator));
        Assert.Equal(3, QualityScorer.Rank(profile, QualityTier.Official));
        Assert.Equal(0, QualityScorer.Rank(profile, QualityTier.Unknown));
        Assert.True(QualityScorer.Rank(profile, QualityTier.Scanlator) > QualityScorer.Rank(profile, QualityTier.Volume));
    }

    [Fact]
    public void Rank_of_a_missing_tier_is_zero_and_it_is_not_allowed()
    {
        var profile = new UpgradeProfile { Tiers = [new(QualityTier.Official, true), new(QualityTier.Aggregator, true)] };

        Assert.Equal(0, QualityScorer.Rank(profile, QualityTier.Volume));
        Assert.False(QualityScorer.Allows(profile, QualityTier.Volume));
    }

    [Fact]
    public void CutoffMet_compares_rank_against_the_cutoff()
    {
        var profile = Profile(p => p.Cutoff = QualityTier.Official);

        Assert.False(QualityScorer.CutoffMet(profile, QualityTier.Scanlator, 0));
        Assert.True(QualityScorer.CutoffMet(profile, QualityTier.Official, 0));
        Assert.True(QualityScorer.CutoffMet(profile, QualityTier.Volume, -100));
    }

    [Fact]
    public void CutoffMet_also_needs_the_score_when_UpgradeUntilScore_is_set()
    {
        var profile = Profile(p => { p.Cutoff = QualityTier.Official; p.UpgradeUntilScore = 10; });

        Assert.False(QualityScorer.CutoffMet(profile, QualityTier.Official, 9));
        Assert.True(QualityScorer.CutoffMet(profile, QualityTier.Official, 10));
        Assert.False(QualityScorer.CutoffMet(profile, QualityTier.Scanlator, 50));
    }

    private static QualityScore S(QualityTier tier, int score = 0) => new(tier, score, []);

    [Fact]
    public void IsUpgrade_refuses_when_upgrades_are_off()
    {
        Assert.False(QualityScorer.IsUpgrade(Profile(p => p.UpgradesEnabled = false), S(QualityTier.Aggregator), 20,
            false, S(QualityTier.Official), 1400, 20));
    }

    [Fact]
    public void IsUpgrade_refuses_a_trusted_file()
    {
        Assert.False(QualityScorer.IsUpgrade(Profile(), S(QualityTier.Aggregator), 20, true,
            S(QualityTier.Official), 1400, 20));
    }

    [Fact]
    public void IsUpgrade_refuses_a_tier_the_profile_disallows()
    {
        var profile = Profile(p => p.Tiers = [.. p.Tiers.Select(t => t.Tier == QualityTier.Official ? t with { Allowed = false } : t)]);
        profile.Cutoff = QualityTier.Volume;

        Assert.False(QualityScorer.IsUpgrade(profile, S(QualityTier.Aggregator), 20, false,
            S(QualityTier.Official), 1400, 20));
    }

    [Fact]
    public void IsUpgrade_refuses_an_unmeasurable_candidate()
    {
        Assert.False(QualityScorer.IsUpgrade(Profile(), S(QualityTier.Aggregator), 20, false,
            S(QualityTier.Official), null, 20));
    }

    [Fact]
    public void IsUpgrade_refuses_a_candidate_missing_too_many_pages()
    {
        var profile = Profile(p => p.PageTolerancePercent = 10);

        Assert.False(QualityScorer.IsUpgrade(profile, S(QualityTier.Aggregator), 20, false,
            S(QualityTier.Official), 1400, 17));
        Assert.True(QualityScorer.IsUpgrade(profile, S(QualityTier.Aggregator), 20, false,
            S(QualityTier.Official), 1400, 18));
        Assert.True(QualityScorer.IsUpgrade(profile, S(QualityTier.Aggregator), null, false,
            S(QualityTier.Official), 1400, 1));
    }

    [Fact]
    public void IsUpgrade_respects_AllowReplacingUnknown()
    {
        Assert.False(QualityScorer.IsUpgrade(Profile(p => p.AllowReplacingUnknown = false), S(QualityTier.Unknown), 20,
            false, S(QualityTier.Official), 1400, 20));
        Assert.True(QualityScorer.IsUpgrade(Profile(), S(QualityTier.Unknown), 20,
            false, S(QualityTier.Official), 1400, 20));
    }

    [Fact]
    public void IsUpgrade_refuses_once_the_cutoff_is_met()
    {
        Assert.False(QualityScorer.IsUpgrade(Profile(), S(QualityTier.Official), 20, false,
            S(QualityTier.Volume), 1400, 20));
    }

    [Fact]
    public void IsUpgrade_refuses_a_lower_tier()
    {
        Assert.False(QualityScorer.IsUpgrade(Profile(), S(QualityTier.Scanlator), 20, false,
            S(QualityTier.Aggregator, 1000), 1400, 20));
    }

    [Fact]
    public void IsUpgrade_on_the_same_tier_needs_the_minimum_score_gain()
    {
        var profile = Profile(p => p.MinScoreDelta = 5);

        Assert.False(QualityScorer.IsUpgrade(profile, S(QualityTier.Scanlator, 10), 20, false,
            S(QualityTier.Scanlator, 14), 1400, 20));
        Assert.True(QualityScorer.IsUpgrade(profile, S(QualityTier.Scanlator, 10), 20, false,
            S(QualityTier.Scanlator, 15), 1400, 20));
    }

    [Fact]
    public void IsUpgrade_to_a_higher_tier_ignores_score_without_a_drop_limit()
    {
        Assert.True(QualityScorer.IsUpgrade(Profile(), S(QualityTier.Scanlator, 6), 20, false,
            S(QualityTier.Official, -10), 1135, 20));
    }

    [Fact]
    public void IsUpgrade_to_a_higher_tier_refuses_a_score_drop_past_the_limit()
    {
        var profile = Profile(p => p.MaxTierScoreDrop = 10);

        Assert.True(QualityScorer.IsUpgrade(profile, S(QualityTier.Scanlator, 6), 20, false,
            S(QualityTier.Official, -4), 1135, 20));
        Assert.False(QualityScorer.IsUpgrade(profile, S(QualityTier.Scanlator, 6), 20, false,
            S(QualityTier.Official, -5), 1135, 20));
    }

    private static UpgradeProfile Grouped(params QualityTier[] grouped) => Profile(p => p.Tiers =
        [.. p.Tiers.Select(t => t with { Grouped = grouped.Contains(t.Tier) })]);

    [Fact]
    public void Grouped_tiers_share_a_rank()
    {
        var profile = Grouped(QualityTier.Scanlator);

        Assert.Equal(QualityScorer.Rank(profile, QualityTier.Official), QualityScorer.Rank(profile, QualityTier.Scanlator));
        Assert.True(QualityScorer.Rank(profile, QualityTier.Official) > QualityScorer.Rank(profile, QualityTier.Aggregator));
        Assert.True(QualityScorer.Rank(profile, QualityTier.Volume) > QualityScorer.Rank(profile, QualityTier.Official));
    }

    [Fact]
    public void IsUpgrade_inside_a_group_goes_by_score_alone()
    {
        var profile = Grouped(QualityTier.Scanlator);
        profile.Cutoff = QualityTier.Volume;
        profile.MinScoreDelta = 5;

        Assert.False(QualityScorer.IsUpgrade(profile, S(QualityTier.Scanlator, 6), 20, false,
            S(QualityTier.Official, -8), 1135, 20));
        Assert.True(QualityScorer.IsUpgrade(profile, S(QualityTier.Official, -8), 20, false,
            S(QualityTier.Scanlator, 6), 1680, 20));
        Assert.True(QualityScorer.IsUpgrade(profile, S(QualityTier.Aggregator, 20), 20, false,
            S(QualityTier.Scanlator, 0), 1680, 20));
    }

    [Fact]
    public void A_cutoff_on_a_grouped_tier_is_met_by_the_whole_group()
    {
        var profile = Grouped(QualityTier.Scanlator);
        profile.Cutoff = QualityTier.Official;

        Assert.True(QualityScorer.CutoffMet(profile, QualityTier.Scanlator, 0));
        Assert.False(QualityScorer.CutoffMet(profile, QualityTier.Aggregator, 0));

        profile.UpgradeUntilScore = 10000;
        Assert.False(QualityScorer.CutoffMet(profile, QualityTier.Scanlator, 50));
    }

    [Fact]
    public void Normalise_ungroups_the_first_tier()
    {
        var profile = new UpgradeProfile { Tiers = [new(QualityTier.Official, true, Grouped: true)] };
        UpgradeProfileDefaults.Normalise(profile);

        Assert.False(profile.Tiers[0].Grouped);
    }

    private static QualityCandidate Listing(QualityTier tier, string source = "site", string? group = null) =>
        new(tier, source, null, group, "Series 012.cbz", null, null, null, null, "en");

    [Fact]
    public void CouldUpgrade_treats_an_unmeasured_width_as_matching_a_positive_format()
    {
        var hiRes = Format(1, Req(FormatConditionType.MinWidth, "1400"));
        var profile = Profile(p => p.FormatScores = [new FormatScore(1, 10)]);

        Assert.True(QualityScorer.CouldUpgrade(profile, [hiRes], S(QualityTier.Scanlator), 20, false,
            Listing(QualityTier.Scanlator)));
        Assert.Equal(10, QualityScorer.OptimisticScore(profile, [hiRes], Listing(QualityTier.Scanlator), new RegexCache()).Score);
    }

    [Fact]
    public void CouldUpgrade_does_not_assume_a_negative_format_away()
    {
        var hiRes = Format(1, Req(FormatConditionType.MinWidth, "1400"));
        var badGroup = Format(2, Req(FormatConditionType.GroupMatches, "^bad$"));
        var profile = Profile(p => p.FormatScores = [new FormatScore(1, 10), new FormatScore(2, -50)]);

        Assert.Equal(10, QualityScorer.OptimisticScore(profile, [hiRes, badGroup],
            Listing(QualityTier.Scanlator), new RegexCache()).Score);
        Assert.Equal(-40, QualityScorer.OptimisticScore(profile, [hiRes, badGroup],
            Listing(QualityTier.Scanlator, group: "bad"), new RegexCache()).Score);
        Assert.False(QualityScorer.CouldUpgrade(profile, [hiRes, badGroup], S(QualityTier.Scanlator), 20, false,
            Listing(QualityTier.Scanlator, group: "bad")));
    }

    [Fact]
    public void CouldUpgrade_still_fails_on_what_the_listing_already_knows()
    {
        var official = Format(1, Req(FormatConditionType.SourceIs, "mangaplus"), Req(FormatConditionType.MinWidth, "1400"));
        var profile = Profile(p => p.FormatScores = [new FormatScore(1, 10)]);

        Assert.False(QualityScorer.CouldUpgrade(profile, [official], S(QualityTier.Scanlator), 20, false,
            Listing(QualityTier.Scanlator, source: "other")));
        Assert.True(QualityScorer.CouldUpgrade(profile, [official], S(QualityTier.Scanlator), 20, false,
            Listing(QualityTier.Scanlator, source: "mangaplus")));
    }

    [Fact]
    public void CouldUpgrade_keeps_every_hard_guard()
    {
        var disallowed = Profile(p => p.Tiers = [.. p.Tiers.Select(t => t.Tier == QualityTier.Official ? t with { Allowed = false } : t)]);
        disallowed.Cutoff = QualityTier.Volume;

        Assert.True(QualityScorer.CouldUpgrade(Profile(), [], S(QualityTier.Aggregator), 20, false, Listing(QualityTier.Official)));
        Assert.False(QualityScorer.CouldUpgrade(Profile(), [], S(QualityTier.Aggregator), 20, true, Listing(QualityTier.Official)));
        Assert.False(QualityScorer.CouldUpgrade(Profile(p => p.UpgradesEnabled = false), [], S(QualityTier.Aggregator), 20,
            false, Listing(QualityTier.Official)));
        Assert.False(QualityScorer.CouldUpgrade(disallowed, [], S(QualityTier.Aggregator), 20, false, Listing(QualityTier.Official)));
        Assert.False(QualityScorer.CouldUpgrade(Profile(), [], S(QualityTier.Official), 20, false, Listing(QualityTier.Volume)));
        Assert.False(QualityScorer.CouldUpgrade(Profile(), [], S(QualityTier.Scanlator), 20, false, Listing(QualityTier.Scanlator)));
    }

    [Fact]
    public void Explain_names_the_first_guard_a_loser_trips()
    {
        var profile = Profile(p => p.PageTolerancePercent = 10);

        Assert.Equal(UpgradeReasons.Unmeasurable, UpgradeReasons.Explain(profile, 20, S(QualityTier.Official), null, 20));
        Assert.Equal(UpgradeReasons.FewerPages, UpgradeReasons.Explain(profile, 20, S(QualityTier.Official), 1400, 10));
        Assert.Equal(UpgradeReasons.ScoreNotHigher, UpgradeReasons.Explain(profile, 20, S(QualityTier.Aggregator), 1400, 20));
        profile.Tiers = [.. profile.Tiers.Select(t => t.Tier == QualityTier.Official ? t with { Allowed = false } : t)];
        Assert.Equal(UpgradeReasons.TierNotAllowed, UpgradeReasons.Explain(profile, 20, S(QualityTier.Official), 1400, 20));
    }

    [Fact]
    public void Normalise_fills_missing_tiers_in_default_order_and_drops_duplicates()
    {
        var profile = new UpgradeProfile
        {
            Tiers =
            [
                new(QualityTier.Scanlator, false), new(QualityTier.Official, true), new(QualityTier.Scanlator, true),
                new((QualityTier)42, true)
            ]
        };

        UpgradeProfileDefaults.Normalise(profile);

        Assert.Equal(
            [QualityTier.Scanlator, QualityTier.Official, QualityTier.Volume, QualityTier.Aggregator, QualityTier.Unknown],
            profile.Tiers.Select(t => t.Tier));
        Assert.False(profile.Tiers[0].Allowed);
        Assert.All(profile.Tiers.Skip(2), t => Assert.True(t.Allowed));
    }

    [Fact]
    public void An_equal_score_is_never_an_upgrade_even_with_no_minimum_gain()
    {
        var profile = Profile(p => p.MinScoreDelta = 0);

        Assert.False(QualityScorer.IsUpgrade(profile, S(QualityTier.Scanlator, 10), 20, false,
            S(QualityTier.Scanlator, 10), 1400, 20));
        Assert.True(QualityScorer.IsUpgrade(profile, S(QualityTier.Scanlator, 10), 20, false,
            S(QualityTier.Scanlator, 11), 1400, 20));
    }

    [Fact]
    public void An_unmeasured_candidate_is_compared_without_the_files_measured_points()
    {
        var profile = Profile(p => { p.Cutoff = QualityTier.Volume; p.MaxTierScoreDrop = 10; });
        var sharp = new QualityScore(QualityTier.Scanlator, 30, [], ResolutionPoints: 10, CompressionPoints: 20);
        var volume = S(QualityTier.Volume);

        Assert.False(QualityScorer.IsUpgrade(profile, sharp, null, false, volume, 1, null));
        Assert.True(QualityScorer.IsUnmeasuredUpgrade(profile, sharp, false, volume));
        Assert.False(QualityScorer.IsUnmeasuredUpgrade(profile, sharp, true, volume));
    }

    [Fact]
    public void An_unmeasured_candidate_still_meets_a_cutoff_reached_by_the_full_score()
    {
        var profile = Profile(p => { p.Cutoff = QualityTier.Scanlator; p.UpgradeUntilScore = 25; });
        var sharp = new QualityScore(QualityTier.Scanlator, 30, [], ResolutionPoints: 10, CompressionPoints: 20);

        Assert.False(QualityScorer.IsUnmeasuredUpgrade(profile, sharp, false, S(QualityTier.Volume)));
    }

    [Fact]
    public void At_least_as_good_takes_an_equal_copy_that_an_upgrade_would_not()
    {
        var profile = Profile(p => p.Cutoff = QualityTier.Scanlator);

        Assert.False(QualityScorer.IsUnmeasuredUpgrade(profile, S(QualityTier.Volume, 10), false, S(QualityTier.Volume, 10)));
        Assert.True(QualityScorer.IsUnmeasuredAtLeastAsGood(profile, S(QualityTier.Volume, 10), false, S(QualityTier.Volume, 10)));
        Assert.True(QualityScorer.IsUnmeasuredAtLeastAsGood(profile, S(QualityTier.Scanlator, 50), false, S(QualityTier.Volume)));
    }

    [Fact]
    public void At_least_as_good_refuses_a_worse_copy_and_a_protected_file()
    {
        var profile = Profile();

        Assert.False(QualityScorer.IsUnmeasuredAtLeastAsGood(profile, S(QualityTier.Volume, 10), false, S(QualityTier.Volume, 9)));
        Assert.False(QualityScorer.IsUnmeasuredAtLeastAsGood(profile, S(QualityTier.Volume), false, S(QualityTier.Scanlator, 100)));
        Assert.False(QualityScorer.IsUnmeasuredAtLeastAsGood(profile, S(QualityTier.Scanlator), true, S(QualityTier.Volume)));
    }

    [Theory]
    [InlineData(QualityTier.Aggregator, QualityTier.Volume, 0, 0, null, true)]
    [InlineData(QualityTier.Volume, QualityTier.Volume, 0, 50, null, false)]
    [InlineData(QualityTier.Volume, QualityTier.Official, 0, 50, null, false)]
    [InlineData(QualityTier.Unknown, QualityTier.Volume, 0, 0, null, false)]
    [InlineData(QualityTier.Aggregator, QualityTier.Volume, 30, 0, 20, false)]
    [InlineData(QualityTier.Aggregator, QualityTier.Volume, 20, 0, 20, true)]
    public void An_unmeasured_release_needs_a_higher_tier_and_not_too_low_a_score(
        QualityTier current, QualityTier candidate, int currentScore, int candidateScore, int? maxDrop, bool expected)
    {
        var profile = Profile(p => p.MaxTierScoreDrop = maxDrop);

        Assert.Equal(expected, QualityScorer.OutranksUnmeasured(profile,
            new QualityScore(current, currentScore, []), new QualityScore(candidate, candidateScore, [])));
    }

    [Fact]
    public void Any_allowed_tier_outranks_one_the_profile_rules_out()
    {
        var profile = Profile(p => p.Tiers = [.. p.Tiers.Select(t => t.Tier == QualityTier.Official ? t with { Allowed = false } : t)]);
        QualityScore Of(QualityTier tier) => new(tier, 0, []);

        Assert.True(QualityScorer.OutranksUnmeasured(profile, Of(QualityTier.Official), Of(QualityTier.Scanlator)));
        Assert.False(QualityScorer.OutranksUnmeasured(profile, Of(QualityTier.Scanlator), Of(QualityTier.Official)));
    }
}

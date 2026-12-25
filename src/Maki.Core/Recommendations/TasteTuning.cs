namespace Maki.Core.Recommendations;

/// <summary>
/// The constants behind behavioural seed weighting: how much a series the user actually read counts
/// for when the recommender builds its seed centroid. Same discipline as
/// <c>Maki.Metadata.Embedding.SearchTuning</c> — a record of named numbers with a
/// <see cref="Default"/>, registered as a singleton and never mutated at runtime, so the only thing
/// that ever varies them is the eval harness (<c>distribution/eval-reco.cs</c>).
/// <para>
/// Nothing here is a user preference. The whole feature is on or off per instance
/// (<c>recommendations.tasteweighting</c>); these numbers are the tuning surface behind that switch.
/// </para>
/// </summary>
/// <param name="DepthWeight">
/// Share of the evidence that comes from how many chapters were finished, in absolute terms. Depth
/// and ratio disagree usefully: a completed four-chapter one-shot is 100% read and almost no
/// evidence, while 180 chapters into a 400-chapter epic is 45% read and a great deal of it.
/// </param>
/// <param name="RatioWeight">Share from completed / downloaded — how far through the series they got.</param>
/// <param name="EngageWeight">
/// Share from time spent. Only ever applies when there <em>is</em> time data; see
/// <see cref="TasteWeights.Weight"/> for why a zero here means "unknown" rather than "none".
/// </param>
/// <param name="DepthSaturationChapters">
/// Chapter count at which the depth curve reaches 1. Log-shaped below it, so the first ten chapters
/// carry most of the signal and chapter 400 is not forty times chapter 10.
/// </param>
/// <param name="EngageSaturationMinutes">Minutes at which the engagement curve reaches 1.</param>
/// <param name="RecencyHalfLifeDays">
/// Days for the recency multiplier to fall halfway to <see cref="RecencyFloor"/>. Long by design:
/// taste drifts over years, not weeks, and a library is mostly read once.
/// </param>
/// <param name="RecencyFloor">
/// What an arbitrarily old read still counts for. Never 0 — somebody who read nothing this year
/// should still get recommendations shaped by what they read, not fall back to uniform weights.
/// Deliberately above <see cref="NeutralSignal"/>: at or below it, a series finished years ago
/// decays to exactly the weight of one never opened, and an old favourite is not the same evidence
/// as no evidence.
/// </param>
/// <param name="MinWeight">
/// Floor for the derived weight. Deliberately above zero: a series barely touched is weak evidence,
/// not evidence of dislike, and a seed that contributes nothing is a seed the user cannot see the
/// effect of.
/// </param>
/// <param name="MaxWeight">
/// Ceiling. Kept just under the 2.0 that a 10/10 rating produces (<c>rating / 5.0</c>) so an explicit
/// rating always outranks anything inferred, on the scale as well as by the blend rule. That holds for the plain
/// weights only: on whole-shelf requests dated ratings age like reads, and a new unread title of an import can
/// weigh more than a 10. A limit there lost, see distribution/history/v23-unread-seeds.md.
/// </param>
/// <param name="NeutralSignal">
/// The signal value that maps to weight 1.0, i.e. today's behaviour. Below it a series is weighted
/// down, above it up. Low because most series in a real library sit near the bottom of the evidence
/// range and the point is to distinguish among them, not to weight the whole library down.
/// </param>
/// <param name="RatingBlendAlpha">
/// How much of a <em>rated</em> seed's weight comes from the rating: 1 = the rating wins outright and
/// behaviour only fills in unrated seeds, which is what ships. It exists as a number rather than an
/// <c>if</c> so the eval can explore partial blends without a code change.
/// </param>
/// <param name="WeightQuantum">
/// Rounding applied to the final weight, to snap out float noise so two runs meaning the same weight
/// produce the same text.
/// <para>
/// It must stay <em>well below</em> the resolution the pool cache key renders at (one decimal, see
/// <c>RecommendationService</c>). That key is what actually buys cache stability; this only has to be
/// fine enough to keep genuinely different histories apart. At 0.1 it was not: two series scoring
/// 1.6533 and 1.7215 both landed on 1.7, and <c>SemanticRecommender.PickRepresentativeSeeds</c> broke
/// the resulting tie with <c>ThenBy(id)</c> — so the more thoroughly read series lost the seed slot
/// that starts the farthest-point walk to whichever had the lower MangaBaka id, and that one choice
/// decides the whole pool. Measured on a real 92-series library: 64% of the top 40 changed depending
/// on which of the two tied first.
/// </para>
/// </param>
public sealed record TasteTuning(
    double DepthWeight = 0.40,
    double RatioWeight = 0.40,
    double EngageWeight = 0.20,
    double DepthSaturationChapters = 30,
    double EngageSaturationMinutes = 240,
    double RecencyHalfLifeDays = 240,
    double RecencyFloor = 0.5,
    double MinWeight = 0.4,
    double MaxWeight = 1.8,
    double NeutralSignal = 0.35,
    double RatingBlendAlpha = 1.0,
    double WeightQuantum = 0.01)
{
    public static readonly TasteTuning Default = new();

    /// <summary>
    /// Every channel off. What the instance switch resolves to when behavioural weighting is
    /// disabled, and the <c>uniform</c> baseline the eval compares against — both are "weight 1.0
    /// for every unrated seed", which is the behaviour that predates this feature.
    /// </summary>
    public static readonly TasteTuning Uniform =
        new(DepthWeight: 0, RatioWeight: 0, EngageWeight: 0);

    /// <summary>
    /// True when no channel carries any share, so every series would come back at the same weight
    /// and the aggregate is not worth running.
    /// </summary>
    public bool IsUniform => DepthWeight <= 0 && RatioWeight <= 0 && EngageWeight <= 0;

    /// <summary>
    /// Days for a read series to lose half its weight on a whole-shelf request, counted back from the
    /// reader's newest read. Applies to rated series too. 0 turns it off. See
    /// <see cref="TasteWeights.ForShelf"/> and distribution/history/v13-recency-seeds.md.
    /// </summary>
    public double ShelfHalfLifeDays { get; init; } = 180;

    /// <summary>
    /// What a series that was read at an unknown time keeps of its weight on a whole-shelf request. Left
    /// at a neutral weight, undated reads undo the whole gain of <see cref="ShelfHalfLifeDays"/>.
    /// </summary>
    public double ShelfUndatedScale { get; init; } = 0.1;

    /// <summary>
    /// What read series may weigh together when a tracker list adds to them, however few unread series
    /// are on the shelf. See <see cref="TasteWeights.ReadTotal"/>.
    /// </summary>
    public double ShelfMinReadTotal { get; init; } = 20;

    /// <summary>
    /// The largest part of the read weight one title may hold when a tracker list takes part. Ages count
    /// from the newest read, so one new date on a list would otherwise fade a library nobody has read in
    /// for years down to nothing.
    /// </summary>
    public double ShelfMaxShare { get; init; } = 0.25;

    /// <summary>
    /// Days for a series nobody has opened to lose half of what it can lose on a whole-shelf request, counted
    /// from when it was added back from the newest read or add. 0 turns it off. See
    /// <see cref="TasteWeights.FadeUnread"/> and distribution/history/v23-unread-seeds.md.
    /// </summary>
    public double ShelfUnreadHalfLifeDays { get; init; } = 180;

    /// <summary>What a series nobody has opened keeps of its weight however long ago it was added.</summary>
    public double ShelfUnreadFloor { get; init; } = 0.1;

    /// <summary>
    /// Where a date says nothing about the reader (a read without one, or a day on which a whole folder was
    /// imported), a series weighs (this + years since it was released) to the power of
    /// -<see cref="ShelfReleasePower"/>. Lower favours new series more, 0 or less turns it off. See distribution/history/v23-unread-seeds.md.
    /// </summary>
    public double ShelfReleaseOffsetYears { get; init; } = 2;

    /// <summary>
    /// How strongly the release year counts. Higher gains more and makes the pages of different readers more
    /// alike: 0.5 went past the limit for that on an imported library.
    /// </summary>
    public double ShelfReleasePower { get; init; } = 0.4;

    /// <summary>The age in years of a series whose release year is unknown.</summary>
    public int ShelfUnknownReleaseYears { get; init; } = 15;

    /// <summary>Unread series added on one day from which that day counts as an import.</summary>
    public int ShelfImportSize { get; init; } = 20;

    /// <summary>
    /// Multiplier on the seed weight of a shelf series with no rating and no chapter read. 1 ships.
    /// Measurement only: an unread add otherwise steers at 1.0 to 1.5, the same as a series read
    /// halfway. See distribution/history, "v9: series the reader data does not cover".
    /// </summary>
    public double UnreadSeedScale { get; init; } = 1.0;

    /// <summary>
    /// Multiplier on the seed weight of a liked title or an anime-list match that is not on the
    /// shelf. 1 ships; 0 leaves those seeds out. Measurement only, same section.
    /// </summary>
    public double OffShelfSeedScale { get; init; } = 1.0;
}

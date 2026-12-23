namespace Maki.Metadata.Ease;

/// <summary>
/// The knobs behind the EASE channel, a signed item-item table fitted on AniList reading lists
/// (<see cref="EaseScorer"/>, artifact <c>ease-table.db</c>, kill switch
/// <c>recommendations.ease</c>). It runs on personal recommendations only: the series page's "More
/// like this" passes <c>ease: false</c>. <c>distribution/history</c> has the numbers.
/// </summary>
public sealed record EaseTuning
{
    public static readonly EaseTuning Default = new();

    // Rows made from chosen seeds, where the factor model took part. EmbeddingMath.Weights hands them to
    // the engine, distribution/history/v24-blend-weights.md has the measurements. Without factors, or without a
    // page-share table to hold famous titles back, every such row stays at Weight and RecommenderTuning.CommonWeight.

    /// <summary>
    /// <see cref="FactorShare"/> of the rows the app builds itself: Recent activity, the weekly focus and
    /// Side interests. A handful of titles says less through the weights than a shelf does, so the
    /// factors carry more.
    /// </summary>
    public const double RowFactorShare = 0.85;

    /// <summary>
    /// The coefficient in those rows. Seeds a reader picked by hand ask for titles like them and stay at <see cref="Weight"/>:
    /// a higher one finds more of what readers start next and less of what people call similar.
    /// </summary>
    public const double RowWeight = 4;

    /// <summary>
    /// The page-share weight of Recent activity and the weekly focus, over
    /// <c>RecommenderTuning.CommonWeight</c>. The table counts whole-shelf pages, and at their weight the
    /// rows show more famous titles than before. Under 20 Recent activity repeats the Recommended page more.
    /// </summary>
    public const double RecentCommonWeight = 20;

    /// <summary>The same for Side interests, which loses its gain from 16 up.</summary>
    public const double SideCommonWeight = 12;

    /// <summary>
    /// The channel's coefficient in <c>EmbeddingMath.HybridScore</c>, against a score whose best
    /// candidate is 1, for requests whose weights name none of their own.
    /// 0 switches the channel off everywhere. Whole-shelf requests run at
    /// <c>EmbeddingMath.Weights.PersonalShelf</c>'s own (<c>distribution/history/v24-blend-weights.md</c>).
    /// </summary>
    public double Weight { get; init; } = 1;

    /// <summary>
    /// Share of a shelf, by seed weight, the table has to know: the best score is always 1, so one known
    /// title would decide the page of a thousand unknown ones. It sets two things.
    /// <list type="bullet">
    /// <item>The factors take part from here up, counting seeds with weights or a vector, and only where
    /// <see cref="MinSeeds"/> such seeds are known. Below it the weights score alone and an installed ranker
    /// orders the page.</item>
    /// <item>Without the factors, a coefficient the request's weights ask for falls in a straight line to
    /// 0 below it, counting only seeds with weights. <see cref="Weight"/> is too small to need that and is
    /// never scaled.</item>
    /// </list>
    /// </summary>
    public double FullCoverage { get; init; } = 0.25;

    /// <summary>
    /// The coefficient of a request whose weights ask for <paramref name="requested"/> (0 for none of
    /// their own) and of whose shelf <paramref name="covered"/> is known (<see cref="EaseShelf.Covered"/>).
    /// </summary>
    public double WeightFor(double requested, double covered) =>
        Weight <= 0 || requested <= 0 ? Weight
        : FullCoverage > 0 ? requested * Math.Min(1, covered / FullCoverage)
        : requested;

    /// <summary>
    /// Seeds a request needs before the channel runs. From one seed it gains nothing on
    /// human-recommended pairs and costs 0.096 of judged feel@10 (1.633 to 1.537), so it stays out;
    /// from two to four seeds it is already +0.027 nDCG@40 on held-out readers. The factors need as many
    /// seeds the table knows.
    /// </summary>
    public int MinSeeds { get; init; } = 2;

    /// <summary>
    /// Whether negative weights count. On is what the research measured best: readers who finished
    /// a seed tend not to finish what it weighs negatively, and dropping that made picks more famous.
    /// </summary>
    public bool KeepNegative { get; init; } = true;

    /// <summary>Ceiling on rows the channel may push into the scoring pool per request.</summary>
    public int MaxInjected { get; init; } = 50;

    /// <summary>
    /// Normalized score a row needs before the channel may push it into the pool. Scoring is
    /// unaffected: a pooled row keeps its full term however small.
    /// </summary>
    public double MinInjectedScore { get; init; } = 0.6;

    /// <summary>
    /// How much of the score comes from the factor model in the same file (<see cref="EaseFactors"/>),
    /// from 0 (the weights alone) to 1. A file without factors scores from the weights whatever this says.
    /// </summary>
    public double FactorShare { get; init; } = 0.65;

    /// <summary>
    /// Titles whose mean score is the unit each half is measured in before they are mixed, so
    /// <see cref="FactorShare"/> does not depend on one runaway best title.
    /// </summary>
    public int FactorNormTitles { get; init; } = 40;

    /// <summary>
    /// Give the mixed order the spread of the weight scores: best title the best weight score, second the
    /// second, and so on. The mix alone is so flat that <see cref="Weight"/>,
    /// <see cref="MinInjectedScore"/> and the ranker would all read it wrongly.
    /// </summary>
    public bool FactorFit { get; init; } = true;

    /// <summary>
    /// The factor file may hold more titles than the weights do. A title in no weight row has no
    /// weight score, so its factor score, discounted by this, stands in for one.
    /// </summary>
    public double FactorStandIn { get; init; } = 0.75;
}

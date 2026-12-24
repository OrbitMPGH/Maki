namespace Maki.Core.Recommendations;

/// <summary>
/// What one series looks like in one user's reading history, reduced to the four numbers the weight
/// function needs. Built by <c>BehavioralTasteService</c> from <c>ChapterProgress</c>; kept as a
/// plain record here so the maths has no EF dependency and the eval harness can synthesise inputs.
/// </summary>
/// <param name="Completed">Chapters of this series the user finished, counted the <c>ReadCounts</c> way.</param>
/// <param name="Downloaded">Chapters of this series that exist on disk — the denominator for "how far through".</param>
/// <param name="Seconds">
/// Time banked against those chapters. <strong>Zero means unknown, not zero.</strong> Kavita-imported
/// rows and OPDS reads never carry time, so a zero here has to be treated as a missing channel rather
/// than as evidence of a bounce.
/// </param>
/// <param name="LastReadAt">Most recent progress write, for the recency multiplier. Null = never read.</param>
/// <param name="StatusCompleted">
/// True when the reader marked the series <c>ReadingStatus.Completed</c>. Kept separate from
/// <paramref name="Completed"/> so weighting can impute completion depth without fabricating chapter
/// counts in explanations or provisional-rating confidence.
/// </param>
/// <param name="KnownChapters">
/// Catalogue <c>TotalChapters</c> when known, used only to impute depth for a status-completed
/// series with fewer measured chapters on disk.
/// </param>
public readonly record struct SeriesReadSignal(
    int Completed,
    int Downloaded,
    long Seconds,
    DateTime? LastReadAt,
    bool StatusCompleted = false,
    int? KnownChapters = null)
{
    /// <summary>Whether this signal represents real reading activity or an explicit Completed status.</summary>
    public bool HasReading => Completed > 0 || StatusCompleted;
}

/// <summary>
/// Turns reading behaviour into a seed weight on the same scale the recommender already takes from
/// explicit ratings (<c>rating / 5.0</c>: 1.0 is neutral, higher pulls the seed centroid toward the
/// series, lower away).
/// <para>
/// Pure and deterministic — the date is passed in rather than read, both so it is testable and so the
/// caller can pass a <em>date</em> instead of an instant. That matters: the weights land in
/// <c>RecommendationService</c>'s pool cache key, so recency has to step once a day rather than drift
/// continuously, or the cache never hits.
/// </para>
/// </summary>
public static class TasteWeights
{
    /// <summary>The weight of a seed nothing is known about, and the value a rating of 5/10 produces.</summary>
    public const double Neutral = 1.0;

    /// <summary>
    /// Imputed chapter depth when a series is marked Completed with no chapter progress, no files on
    /// disk, and no <c>TotalChapters</c> metadata. High enough that completion without recency still
    /// clears neutral weight (1.09) rather than penalizing missing metadata.
    /// </summary>
    public const int DefaultCompletedChapters = 10;

    /// <summary>
    /// Depth used for weighting and tie-breaking: actual completed chapters, or for a status-completed
    /// series the largest known chapter count (defaulting to <see cref="DefaultCompletedChapters"/>).
    /// </summary>
    public static int EffectiveDepth(SeriesReadSignal signal)
    {
        if (!signal.StatusCompleted)
        {
            return signal.Completed;
        }

        var known = Math.Max(signal.Completed, Math.Max(signal.Downloaded, signal.KnownChapters ?? 0));
        return known > 0 ? known : DefaultCompletedChapters;
    }

    /// <summary>
    /// The seed weight this reading history implies, rounded to <see cref="TasteTuning.WeightQuantum"/>.
    /// </summary>
    public static double Weight(SeriesReadSignal signal, DateOnly today, TasteTuning tuning)
    {
        if (tuning.IsUniform || !signal.HasReading)
        {
            return Neutral;
        }

        var depth = Curve(EffectiveDepth(signal), tuning.DepthSaturationChapters);
        var ratio = signal.StatusCompleted
            ? 1.0
            : signal.Downloaded > 0
                ? Math.Clamp((double)signal.Completed / signal.Downloaded, 0, 1)
                : 0;

        // The engagement channel only exists when this series has time on it. Dropping it (rather
        // than scoring it 0) is the difference between "we don't know" and "they bounced": a
        // Kavita-imported library has zero seconds on every row, and scoring those as no engagement
        // would push the entire library to MinWeight and leave the feature worse than uniform.
        var hasTime = signal.Seconds > 0;
        var total = tuning.DepthWeight + tuning.RatioWeight + (hasTime ? tuning.EngageWeight : 0);
        if (total <= 0)
        {
            return Neutral;
        }

        var evidence = (tuning.DepthWeight * depth + tuning.RatioWeight * ratio) / total;
        if (hasTime)
        {
            var engage = Curve(signal.Seconds / 60.0, tuning.EngageSaturationMinutes);
            evidence += tuning.EngageWeight * engage / total;
        }

        var raw = Map(evidence * Recency(signal.LastReadAt, today, tuning), tuning);
        return Quantize(raw, tuning.WeightQuantum);
    }

    /// <summary>
    /// The weight a seed ends up with once an explicit rating is taken into account.
    /// <see cref="TasteTuning.RatingBlendAlpha"/> of 1 short-circuits to the rating itself, so the
    /// shipped configuration cannot perturb a rated seed by so much as a rounding error.
    /// </summary>
    public static double Blend(double ratingWeight, double behaviouralWeight, TasteTuning tuning)
    {
        var alpha = Math.Clamp(tuning.RatingBlendAlpha, 0, 1);
        return alpha >= 1.0
            ? ratingWeight
            : Quantize(alpha * ratingWeight + (1 - alpha) * behaviouralWeight, tuning.WeightQuantum);
    }

    /// <summary>
    /// <paramref name="weights"/> re-spread over the series the reader has read, so what they read lately
    /// steers a whole-shelf request and what they read years ago hardly does.
    /// <para>
    /// The read series together keep the weight they had. How much unread series should steer is a
    /// different question that this was never measured on, and without it a backlog would outweigh
    /// everything read more than a few months ago. Ages count from the newest read, not from today, so
    /// read series keep their proportions to each other until the reader reads something.
    /// </para>
    /// </summary>
    /// <param name="weights">Seed weights by id; an id missing here is <see cref="Neutral"/>.</param>
    /// <param name="signals">Read signals of the seeds.</param>
    /// <param name="rated">Ids whose weight is a rating, which can equal what the reading would give.</param>
    /// <param name="readTotal">
    /// What the read series together weigh afterwards. Null keeps the weight they had. See
    /// <see cref="ReadTotal"/>.
    /// </param>
    /// <param name="maxShare">The largest part of the read weight one series may hold. 1 sets no limit.</param>
    /// <param name="released">
    /// Release years. With them, series read at an unknown time share what they weigh together by release, so
    /// new ones steer more. Null leaves those as they are.
    /// </param>
    public static Dictionary<long, double> ForShelf(
        IReadOnlyDictionary<long, double> weights, IReadOnlyDictionary<long, SeriesReadSignal> signals,
        DateOnly today, TasteTuning tuning, IReadOnlySet<long>? rated = null, double? readTotal = null, double maxShare = 1,
        IReadOnlyDictionary<long, int>? released = null)
    {
        var shelf = new Dictionary<long, double>(weights);
        var read = signals.Where(s => s.Value.HasReading).ToList();
        var newest = read.Max(s => s.Value.LastReadAt);
        // With no dated read there is nothing to count an age from, so an undated library only goes by release.
        // Titles from a tracker list still have to keep to the total and the share.
        if (tuning.IsUniform || tuning.ShelfHalfLifeDays <= 0 || read.Count == 0
            || (newest is null && readTotal is null && released is null))
        {
            return shelf;
        }

        var ageless = tuning with { RecencyFloor = 1 };
        double before = 0, after = 0;
        foreach (var (id, signal) in read)
        {
            var weight = weights.GetValueOrDefault(id, Neutral);
            before += weight;
            if (newest is not { } latest)
            {
                after += shelf[id] = weight;
                continue;
            }

            // The age is already in a weight that came from the reading, so that one starts over
            // without it. A rating, a thumbs up or a recent add has none in it.
            var fromReading = rated?.Contains(id) != true && Math.Abs(weight - Weight(signal, today, tuning)) < 1e-9;
            var full = fromReading ? Weight(signal, today, ageless) : weight;
            var kept = signal.LastReadAt is { } last
                ? Math.Pow(2, -Math.Max(0, (latest.Date - last.Date).TotalDays) / tuning.ShelfHalfLifeDays)
                : tuning.ShelfUndatedScale;
            after += shelf[id] = full * kept;
        }

        if (after <= 0)
        {
            return new Dictionary<long, double>(weights);
        }

        if (released is not null)
        {
            ShareByRelease(shelf, [.. read.Where(s => s.Value.LastReadAt is null).Select(s => s.Key)], released, today, tuning);
        }

        if (maxShare < 1)
        {
            after = Limit(shelf, read.Select(s => s.Key), after, maxShare);
        }

        before = readTotal ?? before;
        foreach (var (id, _) in read)
        {
            shelf[id] = Quantize(shelf[id] * before / after, tuning.WeightQuantum);
        }

        return shelf;
    }

    /// <summary>
    /// <paramref name="weights"/> with the series no chapter was read of faded by the time since they were added, for
    /// <see cref="ForShelf"/>. Ages count from the newest read or add, so nothing moves while nothing is read or added.
    /// <para>
    /// The day of an import says when a folder was scanned, not when the reader got interested, so its titles
    /// share what they weigh together by release year.
    /// </para>
    /// </summary>
    /// <param name="weights">Seed weights by id; an id missing here is <see cref="Neutral"/>.</param>
    /// <param name="added">When each series that is only waiting to be read was added, or last chosen or opened.</param>
    /// <param name="newestRead">The last read of any seed.</param>
    /// <param name="released">Release years. Null leaves the titles of an import alike.</param>
    public static Dictionary<long, double> FadeUnread(
        IReadOnlyDictionary<long, double> weights, IReadOnlyDictionary<long, DateTime> added, DateTime? newestRead,
        DateOnly today, TasteTuning tuning, IReadOnlyDictionary<long, int>? released = null)
    {
        var faded = new Dictionary<long, double>(weights);
        if (tuning.IsUniform || tuning.ShelfUnreadHalfLifeDays <= 0 || added.Count == 0)
        {
            return faded;
        }

        var newest = added.Values.Max();
        newest = newestRead > newest ? newestRead.Value : newest;
        // A wrong clock can date a title in the future, which must not age the rest.
        var tomorrow = today.AddDays(1).ToDateTime(TimeOnly.MinValue);
        newest = newest < tomorrow ? newest : tomorrow.AddTicks(-1);
        var floor = Math.Clamp(tuning.ShelfUnreadFloor, 0, 1);
        // The ones added on the newest day keep their weight, and neutral needs no entry.
        foreach (var (id, at) in added.Where(a => a.Value.Date < newest.Date))
        {
            var kept = Math.Pow(2, -(newest.Date - at.Date).TotalDays / tuning.ShelfUnreadHalfLifeDays);
            faded[id] = Quantize(weights.GetValueOrDefault(id, Neutral) * (floor + (1 - floor) * kept), tuning.WeightQuantum);
        }

        if (released is not null)
        {
            foreach (var import in added.GroupBy(a => a.Value.Date, a => a.Key).Where(d => d.Count() >= tuning.ShelfImportSize))
            {
                List<long> ids = [.. import];
                ShareByRelease(faded, ids, released, today, tuning);
                foreach (var id in ids.Where(faded.ContainsKey))
                {
                    faded[id] = Quantize(faded[id], tuning.WeightQuantum);
                }
            }
        }

        return faded;
    }

    /// <summary>
    /// Shares what <paramref name="ids"/> weigh together by the years since each was released. Whole calendar
    /// years, so the weights, which are part of a cache key, do not change from day to day.
    /// </summary>
    private static void ShareByRelease(
        Dictionary<long, double> weights, List<long> ids, IReadOnlyDictionary<long, int> released, DateOnly today, TasteTuning tuning)
    {
        if (tuning.ShelfReleaseOffsetYears <= 0 || ids.Count < 2)
        {
            return;
        }

        double before = 0, after = 0;
        var shared = new Dictionary<long, double>(ids.Count);
        foreach (var id in ids)
        {
            var weight = weights.GetValueOrDefault(id, Neutral);
            var age = released.TryGetValue(id, out var year) ? Math.Max(0, today.Year - year) : tuning.ShelfUnknownReleaseYears;
            before += weight;
            after += shared[id] = weight * Math.Pow(tuning.ShelfReleaseOffsetYears + age, -tuning.ShelfReleasePower);
        }

        if (after <= 0)
        {
            return;
        }

        foreach (var (id, weight) in shared)
        {
            weights[id] = weight * before / after;
        }
    }

    /// <summary>
    /// Holds every id in <paramref name="ids"/> to <paramref name="maxShare"/> of their total and gives the
    /// rest to the others in proportion. Below eight ids the limit is twice an even share, so a small shelf
    /// still follows its newest read. Returns the new total.
    /// </summary>
    private static double Limit(Dictionary<long, double> shelf, IEnumerable<long> ids, double total, double maxShare)
    {
        var open = ids.Where(id => shelf[id] > 0).OrderByDescending(id => shelf[id]).ToList();
        var share = Math.Max(maxShare, 2.0 / open.Count);
        var (held, rest) = (0, total);
        while ((held + 1) * share < 1 - 1e-9 && shelf[open[held]] * (1 - held * share) > share * rest)
        {
            rest -= shelf[open[held++]];
        }

        if (held == 0)
        {
            return total;
        }

        var full = rest / (1 - held * share);
        foreach (var id in open.Take(held))
        {
            shelf[id] = full * share;
        }

        return full;
    }

    /// <summary>
    /// What a shelf's read series may weigh together once titles from a tracker list join them. The list
    /// adds weight only until reading matches everything else on the shelf, so a list of a thousand old
    /// titles cannot push out the series the reader added and has not opened yet. It never takes away
    /// from what the library's own reading weighed.
    /// </summary>
    /// <param name="library">Weight of the series read in the library.</param>
    /// <param name="elsewhere">Weight of the titles only a tracker list has.</param>
    /// <param name="rest">Weight of every seed that was not read.</param>
    public static double ReadTotal(double library, double elsewhere, double rest, TasteTuning tuning) =>
        Math.Min(library + elsewhere, Math.Max(library, Math.Max(rest, tuning.ShelfMinReadTotal)));

    /// <summary>
    /// Diminishing returns toward 1 at <paramref name="saturation"/>. Log rather than linear because
    /// the interesting distinctions are all at the low end — chapter 5 versus chapter 30 says far
    /// more about whether somebody is invested than chapter 300 versus chapter 400 does.
    /// </summary>
    private static double Curve(double value, double saturation)
    {
        if (value <= 0 || saturation <= 0)
        {
            return 0;
        }

        return Math.Clamp(Math.Log(1 + value) / Math.Log(1 + saturation), 0, 1);
    }

    /// <summary>
    /// Exponential decay from 1 (read today) toward <see cref="TasteTuning.RecencyFloor"/>, never
    /// below it. Reading dated in the future — a clock skew, a restored backup — is treated as today
    /// rather than allowed to amplify anything.
    /// </summary>
    private static double Recency(DateTime? lastReadAt, DateOnly today, TasteTuning tuning)
    {
        var floor = Math.Clamp(tuning.RecencyFloor, 0, 1);
        if (lastReadAt is null || tuning.RecencyHalfLifeDays <= 0)
        {
            return floor;
        }

        var days = Math.Max(0, today.DayNumber - DateOnly.FromDateTime(lastReadAt.Value).DayNumber);
        return floor + (1 - floor) * Math.Pow(2, -days / tuning.RecencyHalfLifeDays);
    }

    /// <summary>
    /// Signal (0…1) onto the weight scale, piecewise so that both ends land exactly on
    /// <see cref="TasteTuning.MinWeight"/> and <see cref="TasteTuning.MaxWeight"/> while
    /// <see cref="TasteTuning.NeutralSignal"/> lands exactly on <see cref="Neutral"/>. A single
    /// linear span cannot hit all three, and the one that has to be exact is the middle: it is the
    /// value that means "behave as before".
    /// </summary>
    private static double Map(double signal, TasteTuning tuning)
    {
        var neutral = Math.Clamp(tuning.NeutralSignal, 0, 1);
        signal = Math.Clamp(signal, 0, 1);

        if (signal <= neutral)
        {
            var min = Math.Min(tuning.MinWeight, Neutral);
            return neutral <= 0 ? Neutral : min + (Neutral - min) * (signal / neutral);
        }

        var max = Math.Max(tuning.MaxWeight, Neutral);
        return neutral >= 1 ? Neutral : Neutral + (max - Neutral) * ((signal - neutral) / (1 - neutral));
    }

    /// <summary>
    /// Rounds to a multiple of the quantum. The second round mops up binary representation noise so
    /// two runs that mean the same weight produce the same cache-key text.
    /// </summary>
    private static double Quantize(double weight, double quantum) =>
        quantum <= 0 ? weight : Math.Round(Math.Round(weight / quantum) * quantum, 4);
}

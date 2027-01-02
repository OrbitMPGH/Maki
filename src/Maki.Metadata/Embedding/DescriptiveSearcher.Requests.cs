using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Maki.Core.Recommendations;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Requests answered from what the catalogue knows instead of by meaning: "something like X", "by the
/// author of X", themes with stated facts, abbreviations, and a title wrapped in other words.
/// </summary>
public partial class DescriptiveSearcher
{
    /// <summary>Longest text treated as a request whose facts are all meant literally. Longer ones are stories with a hint in them.</summary>
    private const int MaxRequestWords = 12;

    private const int MaxThemes = 5;

    /// <summary>Below this many, the usual ranking fills the page.</summary>
    private const int ThinAnswer = 12;

    private const int MaxTitleWords = 14;

    private const int MaxLikedTitles = 6;

    /// <summary>How well known a series has to be for its initials to name it.</summary>
    private const int AbbreviationRank = 4000;

    /// <summary>How well known a series has to be when the wording around its title is weak evidence.</summary>
    private const int WeakTitleRank = 20_000;

    /// <summary>What a genre counts for beside a tag's own weight, which runs from 0.15 to 1.</summary>
    private const double GenreStrength = 0.7;

    private const double ThemeFame = 0.65;

    /// <summary>What a tag counts for when the reader's word only stands for it.</summary>
    private const double ImpliedShare = 0.6;

    private const double BestFame = 0.9;

    private readonly ConditionalWeakTable<VectorIndex, ThemeVocabulary> _themes = new();

    private readonly ConditionalWeakTable<VectorIndex, Dictionary<string, long[]>> _abbreviations = new();

    [GeneratedRegex(@"^(?:(?:where\s+(?:can\s+i|to)\s+)?(?:read|watch)|(?:is|are)|looking\s+for|find(?:\s+me)?|search(?:\s+for)?|the\s+(?:manga|manhwa|manhua|webtoon|comic|series|anime)|(?:manga|manhwa|manhua|webtoon)(?:\s*:|\s+called|\s+named)?|what\s+is|whats|what's)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex NameLeadRegex();

    [GeneratedRegex(@"[\s,:-]+(?:(?:the\s+)?(?:manga|manhwa|manhua|webtoon|comic|anime|series|novel|light\s+novel)|online|free|raws?|scans?|scanlations?|english|eng|pdf|read|full|color(?:ed)?|wiki|reddit|summary|ending|spoilers?|review|about|any\s+good|good|worth\s+(?:it|reading)|(?:ch(?:ap(?:ter)?)?|vol(?:ume)?|season|part|episode|ep)\.?\s*[0-9]+(?:\.[0-9]+)?|(?:latest|new|next|last)\s+(?:chapter|volume|release)|chapters?|volumes?)\s*[?.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex NameTailRegex();

    /// <summary>Where the titles after "like" end and a condition starts.</summary>
    [GeneratedRegex(@"^(?:but|except|only|with|without|from|that|which|where|and\s+(?:is|has|with)|just|if|for|please|not|no|completed?|finished|ongoing|short(?:er)?|long(?:er)?|new(?:er)?|old(?:er)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ConditionStartRegex();

    [GeneratedRegex(@"^(?:\s*(?:,|/|&|\+|\band\b|\bor\b|\bx\b))+\s*", RegexOptions.IgnoreCase)]
    private static partial Regex TitleJoinRegex();

    /// <summary>What was looked up on the way to no answer, so the ranking after it need not ask again.</summary>
    private sealed class AskedTitles
    {
        public IReadOnlySet<long>? Exact { get; set; }
    }

    /// <summary>An answer read straight from the catalogue, or null when the query needs the usual ranking.</summary>
    private async Task<DescriptiveSearchOutcome?> AnswerRequestAsync(
        string query, SearchRequest request, RecommendationFilters? filters, int limit, AskedTitles asked, CancellationToken ct)
    {
        if (CatalogueQuery.Parse(query).HasCredits
            || await cache.GetAsync(ct) is not { } index || index.Count < MinIndexed
            || index.Plan(filters).Impossible)
        {
            return null;
        }

        var words = CatalogueText.Tokenize(query);
        if (words.Length == 0)
        {
            return null;
        }

        var exact = asked.Exact = await semanticSearcher.ExactTitlesAsync([query], ct);
        if (words.Length <= MaxShortNameWords && await AnswerShortNameAsync(index, query, words, exact, filters, limit, ct) is { } known)
        {
            return known;
        }

        // "gl" is also some obscure title. What readers mean by the word counts for more than that.
        if (exact.Count > 0 && !(MostPopular(index, exact)?.Rank > FamousRank
            && Themes(index).Read(query) is { Rules.Count: > 0, Unread.Count: 0, Written.Count: 0 }))
        {
            return null;
        }

        // "love my cat-like classmate", "comes in like a": a piece of a title, whatever its words say.
        if (words.Length >= MinTitlePieceWords && await semanticSearcher.IsPartOfTitleAsync(query, ct)
            && Themes(index).Read(query) is not { Rules.Count: > 0, Unread.Count: 0 })
        {
            return null;
        }

        if (request.WorksOf is { } work && await FindSeriesAsync(index, work, VisibleTo(index, filters), ct) is { } made)
        {
            var works = WorksOfSameCreators(index, made, index.Plan(filters), limit);
            if (works.Count > 0)
            {
                return Answer(await semanticSearcher.HydrateAsync(works, ct));
            }
        }

        if (await AnswerWrappedTitleAsync(index, query, filters, limit, ct) is { } titled)
        {
            return titled;
        }

        if (request.LikeText is { } like && similar is not null
            && await AnswerLikeAsync(index, request, like, filters, limit, ct) is { } resembling)
        {
            return resembling;
        }

        return request.LikeText is null || request.Weak
            ? await AnswerThemesAsync(index, query, SearchRequest.ReadFacts(query, DateTime.UtcNow.Year), filters, limit, ct)
                ?? await AnswerCharacterAsync(index, query, filters, limit, ct)
            : null;
    }

    private static DescriptiveSearchOutcome Answer(IReadOnlyList<MangaBakaRecommendation> items, IReadOnlyList<string>? excluded = null) =>
        new(items, [], excluded ?? [], false);

    private const int MaxShortNameWords = 3;

    private const int MinTitlePieceWords = 3;

    /// <summary>How much better known a series has to be before a shortened form of its title beats an exact title.</summary>
    private const int FameLead = 8;

    private const int FamousRank = 1500;

    /// <summary>
    /// "aot", "hnk", "omniscient": initials or the first words of a well-known title. An obscure series that
    /// happens to be called exactly that comes after it.
    /// </summary>
    private async Task<DescriptiveSearchOutcome?> AnswerShortNameAsync(
        VectorIndex index, string query, string[] words, IReadOnlySet<long> exact, RecommendationFilters? filters, int limit, CancellationToken ct)
    {
        var plan = index.Plan(filters);
        bool Shown(long id) => index.TryGetRow(id, out var row) && index.Matches(row, plan);
        var exactRank = MostPopular(index, exact.Where(Shown))?.Rank ?? int.MaxValue;
        var leaders = new List<long>();

        // "gl" and "bl" are initials of something famous as well, and nobody means that.
        if (Themes(index).Read(query) is { Rules.Count: > 0, Unread.Count: 0, Written.Count: 0 })
        {
            return null;
        }

        if (words.Length == 1 && words[0].Length is >= 2 and <= 8 && !semanticSearcher.IsCommonWord(words[0])
            && (await AbbreviationsAsync(index, ct)).TryGetValue(words[0], out var ids))
        {
            leaders.AddRange(ids.Where(Shown));
        }

        // A theme is meant as one, whatever famous title begins with the word.
        if (leaders.Count == 0 && query.Length >= 4 && !semanticSearcher.IsCreator(query) && Themes(index).Read(query).Unread.Count > 0
            && MostPopular(index, (await semanticSearcher.TitlesStartingAsync(query, ct)).Where(Shown)) is { Rank: <= FamousRank } famous)
        {
            leaders.Add(famous.Id);
        }

        if (leaders.Count == 0 || MostPopular(index, leaders)!.Value.Rank > exactRank / FameLead)
        {
            return null;
        }

        var smart = await semanticSearcher.SearchAsync(query, filters, limit, ct);
        return smart.Unavailable
            ? null
            : new DescriptiveSearchOutcome(Merge(await semanticSearcher.HydrateAsync(leaders, ct), smart.Items, limit), [], [], false) { Named = true };
    }

    private const int MaxCharacterWords = 4;

    private static readonly HashSet<string> NotInNames = new(StringComparer.Ordinal) { "i", "am", "my", "me", "we", "no", "not", "who", "how", "why" };

    /// <summary>More synopses than this hold the words, so they are ordinary words and not somebody's name.</summary>
    private const int CharacterSynopses = 40;

    /// <summary>"levi ackerman", "the one with eren yeager": a name the synopses hold and no title does.</summary>
    private async Task<DescriptiveSearchOutcome?> AnswerCharacterAsync(
        VectorIndex index, string query, RecommendationFilters? filters, int limit, CancellationToken ct)
    {
        var bare = CharacterTailRegex().Replace(CharacterLeadRegex().Replace(query, string.Empty), string.Empty);
        var words = CatalogueText.Tokenize(bare).Where(w => w is not "and").ToArray();
        if (synopses is null || words.Length is 0 or > MaxCharacterWords || words.Any(w => w.Length < 2 || Stopwords.Contains(w) || NotInNames.Contains(w))
            || Themes(index).Read(bare).Unread.Count == 0)
        {
            return null;
        }

        var plan = index.Plan(filters);
        async Task<List<long>> HoldingAsync(string[] terms)
        {
            var ids = await synopses.HoldingAsync(terms, CharacterSynopses, id => index.TryGetRow(id, out _), index.Count, ct);
            return [.. ids.Where(id => index.TryGetRow(id, out var row) && index.Matches(row, plan))
                    .OrderBy(id => MostPopular(index, [id])!.Value.Rank)];
        }

        var smart = await semanticSearcher.SearchAsync(bare, filters, limit, ct);
        if (smart.Unavailable || smart.Credits.Count > 0 || smart.CorrectedQuery is not null || HoldsMostOf(smart.Items, query, words)
            || (words.Length > 1 && (await semanticSearcher.NearTitlesAsync(query, ct)).Any(t => t.Value > 0)))
        {
            return null;
        }

        // A synopsis writes a full name as one, or one part of it is rare. "camping girls" is neither.
        var rare = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        foreach (var word in words.Distinct().Where(w => !semanticSearcher.IsCommonWord(w)))
        {
            if (await HoldingAsync([word]) is { Count: > 0 } holding)
            {
                rare[word] = holding;
            }
        }

        var heads = FranchiseHeads(index, plan, (await HoldingAsync([string.Join(' ', words)])).Take(5), AbbreviationRank);
        if (heads.Count == 0 && words.Length > 1 && rare.Count > 0)
        {
            heads = FranchiseHeads(index, plan, (await HoldingAsync(words)).Take(5), AbbreviationRank);
        }

        var titled = smart.Items.Take(5).SelectMany(i => CatalogueText.Tokenize(i.Title)).ToHashSet(StringComparer.Ordinal);

        // Synopses often give a first name only. "heo killer" is a misspelling and no full name.
        var fullName = words.Length > 1 && !words.Any(semanticSearcher.IsCommonWord);
        foreach (var word in words.Where(w => fullName && !titled.Contains(w)))
        {
            if (heads.Count == 0)
            {
                heads = FranchiseHeads(index, plan, rare.GetValueOrDefault(word, []).Take(5), AbbreviationRank);
            }
        }

        if (heads.Count == 0)
        {
            // "Naruto: Sasuke's Story" and the fan works name the character; the series they come from is meant.
            heads = FranchiseHeads(
                index, plan,
                smart.Items.Take(5).Where(i => CatalogueText.Tokenize(i.Title).Any(w => w.Length >= 4 && words.Contains(w)))
                    .Select(i => long.Parse(i.ProviderId, System.Globalization.CultureInfo.InvariantCulture)),
                FamousRank);
        }

        if (heads.Count == 0)
        {
            return null;
        }

        var items = await semanticSearcher.HydrateAsync(heads, ct);
        var called = (await semanticSearcher.ExactTitlesAsync([bare], ct)).Count > 0;
        return new DescriptiveSearchOutcome(
            called ? Merge([.. smart.Items.Take(1), .. items], smart.Items, limit) : Merge(items, smart.Items, limit), [], [], false) { Named = true };
    }

    /// <summary>One of the first titles holds nearly everything typed, so the query is that title with a slip in it.</summary>
    private static bool HoldsMostOf(IReadOnlyList<MangaBakaRecommendation> items, string query, string[] content)
    {
        var typed = CatalogueText.Tokenize(query);
        return items.Take(3).Select(i => CatalogueText.Tokenize(i.Title)).Any(title =>
            (content.Length > 1 && content.All(title.Contains)) || (typed.Count(title.Contains) is >= 3 and var held && held * 3 >= typed.Length * 2));
    }

    /// <summary>The best-known series of each one's franchise, in the order given.</summary>
    private static List<long> FranchiseHeads(VectorIndex index, FilterPlan plan, IEnumerable<long> ids, int worstRank)
    {
        var rows = ids.Where(id => index.TryGetRow(id, out _)).Select(id => index.TryGetRow(id, out var row) ? row : 0).ToList();
        var heads = rows.Select(index.FranchiseAt).Where(f => f != VectorIndex.Unknown).Distinct().ToDictionary(f => f, _ => -1);
        for (var row = 0; row < index.Count && heads.Count > 0; row++)
        {
            if (heads.TryGetValue(index.FranchiseAt(row), out var best) && index.Matches(row, plan)
                && (best < 0 || PopularityKey(index, row) < PopularityKey(index, best)))
            {
                heads[index.FranchiseAt(row)] = row;
            }
        }

        return [.. rows.Select(row => heads.GetValueOrDefault(index.FranchiseAt(row), -1) is >= 0 and var head ? head : row).Distinct()
            .Where(row => PopularityKey(index, row) <= worstRank).Select(index.IdAt)];
    }

    [GeneratedRegex(@"^(?:(?:(?:the|a|that)\s+)?(?:one|manga|manhwa|manhua|webtoon|series|comic|anime)\s+(?:with|where|about|that\s+has)|(?:what|which)\s+(?:manga|manhwa|manhua|webtoon|series|comic|anime)\s+(?:is|has|are|does|did)|where\s+is|who\s+is|characters?)\s+(?:the\s+characters?\s+)?", RegexOptions.IgnoreCase)]
    private static partial Regex CharacterLeadRegex();

    [GeneratedRegex(@"\s+(?:from|in|appear(?:s)?(?:\s+in)?|manga|manhwa|manhua|webtoon|anime|character)?\s*[?.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex CharacterTailRegex();

    private async Task<Dictionary<string, long[]>> AbbreviationsAsync(VectorIndex index, CancellationToken ct)
    {
        if (_abbreviations.TryGetValue(index, out var known))
        {
            return known;
        }

        var ranks = new Dictionary<long, int>();
        for (var row = 0; row < index.Count; row++)
        {
            if (index.PopularityAt(row) is > 0 and <= AbbreviationRank and var rank)
            {
                ranks[index.IdAt(row)] = rank;
            }
        }

        var built = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        foreach (var (id, title) in await semanticSearcher.TitlesOfAsync([.. ranks.Keys], ct))
        {
            foreach (var initials in Initials(title))
            {
                if (!built.TryGetValue(initials, out var ids))
                {
                    built[initials] = ids = [];
                }

                ids.Add(id);
            }
        }

        known = built.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(id => ranks[id]).Take(5).ToArray(), StringComparer.Ordinal);
        _abbreviations.AddOrUpdate(index, known);
        return known;
    }

    /// <summary>First letters of the title and of its part before a colon, with and without the small words.</summary>
    internal static IEnumerable<string> Initials(string title)
    {
        var main = title.Split([':', '~', '('], 2)[0];
        return new[] { title, main }
            .SelectMany(t => new[] { t, t.Replace("'", string.Empty).Replace("’", string.Empty) })
            .Select(CatalogueText.Tokenize)
            .Where(words => words.Length is >= 2 and <= 12)
            .SelectMany(words => new[] { words, words.Where(w => !SmallWords.Contains(w)).ToArray() })
            .Where(words => words.Length is >= 2 and <= 8 && words.All(w => w[0] is (>= 'a' and <= 'z') or (>= '0' and <= '9')))
            .Select(words => string.Concat(words.Select(w => w[0])))
            .Distinct();
    }

    private static readonly HashSet<string> SmallWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "in", "to", "on", "and", "for", "no", "wa", "ga", "wo", "ni", "de", "s",
    };

    /// <summary>"read berserk online", "vinland saga chapter 12": the same search without the wrapping.</summary>
    private async Task<DescriptiveSearchOutcome?> AnswerWrappedTitleAsync(
        VectorIndex index, string query, RecommendationFilters? filters, int limit, CancellationToken ct)
    {
        var text = query;
        for (var i = 0; i < 4; i++)
        {
            var bare = NameTailRegex().Replace(text, string.Empty).Trim();
            if (bare == text)
            {
                bare = NameLeadRegex().Replace(text, string.Empty).Trim();
            }

            if (bare == text || bare.Length < 2)
            {
                return null;
            }

            text = bare;
            var exact = await semanticSearcher.ExactTitlesAsync([text], ct);
            var words = CatalogueText.Tokenize(text);
            if (words.Length is > 0 and <= MaxShortNameWords
                && await AnswerShortNameAsync(index, text, words, exact, filters, limit, ct) is { } known)
            {
                return known;
            }

            if (MostPopular(index, exact) is not { } title)
            {
                continue;
            }

            // "romance manga" ends in a title too, an obscure one. The theme is the likelier meaning.
            var facts = SearchRequest.ReadFacts(text, DateTime.UtcNow.Year);
            if (title.Rank > FamousRank && (facts.Text.Length == 0 || Themes(index).Read(facts.Text).Unread.Count == 0))
            {
                return null;
            }

            var smart = await semanticSearcher.SearchAsync(text, filters, limit, ct);
            return smart.Unavailable ? null : new DescriptiveSearchOutcome(smart.Items, [], [], false) { Named = true, Credits = smart.Credits };
        }

        return null;
    }

    /// <summary>
    /// Whether the viewer may know a series exists. The series a request names is shown back on every card as
    /// its reason, so it is held to their rating limit and never-show list like the results are.
    /// </summary>
    internal static Func<long, bool> VisibleTo(VectorIndex index, RecommendationFilters? filters)
    {
        var plan = index.Plan(RecommendationFilters.None with { ContentRatings = filters?.ContentRatings, Hidden = filters?.Hidden });
        return id => !plan.Impossible && index.TryGetRow(id, out var row) && index.Matches(row, plan);
    }

    /// <summary>The most popular series a piece of text names, or null.</summary>
    private async Task<long?> FindSeriesAsync(VectorIndex index, string text, Func<long, bool> visible, CancellationToken ct)
    {
        List<long> titles = [.. (await semanticSearcher.ExactTitlesAsync([text], ct)).Where(visible)];
        if (titles.Count == 0)
        {
            titles = [.. (await semanticSearcher.CloseTitlesAsync(text, ct)).Where(visible)];
        }

        return MostPopular(index, titles) is { } found ? found.Id : null;
    }

    private static (long Id, int Rank)? MostPopular(VectorIndex index, IEnumerable<long> ids)
    {
        (long Id, int Rank)? best = null;
        foreach (var id in ids)
        {
            var rank = index.TryGetRow(id, out var row) && index.PopularityAt(row) != VectorIndex.Unknown
                ? index.PopularityAt(row)
                : int.MaxValue;
            if (best is null || rank < best.Value.Rank)
            {
                best = (id, rank);
            }
        }

        return best;
    }

    private static List<long> WorksOfSameCreators(VectorIndex index, long id, FilterPlan plan, int limit)
    {
        if (!index.TryGetRow(id, out var seed))
        {
            return [];
        }

        var creators = index.AuthorsAt(seed).Length > 0 ? index.AuthorsAt(seed) : index.ArtistsAt(seed);
        var franchise = index.FranchiseAt(seed);
        var rows = new List<int>();
        for (var row = 0; row < index.Count && creators.Length > 0; row++)
        {
            if (row == seed || !index.Matches(row, plan))
            {
                continue;
            }

            if (index.AuthorsAt(row).IndexOfAny(creators) >= 0 || index.ArtistsAt(row).IndexOfAny(creators) >= 0)
            {
                rows.Add(row);
            }
        }

        return [.. rows.OrderBy(row => franchise != VectorIndex.Unknown && index.FranchiseAt(row) == franchise)
            .ThenBy(row => PopularityKey(index, row)).Take(limit).Select(index.IdAt)];
    }

    private async Task<DescriptiveSearchOutcome?> AnswerLikeAsync(
        VectorIndex index, SearchRequest request, string text, RecommendationFilters? filters, int limit, CancellationToken ct)
    {
        var (seeds, rest) = await ReadLikedAsync(index, text, request.Weak ? WeakTitleRank : int.MaxValue, VisibleTo(index, filters), ct);
        if (seeds.Count == 0)
        {
            return null;
        }

        var condition = SearchRequest.ReadFacts(rest, DateTime.UtcNow.Year);
        if (condition is { Length: LengthWish.Shorter, MaxChapters: not null } && index.TryGetRow(seeds[0], out var seed))
        {
            condition = condition with { MaxChapters = index.ChaptersAt(seed) is > 0 and < 160 and var length ? Math.Max(length / 2, 10) : 80 };
        }

        var wished = Merge(request, condition);
        var parsed = ParseQuery($"{request.Text} , {condition.Text}");
        var vocabulary = Themes(index);
        var themes = vocabulary.Read(parsed.PositiveText).Rules.Take(MaxThemes).ToList();
        var own = filters ?? RecommendationFilters.None;
        var allowed = own with { Rules = [.. own.Rules ?? [], .. Exclusions(vocabulary, parsed.NegatedTerms)] };
        var stated = wished.Narrow(allowed);
        var items = await similar!.LikeAsync(seeds, stated with { Rules = [.. stated.Rules!, .. themes] }, limit, ct);

        // A theme is a matter of degree, so it gives way first. A stated fact holds unless nothing fits it.
        if (items.Count < Math.Min(limit, ThinAnswer) && themes.Count > 0)
        {
            items = Merge(items, await similar.LikeAsync(seeds, stated, limit, ct), limit);
        }

        if (items.Count == 0 && wished.HasFacts)
        {
            items = await similar.LikeAsync(seeds, allowed, limit, ct);
        }

        // Somebody asking for something like X has X, its sequels and its spin-offs.
        var franchises = seeds.Select(id => index.TryGetRow(id, out var row) ? index.FranchiseAt(row) : VectorIndex.Unknown)
            .Where(f => f != VectorIndex.Unknown).ToHashSet();
        items = [.. items.Where(i => !long.TryParse(i.ProviderId, out var id)
            || (!seeds.Contains(id) && !(index.TryGetRow(id, out var row) && franchises.Contains(index.FranchiseAt(row)))))];
        return items.Count == 0 ? null : Answer(items, [.. parsed.NegatedTerms.Where(t => Reads(vocabulary, t))]);
    }

    private static SearchRequest Merge(SearchRequest a, SearchRequest b) => a with
    {
        Types = b.Types ?? a.Types,
        Statuses = b.Statuses ?? a.Statuses,
        YearMin = b.YearMin ?? a.YearMin,
        YearMax = b.YearMax ?? a.YearMax,
        MinChapters = b.MinChapters ?? a.MinChapters,
        MaxChapters = b.MaxChapters ?? a.MaxChapters,
    };

    /// <summary>Titles from the left as far as they go, longest first, then whatever condition follows them.</summary>
    private async Task<(List<long> Seeds, string Condition)> ReadLikedAsync(
        VectorIndex index, string text, int worstRank, Func<long, bool> visible, CancellationToken ct)
    {
        var seeds = new List<long>();
        var rest = text.Trim(' ', '?', '.', '!');
        while (rest.Length > 0 && seeds.Count < MaxLikedTitles)
        {
            var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var found = false;
            for (var length = Math.Min(MaxTitleWords, words.Length); length > 0 && !found; length--)
            {
                var candidate = string.Join(' ', words, 0, length);
                var after = string.Join(' ', words[length..]);
                if (after.Length > 0 && !candidate.EndsWith(',') && !TitleJoinRegex().IsMatch(after) && !ConditionStartRegex().IsMatch(after))
                {
                    continue;
                }

                foreach (var form in new[] { candidate.TrimEnd('?', '.', '!', ',', ';'), candidate.Trim('"', '\'', ',', '.', '?', '!', ';') }.Distinct())
                {
                    // "pandora hearts" is PandoraHearts, not the one obscure series spelt with the space.
                    var joined = form.Contains(' ') ? form.Replace(" ", string.Empty) : null;
                    if (MostPopular(index, (await semanticSearcher.ExactTitlesAsync(joined is null ? [form] : [form, joined], ct)).Where(visible)) is { } title
                        && title.Rank <= worstRank)
                    {
                        seeds.Add(title.Id);
                        rest = after;
                        if (candidate.EndsWith(','))
                        {
                            rest = ", " + rest;
                        }

                        found = true;
                        break;
                    }
                }
            }

            if (!found)
            {
                // Nothing exact here: the words up to the condition may be a misspelt or cut-off title.
                var end = 1;
                while (end < words.Length && !words[end - 1].EndsWith(',') && !ConditionStartRegex().IsMatch(words[end]) && words[end] is not ("and" or "or"))
                {
                    end++;
                }

                var guess = string.Join(' ', words, 0, end).Trim(',', '"', ' ');
                if (worstRank == int.MaxValue && guess.Length >= 3 && !ConditionStartRegex().IsMatch(guess)
                    && MostPopular(index, (await semanticSearcher.CloseTitlesAsync(guess, ct)).Where(visible)) is { } close)
                {
                    seeds.Add(close.Id);
                    rest = string.Join(' ', words[end..]);
                    found = true;
                }
            }

            if (!found)
            {
                break;
            }

            var next = TitleJoinRegex().Replace(rest, string.Empty);
            if (next == rest || ConditionStartRegex().IsMatch(next))
            {
                rest = next;
                break;
            }

            rest = next;
        }

        return (seeds, rest);
    }

    private static IEnumerable<CatalogueRule> Exclusions(ThemeVocabulary vocabulary, IReadOnlyList<string> negated) =>
        negated.Where(term => Reads(vocabulary, term)).SelectMany(term => vocabulary.Read(term).Rules)
            .Select(rule => rule with { Mode = CatalogueRules.None });

    private static bool Reads(ThemeVocabulary vocabulary, string term) => vocabulary.Read(term) is { Unread.Count: 0, Rules.Count: > 0 };

    private ThemeVocabulary Themes(VectorIndex index) => _themes.GetValue(
        index, i => new ThemeVocabulary(store.GetVocab().Values, i.GenreVocabulary.Keys));

    /// <summary>
    /// A request whose every word is a theme or a stated fact is a filter in sentence form, so it is answered
    /// as one: every theme held, ranked by how central they are and by fame.
    /// </summary>
    private async Task<DescriptiveSearchOutcome?> AnswerThemesAsync(
        VectorIndex index, string query, SearchRequest facts, RecommendationFilters? filters, int limit, CancellationToken ct)
    {
        var parsed = ParseQuery(facts.Text.Length > 0 ? facts.Text : query);
        var vocabulary = Themes(index);
        var themes = facts.Text.Length > 0 ? vocabulary.Read(parsed.PositiveText) : new ThemeVocabulary.Reading([], []);
        var excluded = Exclusions(vocabulary, parsed.NegatedTerms).ToList();
        var stated = facts.HasFacts || facts.Best || facts.Manga;
        if (themes.Unread.Count > 0 || themes.Rules.Count > MaxThemes || (themes.Rules.Count == 0 && !stated)
            || !parsed.NegatedTerms.All(t => Reads(vocabulary, t)))
        {
            return null;
        }

        // "the hero, the demon and the villain" reads as two themes and is a title with a word missing.
        if (!stated && (semanticSearcher.IsCreator(query) || (await semanticSearcher.NearTitlesAsync(query, ct)).Any(t => t.Value > 0)
            || (CatalogueText.Tokenize(query).Length > MaxShortNameWords && await semanticSearcher.IsPartOfTitleAsync(query, ct))))
        {
            return null;
        }

        if (!stated && themes.Rules.Count > 1)
        {
            var words = CatalogueText.Tokenize(query);
            var smart = await semanticSearcher.SearchAsync(query, filters, limit, ct);
            if (words.Length > MaxShortNameWords
                ? HoldsMostOf(smart.Items, query, [.. words.Where(w => !Stopwords.Contains(w))])
                : smart.Items.Take(3).Any(i => i.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && long.TryParse(i.ProviderId, out var id) && MostPopular(index, [id])!.Value.Rank <= FamousRank))
            {
                return null;
            }
        }

        // One bare theme is Smart's own case: it also knows titles that carry the word.
        if (themes.Rules.Count == 1 && !stated && excluded.Count == 0 && themes.Written.Count > 0)
        {
            return null;
        }

        var own = filters ?? RecommendationFilters.None;
        var plan = index.Plan(facts.Narrow(own) with { Rules = [.. own.Rules ?? [], .. themes.Rules, .. excluded] });
        var ranked = RankThemes(index, plan, themes, facts, limit + CollapseHeadroom, ct);
        var items = CollapseSameWork(await semanticSearcher.HydrateAsync(ranked, ct), index).Take(limit).ToList();
        if (items.Count < Math.Min(limit, ThinAnswer))
        {
            // What was said outright still holds here; "short" and "new" are too loose to insist on.
            var kept = (facts.Vague ? own : facts.Narrow(own)) with { Rules = [.. own.Rules ?? [], .. excluded] };
            var rest = await SearchAsync(query, kept, limit, refine: false, smart: null, hint: facts, remember: null, ct);
            items = Merge(items, rest.Items, limit);
        }

        return items.Count == 0 ? null : Answer(items, parsed.NegatedTerms);
    }

    private static List<long> RankThemes(
        VectorIndex index, FilterPlan plan, ThemeVocabulary.Reading themes, SearchRequest facts, int limit, CancellationToken ct)
    {
        if (plan.Impossible)
        {
            return [];
        }

        // Planned apart from the reader's own rules, which do not count towards the ranking.
        var rules = (index.Plan(new RecommendationFilters(Rules: themes.Rules)).Rules ?? []).ToArray();
        var written = (index.Plan(new RecommendationFilters(Rules:
        [
            .. themes.Rules.Select(r => new CatalogueRule(CatalogueRules.Any, [.. r.Terms.Where(t => themes.Written.Contains(t.Name))]))
                .Where(r => r.Terms.Count > 0),
        ])).Rules ?? []).SelectMany(r => r.Terms).ToArray();
        var writtenTags = written.SelectMany(t => t.TagIds ?? []).ToHashSet();
        var writtenGenres = written.Where(t => t.TagIds is null).Select(t => t.GenreId).ToHashSet();
        var manga = facts.Manga ? index.Plan(new RecommendationFilters(Types: ["manga"])) : null;
        var fame = facts.Best || rules.Length == 0 ? BestFame : ThemeFame;
        var heap = new TopRowHeap<double>(Math.Min(limit, index.Count));
        for (var row = 0; row < index.Count; row++)
        {
            if ((row & 8191) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (!index.Matches(row, plan))
            {
                continue;
            }

            var strength = 0.0;
            foreach (var rule in rules)
            {
                var best = 0.0;
                foreach (var term in rule.Terms)
                {
                    var held = term.TagIds is { } ids
                        ? TagMath.MaxClassOf(index.TagsAt(row), ids) is >= 0 and var cls ? TagMath.ClassWeight((byte)cls) : 0
                        : index.GenresAt(row).IndexOf(term.GenreId) >= 0 ? GenreStrength : 0;
                    var own = writtenTags.Count + writtenGenres.Count == 0
                        || (term.TagIds is { } tags ? writtenTags.Overlaps(tags) : writtenGenres.Contains(term.GenreId));
                    best = Math.Max(best, own ? held : held * ImpliedShare);
                }

                strength += best / rules.Length;
            }

            var score = strength + (fame * PopularityPrior(index.PopularityAt(row)));
            if (manga is not null && index.Matches(row, manga))
            {
                score += 0.15;
            }

            heap.Offer(score, row);
        }

        return [.. heap.DrainRowsDescending().Select(index.IdAt)];
    }

    /// <summary>
    /// Describes a story. Facts in a short text are meant literally and narrow the search; in a long one
    /// they are what somebody half remembers, so they only lift the series that fit.
    /// </summary>
    private async Task<DescriptiveSearchOutcome> DescribeAsync(
        string query, RecommendationFilters? filters, int limit, bool refine, IReadOnlyList<long>? smart, CancellationToken ct)
    {
        var facts = SearchRequest.ReadFacts(query, DateTime.UtcNow.Year);
        if (facts is { HasFacts: true, Vague: false } && facts.Text.Length > 0 && CatalogueText.Tokenize(query).Length <= MaxRequestWords)
        {
            var strict = await SearchAsync(facts.Text, facts.Narrow(filters), limit, refine, smart: null, hint: null, remember: (query, filters), ct);
            if (strict.Items.Count >= Math.Min(limit, ThinAnswer))
            {
                return strict;
            }
        }

        return await SearchAsync(query, filters, limit, refine, smart, facts.HasFacts ? facts : null, remember: (query, filters), ct);
    }

    private const int HintedDepth = 150;

    /// <summary>What a stated type or year adds to a score. Anything from 0.06 to 0.3 measured the same on 616 real questions.</summary>
    private const float FactBonus = 0.12f;

    private const float HintRerankShare = 0.5f;

    /// <summary>Facts in a long description, as a bonus: people are right about the type nine times in ten, not always.</summary>
    private sealed class FactHints(VectorIndex index, FilterPlan? type, int? yearMin, int? yearMax)
    {
        private const int YearSlack = 2;

        public static FactHints? Of(VectorIndex index, SearchRequest? stated)
        {
            // Half the series people call a manhua are Korean.
            var types = stated?.Types is { } named ? named.Contains("manhua") ? ["manhua", "manhwa"] : named : null;
            var worded = stated is { Length: LengthWish.None, Age: AgeWish.None };
            return types is null && !(worded && (stated!.YearMin ?? stated.YearMax) is not null)
                ? null
                : new FactHints(
                    index, types is null ? null : index.Plan(new RecommendationFilters(Types: types)),
                    worded ? stated!.YearMin - YearSlack : null, worded ? stated!.YearMax + YearSlack : null);
        }

        private bool TypeFits(int row) => type is not null && index.Matches(row, type);

        private bool YearFits(int row) =>
            (yearMin ?? yearMax) is not null && index.YearAt(row) is > 0 and var year && !(year < yearMin) && !(year > yearMax);

        public float BonusAt(int row) => (TypeFits(row) ? FactBonus : 0f) + (YearFits(row) ? FactBonus : 0f);

        public float[] Keep(float[] scores)
        {
            var kept = new float[scores.Length];
            for (var row = 0; row < scores.Length; row++)
            {
                kept[row] = (type is null || TypeFits(row)) && ((yearMin ?? yearMax) is null || YearFits(row)) ? scores[row] : float.NegativeInfinity;
            }

            return kept;
        }
    }

    private static List<MangaBakaRecommendation> Merge(
        IReadOnlyList<MangaBakaRecommendation> first, IReadOnlyList<MangaBakaRecommendation> second, int limit) =>
        [.. first.Concat(second).DistinctBy(i => i.ProviderId).Take(limit)];
}

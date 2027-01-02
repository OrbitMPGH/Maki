using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Embedding;

/// <summary>
/// The parts of a query that are facts about the series rather than its story: "completed romance manhwa
/// from the 2010s", "something like Berserk but shorter", "other manga by the author of Monster".
/// </summary>
/// <param name="Text">What is left once the facts and the request wording are taken out.</param>
/// <param name="LikeText">The words that should name the series to resemble, conditions after it included.</param>
/// <param name="WorksOf">The words that should name a series whose creator is asked for.</param>
internal sealed partial record SearchRequest(
    string Text,
    string? LikeText = null,
    string? WorksOf = null,
    IReadOnlyList<string>? Types = null,
    IReadOnlyList<string>? Statuses = null,
    int? YearMin = null,
    int? YearMax = null,
    int? MinChapters = null,
    int? MaxChapters = null,
    bool Manga = false,
    bool Best = false,
    LengthWish Length = LengthWish.None,
    AgeWish Age = AgeWish.None)
{
    /// <summary>How long "short" and "long" are when the query gives no number.</summary>
    internal const int ShortChapters = 50;

    internal const int LongChapters = 200;

    private const int NewYears = 3;

    private const int OldYears = 20;

    /// <summary>A "like X" cue this far into a long text is a comparison inside a story.</summary>
    private const int MaxLikeWords = 24;

    public bool HasFacts =>
        Types is not null || Statuses is not null || YearMin is not null || YearMax is not null
        || MinChapters is not null || MaxChapters is not null;

    [GeneratedRegex(@"\b(?:manhwas?|web\s?toons?|korean\s+(?:manga|comics?|webcomics?))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ManhwaRegex();

    [GeneratedRegex(@"\b(?:manhuas?|chinese\s+(?:manga|comics?|webcomics?))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ManhuaRegex();

    [GeneratedRegex(@"\b(?:mangas?|japanese\s+comics?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MangaRegex();

    [GeneratedRegex(@"\bnot\s+(?:an?\s+)?(?:manhwas?|manhuas?|mangas?|web\s?toons?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotTypeRegex();

    private const string StatusLead =
        @"(?<lead>\b(?:it(?:'s|\s+is)|that(?:'s|\s+is|\s+are|\s+has|\s+have)|which\s+(?:is|are)|is|are|has|must\s+be|should\s+be|already|been|and|but|preferably|ideally|only)\s+(?:already\s+|been\s+|fully\s+|is\s+)*)?";

    /// <summary>What follows when the word is about somebody's life: "finished school", "ended up", "still running from".</summary>
    private const string StatusStop =
        @"(?!\s+(?:up|off|with\s+(?:his|her|their)|his|her|their|its|my|the|an?|(?:high\s+)?school|college|university|training|work(?:ing)?\b|away|from|into|after)\b)";

    [GeneratedRegex(StatusLead + @"(?<!\b(?:he|she|they|i|you|we|never|had|gets?|got|just)\s+)\b(?<word>completed?|finished|concluded|ended)\b" + StatusStop + @"(?<noun>\s+(?:series|stories|story|works?|ones?|only|preferred))?", RegexOptions.IgnoreCase)]
    private static partial Regex CompletedRegex();

    [GeneratedRegex(StatusLead + @"\b(?<word>ongoing|on-going|still\s+(?:running|releasing|publishing|updating)|currently\s+(?:running|releasing|publishing))\b" + StatusStop + @"(?<noun>\s+(?:series|stories|story|works?|ones?|only|preferred))?", RegexOptions.IgnoreCase)]
    private static partial Regex OngoingRegex();

    private const string WorkWords =
        @"(?:mangas?|manhwas?|manhuas?|web\s?toons?|comics?|series|stories|story|titles?|works?|ones?|romances?|romcoms?|comed(?:y|ies)|shoujo|shounen|shonen|seinen|josei|isekai|fantasy|horror|action|thrillers?|psychological|harem|yuri|yaoi|bl|gl|drama|adventure|mystery|slice\s+of\s+life|sci-?fi|mechas?|sports|murim|historical|villainess|regression)";

    [GeneratedRegex(WorkWords + @"[\s,;:(-]*$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkBeforeRegex();

    [GeneratedRegex(@"^[\s-]*" + WorkWords + @"\b", RegexOptions.IgnoreCase)]
    private static partial Regex WorkAfterRegex();

    /// <summary>
    /// A status only counts where it is said of the series: beside a word for one or a genre, set apart by a comma,
    /// or in a phrase such as "that is". "After the world ended" and "a knight who has finished" are the story.
    /// </summary>
    private static bool IsAboutTheSeries(Match match, string text)
    {
        var before = text[..match.Index].TrimEnd();
        var after = text[(match.Index + match.Length)..].TrimStart();
        var lead = match.Groups["lead"].Value.TrimStart().ToLowerInvariant();
        var wholeEnd = after.Length == 0 || ",;.!?)".Contains(after[0]);
        return match.Groups["noun"].Success
            || before.Length == 0 || ",;.(-".Contains(before[^1])
            || WorkBeforeRegex().IsMatch(before) || WorkAfterRegex().IsMatch(after)
            || (wholeEnd && (lead.Length == 0
                ? match.Groups["word"].Value.StartsWith("complete", StringComparison.OrdinalIgnoreCase) || match.Groups["word"].Value.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                : lead.Split(' ')[0] is "it's" or "it" or "that's" or "that" or "which" or "must" or "should" or "preferably" or "ideally" or "only" or "but" or "and"));
    }

    /// <summary>"In his 20s" is an age, and so is a bare "20s" to "50s": as years those are only ever written "the 20s".</summary>
    [GeneratedRegex(@"\b(?:(?:from|in|of|since|during)\s+)?(?:the\s+)?(?:(?<part>early|mid|late)[\s-]+)?(?:(?<century>19|20)(?<decade>[0-9])0|(?<!\b(?:his|her|their|my|your|its)\s+(?:(?:early|mid|late)[\s-]+)?)(?:(?<decade>[016-9])0|(?<=\bthe\s+(?:(?:early|mid|late)[\s-]+)?)(?<decade>[2-5])0))(?:'?s|’s)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DecadeRegex();

    [GeneratedRegex(@"\b(?<how>before|pre|prior\s+to|older\s+than|after|post|since|newer\s+than|later\s+than|from|in|released\s+in|published\s+in)[\s-]+(?<year>19[5-9][0-9]|20[0-4][0-9])\b(?:\s+(?<onward>onwards?|or\s+(?:later|newer)|and\s+(?:later|newer)|\+))?", RegexOptions.IgnoreCase)]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"\b(?:(?:with|that\s+has|that\s+have|having|has)\s+)?(?<how>under|less\s+than|fewer\s+than|below|at\s+most|max(?:imum)?(?:\s+of)?|up\s+to|no\s+more\s+than|over|more\s+than|at\s+least|above|min(?:imum)?(?:\s+of)?)\s+(?<n>[0-9]{1,4})\s*(?<unit>chapters?|chs?|chaps?|volumes?|vols?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CountRegex();

    [GeneratedRegex(@"\b(?:with\s+)?(?<n>[0-9]{1,4})\s*(?:\+|or\s+more|plus)\s*(?<unit>chapters?|chs?|chaps?|volumes?|vols?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlusCountRegex();

    [GeneratedRegex(@"\b(?:one|single|1)[\s-]+volumes?\b", RegexOptions.IgnoreCase)]
    private static partial Regex OneVolumeRegex();

    [GeneratedRegex(@"\b(?:(?:but|and|that(?:'s|\s+is)|is|are|pretty|fairly|very|really|a\s+bit)\s+)*(?:short(?:er|ish)?|quick|not\s+(?:too|very|that)\s+long)\b(?!\s+(?:hair|haired|girl|boy|guy|man|woman|kid|stature|temper|tempered|film))", RegexOptions.IgnoreCase)]
    private static partial Regex ShortRegex();

    [GeneratedRegex(@"\b(?:(?:but|and|that(?:'s|\s+is)|is|are|pretty|fairly|very|really)\s+)*(?:long(?:er)?[\s-]+running|long(?:er)?)\b(?!\s+(?:hair|haired|lost|ago|time|distance|dead|forgotten|sword|legs?|way|term|as|before|after))", RegexOptions.IgnoreCase)]
    private static partial Regex LongRegex();

    [GeneratedRegex(@"\b(?:new(?:er|est)?|recent(?:ly\s+(?:released|published))?|latest)\b(?:\s+(?:one|ones|releases?))?(?:\s+from\s+the\s+last\s+(?:couple(?:\s+of)?|few)\s+years)?(?!\s+(?:world|life|school|student|girl|boy|job|family|body|home|town|city|girlfriend|boyfriend|neighbou?r|teacher|friend|japan|day|era|setting|society|times?|transfer))", RegexOptions.IgnoreCase)]
    private static partial Regex NewRegex();

    [GeneratedRegex(@"\b(?:old(?:er)?|classic|vintage|retro|old[\s-]?school)\b(?!\s+(?:man|men|woman|lady|guy|friend|girl|boy|sister|brother|than|person|people|house|book|age|years?|days|japan|couple|dude|grandfather|grandmother))(?<!\byears?\s+old)", RegexOptions.IgnoreCase)]
    private static partial Regex OldRegex();

    [GeneratedRegex(@"(?<!\bfeel[\s-])\b(?:(?:the|some|any|a|really)\s+)*(?:best|top(?:\s+(?:10|20|50|100|rated))?|most\s+popular|popular|highest\s+rated|highly\s+rated|good|great|amazing|decent|solid|must[\s-]read|famous|well[\s-]known|recommended)\b(?!\s+(?:friends?|budd(?:y|ies)|girls?|boys?|wife|husband|people|person|guys?|idols?|actors?|actress))", RegexOptions.IgnoreCase)]
    private static partial Regex BestRegex();

    // A cue word on its own is too weak: "a boy who looks like a girl" compares inside the story.
    [GeneratedRegex(@"(?:^\s*|\b(?:mangas?|manhwas?|manhuas?|web\s?toons?|comics?|series|stories|story|titles?|something|anything|stuff|ones?|works?|recs?|recommendations?|more|romances?|romcoms?|comed(?:y|ies)|shoujo|shounen|shonen|seinen|josei|isekai|fantasy|horror|action|thrillers?|psychological|harem|yuri|yaoi|bl|gl|drama|adventure|mystery|slice\s+of\s+life|sci-?fi|art|mechas?|sports|vibes?)\s+(?:(?:that(?:'s|\s+is|\s+are|\s+feels?|\s+reads?)|is|are|really|very|kind\s+of|kinda|sort\s+of|a\s+bit|more|pretty|closely|in\s+tone)\s+)*)(?<cue>like|similar\s+to|such\s+as|close(?:st)?\s+to|comparable\s+to|reminiscent\s+of|along\s+the\s+lines\s+of|in\s+the\s+(?:vein|style|spirit)\s+of|with\s+(?:the\s+same\s+|similar\s+)?vibes?\s+(?:as|like|of|to)|with\s+the\s+vibes?\s+of)\s+(?<title>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex LikeRegex();

    /// <summary>The same comparison after any other word, and "i've read X": evidence only when a well-known title follows.</summary>
    [GeneratedRegex(@"(?<!\b(?:looks?|looked|looking|feels?|felt|acts?|acted|acting|sounds?|seems?|smells?|treats?|treated|lives?|living|behaves?|dress(?:es|ed)?|just|turns?|transforms?|nothing|not|would|i|you|we|they|he|she|people|who)\s+)(?<=\s)(?<cue>like|similar\s+to|such\s+as|as\s+\w+\s+as|(?:i(?:'?ve|\s+have)\s+)?(?:already\s+)?(?:read|finished|loved|liked|enjoyed))\s+(?<title>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex LooseLikeRegex();

    [GeneratedRegex(@"^\s*(?:if\s+(?:i|you)\s+(?:really\s+)?(?:like[ds]?|love[ds]?|enjoy(?:ed)?)|i\s+(?:just\s+|really\s+)?(?:finished|read|loved?|liked?|enjoyed)|(?:recommendations?|recs?|suggestions?|something|manga|manhwa)\s+for\s+(?:fans\s+of|people\s+who\s+(?:like|love)d?)|for\s+fans\s+of|same\s+vibes?\s+as|vibes?\s+(?:of|like))\s+(?<title>.+?)(?:[,.?!]?\s*(?:what\s+(?:should|do|can|else|to|now|next)\b.*|then\s+what\b.*|(?:any|what|looking\s+for|need|want)\b.*\b(?:similar|like\s+(?:it|this|that)|recommendations?|recs?|next)\b.*))?\s*[?.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex LikedRegex();

    [GeneratedRegex(@"^\s*(?<title>.+?)\s+(?:like\s+(?:mangas?|manhwas?|manhuas?|series|web\s?toons?|stor(?:y|ies))|recommendations?|recs|alternatives?|vibes?|but)\b(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex LikeSuffixRegex();

    [GeneratedRegex(@"^(?<before>.*?)\b(?:(?:by|from|of)\s+)?(?:the\s+)?(?:same\s+)?(?:authors?|creators?|mangakas?|artists?|writers?|person|people|guy|one)\s+(?:of|as|behind|that\s+(?:made|wrote|drew|created|did)|who\s+(?:made|wrote|drew|created|did))\s+(?<title>.+?)\s*[?.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex WorksOfRegex();

    [GeneratedRegex(@"^\s*(?<title>.+?)(?:'s|’s)?\s+(?:authors?|creators?|mangakas?|artists?|writers?)(?:'s|’s)?(?:\s+(?:other|others|more|works?|mangas?|manhwas?|series|titles?|books?|stories))+\s*[?.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorWorksRegex();

    /// <summary>Everything allowed before "the author of X" when that is the whole request.</summary>
    [GeneratedRegex(@"^(?:\s|other|more|another|any|all|the|works?|mangas?|manhwas?|manhuas?|series|titles?|stories|story|books?|web\s?toons?|stuff|something|anything|else|new|by|from|made|written|drawn|looking|for|what|did|does|has|have)*$", RegexOptions.IgnoreCase)]
    private static partial Regex WorksLeadRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacesRegex();

    public static SearchRequest Parse(string query, int currentYear)
    {
        var text = SpacesRegex().Replace(query, " ").Trim();

        if (WorksOfRegex().Match(text) is { Success: true } works && WorksLeadRegex().IsMatch(works.Groups["before"].Value))
        {
            return new SearchRequest(text, WorksOf: works.Groups["title"].Value);
        }

        if (AuthorWorksRegex().Match(text) is { Success: true } authored)
        {
            return new SearchRequest(text, WorksOf: authored.Groups["title"].Value);
        }

        if (CatalogueText.Tokenize(text).Length <= MaxLikeWords)
        {
            if (LikeRegex().Match(text) is { Success: true } like)
            {
                return ReadFacts(text[..like.Groups["cue"].Index], currentYear) with { LikeText = like.Groups["title"].Value.Trim() };
            }

            if (LikedRegex().Match(text) is { Success: true } liked)
            {
                return new SearchRequest(string.Empty, LikeText: liked.Groups["title"].Value.Trim());
            }

            if (LooseLikeRegex().Match(text) is { Success: true } loose)
            {
                return ReadFacts(text[..loose.Groups["cue"].Index], currentYear) with { LikeText = loose.Groups["title"].Value.Trim(), Weak = true };
            }

            if (LikeSuffixRegex().Match(text) is { Success: true } suffix)
            {
                return new SearchRequest(string.Empty, LikeText: $"{suffix.Groups["title"].Value} but {suffix.Groups["rest"].Value}".Trim()) { Weak = true };
            }
        }

        return ReadFacts(text, currentYear);
    }

    /// <summary>
    /// The only facts are "short", "new" and the like, which describe people and places as often as series:
    /// "new wife", "a short girl". They count when the rest is a theme or the text names a type of comic.
    /// </summary>
    public bool Vague => Types is null && Statuses is null && !Manga && (Length != LengthWish.None || (MinChapters is null && MaxChapters is null))
        && (Age != AgeWish.None || (YearMin is null && YearMax is null));

    /// <summary>The wording only means "like X" when X turns out to be a title.</summary>
    public bool Weak { get; init; }

    /// <summary>Reads what the text states about the series and takes those words out of it.</summary>
    internal static SearchRequest ReadFacts(string text, int currentYear)
    {
        var request = new SearchRequest(text);
        var left = $" {text} ";

        bool Take(Regex pattern, out Match match)
        {
            match = pattern.Match(left);
            if (match.Success)
            {
                left = string.Concat(left.AsSpan(0, match.Index), " ", left.AsSpan(match.Index + match.Length));
            }

            return match.Success;
        }

        // Before the types go, since "completed manhwa" is what tells it from "completed his training".
        bool TakeStatus(Regex pattern)
        {
            for (var match = pattern.Match(left); match.Success; match = match.NextMatch())
            {
                if (IsAboutTheSeries(match, left))
                {
                    left = string.Concat(left.AsSpan(0, match.Index), " ", left.AsSpan(match.Index + match.Length));
                    return true;
                }
            }

            return false;
        }

        if (TakeStatus(CompletedRegex()))
        {
            request = request with { Statuses = ["completed"] };
        }
        else if (TakeStatus(OngoingRegex()))
        {
            request = request with { Statuses = ["releasing"] };
        }

        Take(NotTypeRegex(), out _);
        var manhwa = Take(ManhwaRegex(), out _);
        var manhua = Take(ManhuaRegex(), out _);
        var manga = false;
        while (Take(MangaRegex(), out _))
        {
            manga = true;
        }

        while (Take(ManhwaRegex(), out _) || Take(ManhuaRegex(), out _))
        {
        }

        if ((manhwa || manhua) && !manga)
        {
            request = request with { Types = [.. new[] { manhwa ? "manhwa" : null, manhua ? "manhua" : null }.OfType<string>()] };
        }
        else if (manga && !manhwa && !manhua)
        {
            request = request with { Manga = true };
        }

        if (Take(CountRegex(), out var count))
        {
            var chapters = Chapters(count);
            request = Regex.IsMatch(count.Groups["how"].Value, "^(?:over|more|at least|above|min)", RegexOptions.IgnoreCase)
                ? request with { MinChapters = chapters }
                : request with { MaxChapters = chapters };
        }
        else if (Take(PlusCountRegex(), out var plus))
        {
            request = request with { MinChapters = Chapters(plus) };
        }
        else if (Take(OneVolumeRegex(), out _))
        {
            request = request with { MaxChapters = 12 };
        }
        else if (Take(ShortRegex(), out _))
        {
            request = request with { MaxChapters = ShortChapters, Length = LengthWish.Shorter };
        }
        else if (Take(LongRegex(), out _))
        {
            request = request with { MinChapters = LongChapters, Length = LengthWish.Longer };
        }

        if (Take(DecadeRegex(), out var decade))
        {
            var (from, to) = Decade(decade, currentYear);
            request = request with { YearMin = from, YearMax = to };
        }
        else if (Take(YearRegex(), out var stated))
        {
            var year = int.Parse(stated.Groups["year"].Value, CultureInfo.InvariantCulture);
            var how = stated.Groups["how"].Value.ToLowerInvariant();
            request = how is "after" or "post" or "since" || how.StartsWith("newer", StringComparison.Ordinal) || how.StartsWith("later", StringComparison.Ordinal) || stated.Groups["onward"].Success
                ? request with { YearMin = year }
                : how is "before" or "pre" || how.StartsWith("prior", StringComparison.Ordinal) || how.StartsWith("older", StringComparison.Ordinal)
                    ? request with { YearMax = year - 1 }
                    : request with { YearMin = year, YearMax = year };
        }
        else if (Take(NewRegex(), out _))
        {
            request = request with { YearMin = currentYear - NewYears, Age = AgeWish.Newer };
        }
        else if (Take(OldRegex(), out _))
        {
            request = request with { YearMax = currentYear - OldYears, Age = AgeWish.Older };
        }

        while (Take(BestRegex(), out _))
        {
            request = request with { Best = true };
        }

        return request with { Text = SpacesRegex().Replace(left, " ").Trim(' ', ',', ';', '.', '?', '!') };
    }

    /// <summary>A volume holds about nine chapters.</summary>
    private static int Chapters(Match match)
    {
        var n = int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
        return match.Groups["unit"].Value.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? n * 9 : n;
    }

    private static (int From, int To) Decade(Match match, int currentYear)
    {
        var digit = int.Parse(match.Groups["decade"].Value, CultureInfo.InvariantCulture) * 10;
        var start = match.Groups["century"].Success
            ? (int.Parse(match.Groups["century"].Value, CultureInfo.InvariantCulture) * 100) + digit
            : 2000 + digit <= currentYear ? 2000 + digit : 1900 + digit;
        return match.Groups["part"].Value.ToLowerInvariant() switch
        {
            "early" => (start, start + 4),
            "mid" => (start + 3, start + 7),
            "late" => (start + 5, start + 9),
            _ => (start, start + 9),
        };
    }

    /// <summary>The stated facts on top of the reader's own filters, whose limits always win.</summary>
    public RecommendationFilters Narrow(RecommendationFilters? filters)
    {
        filters ??= RecommendationFilters.None;
        return filters with
        {
            Types = filters.Types is { Count: > 0 } ? filters.Types : Types,
            Statuses = filters.Statuses is { Count: > 0 } ? filters.Statuses : Statuses,
            YearMin = filters.YearMin ?? YearMin,
            YearMax = filters.YearMax ?? YearMax,
            MinChapters = filters.MinChapters ?? MinChapters,
            MaxChapters = filters.MaxChapters ?? MaxChapters,
        };
    }
}

internal enum LengthWish
{
    None,
    Shorter,
    Longer,
}

internal enum AgeWish
{
    None,
    Newer,
    Older,
}

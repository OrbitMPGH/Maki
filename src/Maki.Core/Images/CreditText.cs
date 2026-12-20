namespace Maki.Core.Images;

public static partial class CreditText {
    public const int Version = 3;
    static readonly string[] StrongPhrases =
    [
        "discord", "patreon", "ko-fi", "kofi", "paypal", "recruit", "scanlat", "mangadex", "bato.to", "repost", "reupload",
        "re-upload", "uploadover", "joinus", "joinour", "supportus", "donat", "buyusa", "fantranslat", "lookingfor",
        "earlyaccess", "fasterrelease", "fasterupdate", "fastestrelease", "fastrelease", "officialrelease", "officialsite",
        "officialplatform", "officialvolume", "officialtranslation", "offical", "supporttheauthor", "supporttheartist",
        "supporttheofficial", "readat", "readfirst", "readonlyat", "readonlyon"];
    static readonly Regex[] StrongWords = [Words(@"scans\b"), Words(@"\bmtl\b")];
    static readonly string[] WeakPhrases =
        ["proofreader", "cleaner", "qualitycheck", "typeset", "redraw", "oursite", "ourwebsite", "twitter", "translator:", "translator;"];
    static readonly Regex[] WeakWords =
    [
        Words(@"\btl\s*[:;/]"), Words(@"\bpr\s*[:;]"), Words(@"\bts\s*[:;]"), Words(@"\bqc\s*[:;]"), Words(@"\brd\s*[:;]"),
        Words(@"\braws?\b"), Words(@"\bscan\b")];
    static readonly string[] OfficialPhrases =
    [
        "allrightsreserved", "publishedby", "firstpublished", "printedin", "vizmedia", "kodansha", "sevenseas", "squareenix", "yenpress", "copyright", "©",
        "translationrights", "localizationproduced", "authorizedforpublishing", "originalnovelby", "libraryofcongress", "readingdirections", "digitaledition", "ghostship",
    ];
    static readonly Regex[] OfficialWords = [Words(@"\bisbn\b")];

    public static bool IsScanlator(string text, bool colour) {
        var spaced = text.ToLowerInvariant();
        var squashed = Squash().Replace(spaced, "");

        var official = Count(OfficialPhrases, OfficialWords, spaced, squashed) + (StaffBlock().IsMatch(spaced) ? 2 : 0);
        if (official <= 1 && Count(StrongPhrases, StrongWords, spaced, squashed) > 0) return true;
        return official == 0 && (Count(WeakPhrases, WeakWords, spaced, squashed) > 0 || (colour && Domain().IsMatch(spaced)));
    }

    static int Count(string[] phrases, Regex[] words, string spaced, string squashed) =>
        phrases.Count(p => squashed.Contains(p, Ordinal)) + words.Count(w => w.IsMatch(spaced));
    static Regex Words(string pattern) => new(pattern, CultureInvariant);
    [GeneratedRegex(@"[\s|]+")]
    private static partial Regex Squash();

    [GeneratedRegex(@"(?:^|\|)\s*staff\s*\|.*\b(?:origin[a-z]{0,3}|ad[ao]pt[a-z]{2,6})\s*[:.;]", CultureInvariant)]
    private static partial Regex StaffBlock();
    [GeneratedRegex(@"\.(com|net|org|gg|xyz|to|co|io|me|moe)\b", CultureInvariant)]
    private static partial Regex Domain();
}

namespace Maki.Core.Images;

public sealed record CreditGroupGuess(string? Name, string? Invite) {
    public static readonly CreditGroupGuess None = new(null, null);
}

public sealed record CreditNameWeight(string Name, bool Anchor, int Chapters, int Notices);

public sealed record CreditNameCluster(string Name, IReadOnlyList<string> Variants, IReadOnlyList<string> Keys) {
    public string Key => CreditGroupName.Key(Name);
}

public static class CreditGroupName {
    public const int Version = 2;

    const string Kind = @"(scanlations?|scans?|translations?|tls?|comics|toons?|subs)";
    const string Tld = @"(?:com|net|org|gg|xyz|to|co|io|me|moe|pm|site|online|fun|club|app|cc|us|info|blog)";
    const RegexOptions Options = IgnoreCase | CultureInvariant;
    static readonly TimeSpan Timeout = Ms(250);
    static readonly Regex Phrase = new(@"([A-Za-z0-9'’\-\. ]{2,40}?)[ \-]*" + Kind + @"\b", Options, Timeout);
    static readonly Regex KindOnly = new(@"^(scanlations?|scans?|translations?)$", Options, Timeout);
    static readonly Regex AboveLine = new(@"^[A-Za-z0-9'’\-\. ]{2,20}$", CultureInvariant, Timeout);
    static readonly Regex Fused = new(@"\b([A-Za-z][A-Za-z0-9'\-]{2,24}?)[\-]?(scans|scanlations|translations|toon|comics)\b", Options, Timeout);
    static readonly Regex By = new(@"(?:translated|scanned|scanlated|typeset|brought to you|presented|uploaded|fan-scanlated)\s*by[:\s|]*([A-Za-z0-9'’\-\. ]{3,40})", Options, Timeout);
    static readonly Regex TheOur = new(@"^(the|our)\b", Options, Timeout);
    static readonly Regex Domain = new(@"([a-z0-9][a-z0-9\-]{2,40})\s*[\.:]\s*" + Tld + @"\b(?:\s*/\s*([A-Za-z0-9_\-]{3,30}))?", Options, Timeout);
    static readonly Regex Blogspot = new(@"([a-z0-9\-]{3,30})\.blogspot", Options, Timeout);
    static readonly Regex InviteCode = new(@"discord\s*\.\s*gg\s*/\s*\|?\s*([A-Za-z0-9]{6,12})", Options, Timeout);
    static readonly Regex Edges = new(@"^[^A-Za-z0-9]+|[^A-Za-z0-9!]+$", CultureInvariant, Timeout);
    static readonly Regex Www = new(@"^www[\.\s]+", Options, Timeout);
    static readonly Regex KindWord = new("^" + Kind + "$", Options, Timeout);
    static readonly Regex Spaces = new(@"\s+", CultureInvariant, Timeout);
    static readonly HashSet<string> Generic = new(Ord) {
        "discord", "patreon", "kofi", "paypal", "amazon", "bookwalker", "twitter", "x", "instagram", "facebook", "mangadex",
        "bato", "batoto", "reddit", "youtube", "tumblr", "pixiv", "t", "bit", "booth", "cdjapan", "ebookjapan", "renta", "kobo",
        "gmail", "google", "dsc", "linktr", "buymeacoffee", "tapas", "webtoon", "webtoons", "naver", "kakao", "comico",
        "mangaplus", "viz", "shueisha", "kodansha", "pocket", "comicwalker", "www", "https", "http", "co", "amzn", "gumroad",
        "blogspot", "wordpress", "saweria", "trakteer", "ridibooks", "ridi", "lezhin", "tappytoon", "toomics", "kakaopage",
        "piccoma", "bilibili", "kuaikan", "fanbox", "comikey", "manta", "inkr", "kindle", "linewebtoon", "pocketcomics", "rights"};
    static readonly HashSet<string> GenericRead = Generic.Select(Ocr).ToHashSet(Ord);
    static readonly string[] NoNameKeys = ["discord", "patreon", "kofi", "paypal", "gmail"];
    static readonly HashSet<string> NotATlGroup = new(Ord) {
        "japanese", "korean", "chinese", "english", "spanish", "french", "german", "thai", "vietnamese", "indonesian",
        "portuguese", "russian", "italian", "arabic", "turkish", "jp", "jpn", "kr", "kor", "cn", "chn", "eng", "raw",
        "translator", "cleaner", "redrawer", "typesetter", "proofreader", "editor", "qc", "pr", "ts", "rd", "cl", "clrd", "tl",
        "ill", "will", "can", "need", "needs", "needed", "want", "wanted", "urgent", "urgently", "seeking", "looking", "hiring",
        "recruiting", "require", "required"};
    static readonly HashSet<string> Stop = new(Ord) {
        "the", "our", "by", "of", "for", "at", "and", "on", "this", "us", "from", "more", "other", "fan", "official", "manga",
        "english", "is", "are", "join", "read", "support", "credits", "with", "in", "to", "a", "no", "your", "my", "new", "all",
        "these", "their", "quality", "free", "raw", "raws", "we", "you", "presented", "present", "original", "website", "every",
        "web"};
    public static CreditGroupGuess Suggest(IEnumerable<string?> texts, IEnumerable<string>? known = null) =>
        Safely(() => SuggestCore(texts, known), CreditGroupGuess.None);
    static CreditGroupGuess SuggestCore(IEnumerable<string?> texts, IEnumerable<string>? known) {
        var votes = new Dictionary<string, int>(Ord);
        List<string> order = [];
        var spellings = new Dictionary<string, List<(string Name, int Count)>>(Ord);
        var codes = new List<(string Code, int Count)>();
        foreach (var text in texts.Where(t => !Blank(t)).Distinct(Ord)) {
            foreach (var (score, name) in Names(text!)) {
                var key = Key(name);
                if (!votes.ContainsKey(key)) { votes[key] = 0; order.Add(key); spellings[key] = []; }
                votes[key] += score;
                Bump(spellings[key], name);
            }
            if (Invite(text!) is { } code) Bump(codes, code);
        }
        var invite = Most(codes);
        if (order.Count == 0) return new CreditGroupGuess(null, invite);
        var settled = (known ?? []).Where(n => !Blank(n)).Select(n => (Key: Key(n), Name: n.Trim()))
            .Where(n => n.Key.Length >= 4)
            .DistinctBy(n => n.Key)
            .ToList();
        var canon = new Dictionary<string, string>(Ord);
        var named = new Dictionary<string, string>(Ord);
        foreach (var key in order.OrderByDescending(k => votes[k])) {
            if (settled.FirstOrDefault(s => s.Key == key || Close(key, s.Key)) is { Key: not null } match) {
                canon[key] = match.Key;
                named[match.Key] = match.Name;
                continue;
            }
            canon[key] = canon.Values.FirstOrDefault(c => !named.ContainsKey(c) && Close(key, c)) ?? key;
        }
        var merged = new List<(string Key, int Count)>();
        foreach (var key in order) {
            var target = canon[key];
            var at = merged.FindIndex(m => m.Key == target);
            if (at < 0) merged.Add((target, votes[key]));
            else merged[at] = (target, merged[at].Count + votes[key]);
        }
        var best = Most(merged)!;
        var display = named.TryGetValue(best, out var settledName) ? settledName : Most(spellings[best]);
        return new CreditGroupGuess(Fit(display), invite);
    }

    public static IReadOnlyList<(int Score, string Name)> Names(string text) => Safely(() => NamesCore(text), []);
    static IReadOnlyList<(int Score, string Name)> NamesCore(string text) {
        var lines = text.Split(" | ");
        var best = new List<(int Score, string Name)>();
        var at = new Dictionary<string, int>(Ord);
        foreach (var (score, name) in Phrases(lines).Concat(ByLines(lines)).Concat(Domains(text))) {
            var key = Key(name);
            if (key.Length < 4 || !CanName(name, key)) continue;
            if (!at.TryGetValue(key, out var index)) { at[key] = best.Count; best.Add((score, name)); } else if (score > best[index].Score) best[index] = (score, name);
        }
        return best.OrderByDescending(b => b.Score).ToList();
    }

    static bool CanName(string name, string key) {
        if (NoNameKeys.Any(key.Contains) || IsGeneric(key)) return false;
        var words = Spaces.Split(name.Trim()).Where(w => w.Length > 0).ToList();
        var head = words.Count > 1 && KindWord.IsMatch(words[^1]) ? words[..^1] : words;
        return head.Count > 0 && !IsGeneric(Key(string.Join(' ', head))) && !head.All(w => Stop.Contains(Key(w)));
    }

    internal static bool IsGeneric(string key) {
        key = Ocr(key);
        if (key.Length == 0 || GenericRead.Contains(key)) return true;
        foreach (var generic in GenericRead) {
            if (generic.Length < 4) continue;
            if ((key.Length - generic.Length is > 0 and <= 2 && (key.EndsWith(generic, Ordinal) || key.StartsWith(generic, Ordinal))) ||
                (key.Length >= 5 && generic.Length > key.Length && generic.EndsWith(key, Ordinal)) ||
                (generic.Length >= 5 && Abs(key.Length - generic.Length) <= 1 && Distance(key, generic) <= 1))
                return true;
        }
        return false;
    }

    static string Ocr(string key) => string.Create(key.Length, key, (span, k) => {
        for (var i = 0; i < k.Length; i++)
            span[i] = k[i] switch { '0' => 'o', '1' or 'l' => 'i', '5' => 's', '6' => 'g', _ => k[i] };
    });
    public static IReadOnlyList<CreditNameCluster> Cluster(IEnumerable<CreditNameWeight> names) {
        var buckets = names.Select(n => (Key: Key(n.Name), Weight: n)).Where(n => n.Key.Length > 0).GroupBy(n => n.Key)
            .Select(g => {
                var head = g.GroupBy(n => n.Weight.Name, Ord)
                    .Select(s => (Name: s.Key, Anchor: s.Any(n => n.Weight.Anchor), Chapters: s.Sum(n => n.Weight.Chapters), Notices: s.Sum(n => n.Weight.Notices)))
                    .OrderByDescending(s => s.Anchor).ThenByDescending(s => s.Chapters).ThenByDescending(s => s.Notices)
                    .ThenBy(s => s.Name, Ord).First();
                return (Key: g.Key, Name: head.Name, Anchor: g.Any(n => n.Weight.Anchor),
                    Chapters: g.Sum(n => n.Weight.Chapters), Notices: g.Sum(n => n.Weight.Notices));
            })
            .OrderByDescending(b => b.Anchor).ThenByDescending(b => b.Chapters).ThenByDescending(b => b.Notices)
            .ThenBy(b => b.Key, Ord)
            .ToList();
        var clusters = new List<(string Key, string Name, List<string> Variants, List<string> Keys)>();
        foreach (var bucket in buckets) {
            var into = bucket.Anchor ? -1 : clusters.FindIndex(c => Close(bucket.Key, c.Key));
            if (into < 0) clusters.Add((bucket.Key, bucket.Name, [], [bucket.Key]));
            else { clusters[into].Variants.Add(bucket.Name); clusters[into].Keys.Add(bucket.Key); }
        }
        return clusters.Select(c => new CreditNameCluster(c.Name, c.Variants, c.Keys)).ToList();
    }

    public static string? Invite(string text) => Safely(() => {
        var match = InviteCode.Match(text);
        return match.Success ? match.Groups[1].Value : null;
    }, null);
    internal static T Safely<T>(Func<T> work, T fallback) {
        try { return work(); } catch (RegexMatchTimeoutException) { return fallback; }
    }

    public static string Key(string name) =>
        new(name.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').ToArray());
    static IEnumerable<(int, string)> Phrases(string[] lines) {
        for (var i = 0; i < lines.Length; i++) {
            var line = lines[i].Trim();
            var added = false;
            var match = Phrase.Match(line);
            if (match.Success) {
                var words = Spaces.Split(match.Groups[1].Value.Trim()).Select(w => w.TrimEnd('.', '-')).Where(w => w.Length > 0).ToList();
                List<string> keep = [];
                for (var w = words.Count - 1; w >= 0; w--) {
                    if (Stop.Contains(words[w].ToLowerInvariant()) || keep.Count >= 4) break;
                    keep.Add(words[w]);
                }
                if (keep.Count > 0 && !(match.Groups[2].Value.StartsWith("tl", OrdinalIgnoreCase) && NotTl(keep[0]))) {
                    keep.Reverse();
                    added = true;
                    yield return (3, Clean(string.Join(' ', keep) + " " + match.Groups[2].Value));
                }
            }

            if (!added && i > 0 && KindOnly.IsMatch(line)) {
                var above = lines[Max(0, i - 2)..i].Select(l => l.Trim())
                    .Where(l => AboveLine.IsMatch(l) && l.Any(char.IsLetter) && !l.Contains('.') &&
                        !Spaces.Split(l).Any(w => Stop.Contains(w.ToLowerInvariant())))
                    .ToList();
                if (above.Count > 0) yield return (2, Clean(string.Join(' ', above) + " " + line));
            }
            foreach (Match fused in Fused.Matches(line))
                if (!Stop.Contains(fused.Groups[1].Value.ToLowerInvariant()))
                    yield return (2, Clean(fused.Groups[1].Value + " " + fused.Groups[2].Value));
        }
    }

    static bool NotTl(string word) {
        var key = Key(word);
        return NotATlGroup.Contains(key) || key.Contains("urgen", Ordinal);
    }

    static IEnumerable<(int, string)> ByLines(string[] lines) {
        foreach (Match match in By.Matches(string.Join(" | ", lines))) {
            var name = Clean(match.Groups[1].Value);
            if (name.Length > 0 && !Stop.Contains(name.ToLowerInvariant()) && !TheOur.IsMatch(name)) yield return (2, name);
        }
    }

    static IEnumerable<(int, string)> Domains(string text) {
        foreach (Match match in Domain.Matches(text)) {
            var host = match.Groups[1].Value.ToLowerInvariant();
            var key = Key(host);
            if (IsGeneric(key)) {
                if (match.Groups[2].Success && (key.Contains("treon", Ordinal) || Distance(key, "kofi") <= 1))
                    yield return (1, match.Groups[2].Value);
                continue;
            }
            yield return (2, host);
        }
        foreach (Match match in Blogspot.Matches(text)) yield return (2, match.Groups[1].Value.ToLowerInvariant());
    }

    static string Clean(string name) => Spaces.Replace(Edges.Replace(Www.Replace(name.Trim(), ""), ""), " ");
    internal static bool Close(string a, string b) =>
        Abs(a.Length - b.Length) <= 2 && Min(a.Length, b.Length) >= 6 && Distance(a, b) <= (a.Length < 9 ? 1 : 2);
    static int Distance(string a, string b) {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++) {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Min(Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[^1];
    }

    static void Bump<T>(List<(T Value, int Count)> counts, T value) where T : notnull {
        var at = counts.FindIndex(c => EqualityComparer<T>.Default.Equals(c.Value, value));
        if (at < 0) counts.Add((value, 1));
        else counts[at] = (value, counts[at].Count + 1);
    }

    static T? Most<T>(List<(T Value, int Count)> counts) where T : class {
        T? best = null;
        var most = 0;
        foreach (var (value, count) in counts)
            if (count > most) (best, most) = (value, count);
        return best;
    }

    static string? Fit(string? name) =>
        Blank(name) ? null : name.Length <= CreditNotice.MaxNameLength ? name : name[..CreditNotice.MaxNameLength].Trim();
}

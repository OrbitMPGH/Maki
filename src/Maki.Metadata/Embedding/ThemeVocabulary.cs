using Maki.Core.Recommendations;
using Maki.Metadata.Catalogue;

namespace Maki.Metadata.Embedding;

/// <summary>
/// The catalogue's genre and tag names, plus the words readers use for them, so a request made only of
/// themes ("finished murim manhwa with an op mc") can be answered from the tags themselves.
/// </summary>
internal sealed class ThemeVocabulary
{
    private const int MaxPhraseWords = 6;

    /// <summary>Readers' words on the left, any of the catalogue's on the right. Names the catalogue lacks are ignored.</summary>
    private static readonly (string Words, string Names)[] Aliases =
    [
        ("cgdct", "Cute Girls Doing Cute Things"),
        ("op mc|op protagonist|op main character|op lead|overpowered mc|overpowered main character|overpowered|power fantasy|strong mc", "Overpowered Protagonist|Overpowered Male Lead|Overpowered Female Lead|Overpowered"),
        ("regressor|regression|regressed", "Regressor Protagonist|Regressed Male Lead|Regressed Female Lead|Mental Regression|Age Regression|Time Travel"),
        ("murim|wulin", "Murim"),
        ("cultivator|cultivation", "Cultivation"),
        ("villainess", "Villainess|Reincarnated as the Villainess|Transmigrated as the Villainess"),
        ("enemies to lovers|enemy to lovers", "Enemies Become Lovers"),
        ("friends to lovers|childhood friends to lovers", "Childhood Friends to Lovers|Childhood Friends"),
        ("gl|girls love|wlw|lesbian|sapphic", "Yuri|Shoujo Ai|Girls' Love"),
        ("bl|boys love|mlm|gay", "Shounen Ai|Yaoi|Boys' Love"),
        ("fake dating|fake couple|fake relationship|fake girlfriend|fake boyfriend|pretend couple", "Fake Relationship|Fake Couple Becomes Genuine|Pretend Lovers|Fake Romance"),
        ("contract marriage|marriage contract", "Contract Marriage|Marriage of Convenience"),
        ("slow burn|slowburn|slow burn romance", "Slow Romance"),
        ("yandere|yandere gf|yandere girlfriend", "Yandere|Yandere Female Lead|Yandere Male Lead"),
        ("zero to hero|weak to strong|gets stronger|gets strong|starts weak|mc starts weak and gets strong|weak mc|underdog", "Weak to Strong"),
        ("sad|sadder|depressing|tragic|tearjerker|make me cry|will make me cry|heartbreaking|emotional", "Tragedy|Drama|Depression"),
        ("wholesome|fluffy|heartwarming|feel good|cozy|cosy|relaxing|chill|calm|healing", "Iyashikei|Heartwarming|Healthy Relationship"),
        ("gate|gates|hunters|awakened|awakeners", "Hunter|Dungeon|Monster Hunter"),
        ("tower|tower climbing", "Tower Climbing|Tower"),
        ("leveling|levelling|leveling system|level up|system|litrpg|game system", "Level System|System|Game Elements"),
        ("death game|death games|killing game", "Death Game|Survival Game|Battle Royale"),
        ("zombie|zombies|zombie apocalypse", "Zombies"),
        ("post apocalypse|post apocalyptic|postapocalyptic|apocalypse|apocalyptic|end of the world", "Post-Apocalyptic|Apocalypse"),
        ("gyaru|gal", "Gyaru|Kuro Gyaru|Shiro Gyaru"),
        ("office romance|workplace romance|office|workplace", "Office Romance|Workplace Romance|Office Worker|Office Lady"),
        ("adults|adult romance|adult characters|working adults|older characters|adult leads|adult cast|not high school|not in high school|grown ups", "Primarily Adult Cast|Adult Cast|Adult Couple|Adult Protagonist"),
        ("college|university", "College"),
        ("time loop|time loops", "Time Loop"),
        ("smart mc|smart main character|smart protagonist|genius mc|genius|intelligent mc|clever mc", "Smart Male Lead|Smart Protagonist|Smart Female Lead|Genius Protagonist|Genius"),
        ("anti hero|antihero|anti hero mc|evil mc|villain mc|evil protagonist|villain protagonist", "Anti-hero|Villain Protagonist"),
        ("female lead|female protagonist|female mc|fl|girl protagonist|female main character", "Female Lead|Female Protagonist|Strong Female Lead"),
        ("strong female lead|strong fl|badass female lead|badass heroine|strong heroine|strong female protagonist", "Strong Female Lead"),
        ("male lead|male protagonist|male mc|ml", "Male Lead|Male Protagonist"),
        ("yakuza|mafia|gangster|gangsters|gang|gangs", "Yakuza|Mafia|Organized Crime|Gangs"),
        ("delinquent|delinquents", "Delinquents"),
        ("cooking|food|chef|gourmet", "Cooking|Food and Beverage"),
        ("music|band|bands|musician|instrument|instruments", "Music|Band"),
        ("vampire|vampires", "Vampires"),
        ("mecha|mechs|giant robots|robots", "Mecha|Piloted Robots|Super Robot|Real Robot|Robots"),
        ("scary|scarier|creepy|terrifying|spooky", "Horror"),
        ("funny|funnier|hilarious|humor|humour|comedic|gag", "Comedy"),
        ("romcom|rom com|romantic comedy", "Romance+Comedy"),
        ("romantic|love story|love stories", "Romance"),
        ("dark|darker|gritty|mature|more mature|brutal", "Psychological|Tragedy|Gore|Dark Fantasy|Dark Ambience|Horror"),
        ("gory|bloody|violent", "Gore"),
        ("mind games|battle of wits|mindgames", "Mind Games|Strategic Minds|Psychological Warfare"),
        ("detective|detectives", "Detectives|Detective|Mystery"),
        ("crime", "Crimes|Organized Crime|Crime"),
        ("sci fi|scifi|science fiction", "Sci-Fi"),
        ("space|outer space|space opera", "Outer Space|Space|Space Opera"),
        ("single dad|single father|single mom|single mother|single parent|raising a kid|raising a child", "Single Parent|Childcare|Parenthood|Father and Daughter"),
        ("slow life|farming|farm", "Slow Life|Farming|Farmer"),
        ("kingdom building|nation building|territory building|base building", "Kingdom Building|Kingdom Management"),
        ("monster girl|monster girls", "Monster Girls"),
        ("reverse harem", "Reverse Harem|Male Harem"),
        ("martial arts|fighting", "Martial Arts"),
        ("historic|history|historical|period", "Historical"),
        ("high school|school|school life", "School Life|School|High School"),
        ("sport|sports", "Sports|Team Sports"),
        ("magic|mage|mages|wizard|wizards", "Magic|Mages"),
        ("supernatural|paranormal", "Supernatural"),
        ("ghost|ghosts|spirits", "Ghosts|Spirits"),
        ("exorcist|exorcists|exorcism", "Exorcists|Exorcism"),
        ("4koma|four panel|yonkoma", "4-Koma"),
        ("reincarnation|reincarnated|rebirth|reborn", "Reincarnation|Reincarnated in Another World"),
        ("isekai|another world|other world", "Isekai"),
        ("grief|loss|mourning", "Death of a Loved One|Grief|Tragedy"),
        ("survival", "Survival|Survival Game"),
        ("ecchi|lewd|fanservice|fan service", "Ecchi"),
        ("shounen|shonen", "Shounen"),
        ("shoujo|shojo", "Shoujo"),
        ("philosophical|thought provoking|makes you think", "Philosophy|Philosophical|Psychological"),
    ];

    /// <summary>Words of a request that say nothing about the story.</summary>
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "some", "any", "i", "im", "m", "s", "me", "my", "you", "we", "am", "is", "are", "be", "it", "its", "that", "this", "which", "where", "who",
        "there", "with", "about", "and", "or", "of", "for", "in", "on", "to", "set", "have", "has", "having", "featuring", "involving", "include", "includes", "but", "also",
        "want", "wanted", "need", "looking", "look", "find", "finding", "give", "show", "recommend", "recommendation", "recommendations", "recs", "rec", "suggest",
        "suggestion", "suggestions", "suggested", "please", "pls", "plz", "thanks", "like", "read", "reading", "something", "anything", "someone", "stuff", "thing", "things",
        "story", "stories", "series", "title", "titles", "comic", "comics", "book", "books", "one", "ones", "mc", "main", "character", "characters", "protagonist", "protagonists", "lead", "leads",
        "genre", "theme", "themes", "themed", "type", "kind", "online", "really", "very", "more", "lots", "lot", "much", "maybe", "preferably", "ideally", "nice", "art", "well", "written",
        "so", "at", "from", "by", "would", "love", "loved", "can", "could", "should", "do", "does", "what", "whats", "elements", "element", "plot", "based", "focused", "heavy", "full", "world", "setting", "anyone", "know", "got", "too", "bit", "little", "quite", "kinda", "ok", "okay", "fine", "actually", "just", "only", "all", "every", "most", "if", "possible", "possibly", "either", "similar",
    };

    private readonly Dictionary<string, CatalogueTerm[][]> _terms;

    private readonly Dictionary<string, CatalogueTerm[]> _named;

    public ThemeVocabulary(IEnumerable<TagInfo> tags, IEnumerable<string> genres)
    {
        var named = new Dictionary<string, List<CatalogueTerm>>(StringComparer.Ordinal);
        void Name(string name, string kind)
        {
            var key = Key(CatalogueText.Tokenize(name));
            if (key.Length == 0)
            {
                return;
            }

            if (!named.TryGetValue(key, out var terms))
            {
                named[key] = terms = [];
            }

            var term = new CatalogueTerm(kind, name);
            if (!terms.Contains(term))
            {
                terms.Add(term);
            }
        }

        foreach (var genre in genres)
        {
            Name(genre, CatalogueRules.Genre);
        }

        foreach (var tag in tags.Where(t => t.SeriesCount > 0))
        {
            Name(tag.Name, CatalogueRules.Tag);
        }

        _terms = named.ToDictionary(kv => kv.Key, kv => new[] { kv.Value.ToArray() }, StringComparer.Ordinal);
        foreach (var (words, names) in Aliases)
        {
            // '+' asks for every group, '|' for any name in it.
            var groups = names.Split('+')
                .Select(group => group.Split('|')
                    .SelectMany(name => named.GetValueOrDefault(Key(CatalogueText.Tokenize(name))) ?? [])
                    .Distinct().ToArray())
                .ToArray();
            if (groups.Any(g => g.Length == 0))
            {
                continue;
            }

            foreach (var word in words.Split('|'))
            {
                var key = Key(CatalogueText.Tokenize(word));
                _terms[key] = groups.Length == 1 && named.TryGetValue(key, out var own) ? [[.. own.Concat(groups[0]).Distinct()]] : groups;
            }
        }

        _named = named.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>What a text asks for in themes, and the words no theme or request wording accounts for.</summary>
    public sealed record Reading(IReadOnlyList<CatalogueRule> Rules, IReadOnlyList<string> Unread)
    {
        /// <summary>The names the reader wrote themselves, which count for more than the ones their words stand for.</summary>
        public IReadOnlySet<string> Written { get; init; } = new HashSet<string>();
    }

    /// <summary>Longest names first, left to right. Each theme becomes a rule any of its names can satisfy.</summary>
    public Reading Read(string text)
    {
        var tokens = CatalogueText.Tokenize(text);
        var rules = new List<CatalogueRule>();
        var unread = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        var either = false;
        for (var i = 0; i < tokens.Length;)
        {
            var taken = 0;
            for (var length = Math.Min(MaxPhraseWords, tokens.Length - i); length > 0; length--)
            {
                var key = Key(tokens.AsSpan(i, length));
                if (length == 1 && Filler.Contains(tokens[i]))
                {
                    break;
                }

                if (!_terms.TryGetValue(key, out var groups))
                {
                    continue;
                }

                if (seen.Add(key))
                {
                    written.UnionWith((_named.GetValueOrDefault(key) ?? []).Select(t => t.Name));
                    if (either && rules.Count > 0 && groups.Length == 1)
                    {
                        // "shoujo or josei": either will do.
                        rules[^1] = new CatalogueRule(CatalogueRules.Any, [.. rules[^1].Terms, .. groups[0]]);
                    }
                    else
                    {
                        rules.AddRange(groups.Select(g => new CatalogueRule(CatalogueRules.Any, g)));
                    }
                }

                taken = length;
                break;
            }

            either = taken == 0 && (tokens[i] == "or" || (either && Filler.Contains(tokens[i])));
            if (taken == 0)
            {
                if (!Filler.Contains(tokens[i]))
                {
                    unread.Add(tokens[i]);
                }

                taken = 1;
            }

            i += taken;
        }

        return new Reading(rules, unread) { Written = written };
    }

    /// <summary>Words joined with their plurals folded, so "samurais" and "Slow Life" match however they are written.</summary>
    private static string Key(ReadOnlySpan<string> tokens)
    {
        var words = new string[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            var word = tokens[i];
            words[i] = word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) ? word[..^1] : word;
        }

        return string.Join(' ', words);
    }
}

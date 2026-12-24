#:project ../src/Maki.Metadata/Maki.Metadata.csproj

// Measures whether recommendations are RIGHT, against held-out human labels — the claim
// `eval-reco.cs` cannot make and says so in its own header.
//
// Run:
//   dotnet run distribution/eval-reco-labels.cs -- single
//   dotnet run distribution/eval-reco-labels.cs -- small --per-request 3 nocrowd default rail
//   dotnet run distribution/eval-reco-labels.cs -- library --holdout 0.2 default "scored:seedweights=score"
//   dotnet run distribution/eval-reco-labels.cs -- single --labels coread --strata
//   dotnet run distribution/eval-reco-labels.cs -- single "cw0.5:coreadweight=0.5" --strata
//   dotnet run distribution/eval-reco-labels.cs -- library "old:genrerawsum=true" default
//   dotnet run distribution/eval-reco-labels.cs -- single --labels mu-human --split confirm default rail
//   dotnet run distribution/eval-reco-labels.cs -- single --panel distribution/eval-panel.tsv default rail
//   dotnet run distribution/eval-reco-labels.cs -- library --fold-users 0/4 --next --strata default noease popular
//
// SPLITS
// Requests come from the `dev` split unless told otherwise: four buckets of five, by a stable hash
// of the seed (pair modes) or the reader (library). Sweep and fit there. `--split confirm` is the
// fifth bucket and is for one look per decision. `--split all` is the request set every number
// recorded before v7 was scored on.
//
// THE JUDGED PANEL
// `--panel` swaps the label graph for a fixed list of seeds and grades each variant's top --depth
// picks against judgements stored in <artifacts>/judgements.db by distribution/judge-pairs.py.
// A pick with no judgement is reported as unjudged and queued, never counted as wrong, and the
// table carries two scales the label graphs cannot: `enjoy` and `feel`.
//
// THE NEXT-READ GRADER
// `library --next` asks what the other columns cannot: would this reader want the pick next, and
// have they probably not met it already. Held-out finished titles are mostly famous, so plain nDCG
// pays a variant for returning hits. --next reads the rest of each graded reader's list (planning,
// reading, paused, dropped) and how many other readers list each title, then reports label columns
// whose gain falls with how widely a title is listed (wantN, wantT, tnDCG, nicheR) and page columns
// for the top --page picks (passed: household titles the reader never listed; overlap: how much of
// the page other readers get too). `popular`, `random` and `textonly` are controls to read it
// against. With --shelf-judged it adds want@depth, which lets the reader's own list decide a pick
// where it can and the judge decide the rest.
//
// MAKI_ARTIFACTS_DIR names the folder the label artifacts, the judgement store and the per-request
// CSVs live in (default .artifacts), so the tool can run from a worktree.
//
// Then, for an interval rather than a difference:
//   python distribution/eval-compare.py default old reco
//
// WHY THIS EXISTS, NEXT TO eval-reco.cs
// That tool has two modes and neither one can say "better". `spread` reports how CONCENTRATED a pool
// is (distinct genres/authors/tags, cohesion, median popularity) against synthetic profiles — an
// over-fit tripwire, no labels, no notion of a right answer. `loo` asks the right question against
// one real library and prints NOT A RESULT at the default limit, because n=1 and holding one series
// out of ~126k is a needle in a haystack. Every knob in RecoGraphTuning, CoReadTuning and
// TasteTuning was therefore tuned against "did the pool stay spread out", never "did the picks get
// more right".
//
// WHERE THE LABELS COME FROM
// They are already on disk, and they were being spent as INPUT to the ranker instead of held out:
//
//   reco-edges.db     134,818 "if you liked X, try Y" pairs submitted by AniList and MAL readers.
//   coread-edges.db   1.58M behavioural pairs over 19,667 finished reading lists.
//   coread-graph.db   the co-read fetcher's working state, holding 19,935 REAL reading lists.
//                     `library` mode holds a slice of one out and asks for it back.
//   mu-edges.db       361,007 MangaUpdates pairs over 86,172 series, built by build-mu-graph.cs.
//
// Only 19.8% of vote-graph pairs also appear in the co-read graph, so grading against one with that
// channel switched off is a genuinely held-out test rather than a graph reading its own answers.
// This tool enforces that: the graded channel is forced off whatever a variant asks for.
//
// THE MANGAUPDATES LABELS ARE THE INDEPENDENT ONES, AND THEY ARE TWO SETS NOT ONE
// The other three all come from AniList or MAL, which means a channel derived from AniList
// behaviour is partly reading its own answers however carefully the graded channel is switched off.
// MangaUpdates is a different site and a different population: 96.5% of its pairs appear in
// NEITHER shipped artifact. Nothing in the app reads mu-edges.db, so nothing has to be forced off.
//
//   --labels mu         331,736 pairs / 85,910 series. MangaUpdates' OWN derivation from category
//                       (tag) votes, so it partly encodes tags. Broad coverage, and the wrong
//                       primary grader for a tag-channel change - it will agree with itself.
//   --labels mu-human    29,692 pairs /  7,036 series. Human-submitted, same unit as the vote
//                       graph, 75.7% of it novel. Clean but narrow; read the interval, not the
//                       difference, because n is small.
//
// WHAT THE NUMBERS DO NOT MEAN
//   * Absence of an edge is not evidence of irrelevance. These graphs are sparse and popularity
//     skewed, so recall here is a LOWER BOUND. Read differences between variants, never the
//     absolute value.
//   * Both label sets over-represent famous titles, so a variant that simply returns famous things
//     scores better. The `pop` column and `--strata` exist to make that visible; read them the same
//     way eval-reco.cs says to read its own `pop`.
//   * Never tune a channel against the graph that feeds it. `--labels reco` forces the vote channel
//     off, `--labels coread` forces the co-read channel off, and `library` mode forces co-read off
//     unconditionally because those lists ARE its training data.
//
// WHAT IT RUNS AGAINST
// The installed index, dump and graphs under MAKI_CONFIG_DIR (or %APPDATA%\Maki), same as
// eval-reco.cs and eval-search.cs. `library` mode additionally needs the co-read fetcher's working
// database, which lives in .artifacts/ and is NOT part of an install.
//
// GOTCHA
// A file-based app caches its build under %TEMP%\dotnet\runfile. Delete it when comparing an edited
// default against `default`, or you are scoring the previous build.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Maki.Core.Recommendations;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Feel;
using Maki.Metadata.Ranking;
using Maki.Metadata.RecoGraph;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

// VectorIndexCache reads the dump's genre and author JSON arrays reflectively; a file-based app
// otherwise builds with reflection-free System.Text.Json and the index build throws. Same reason
// eval-reco.cs sets this, and for the same reason it has to happen first.
AppContext.SetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", true);

// Every number here is compared against another run, possibly on another machine. Pin the culture
// so a decimal comma never makes two runs look different.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

var configDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Maki");

// Where the label artifacts, the judgement store and the per-request CSVs live. They are git-ignored
// and sit in the main checkout, so a run from a worktree has to be able to point at them.
var artifactsDir = Environment.GetEnvironmentVariable("MAKI_ARTIFACTS_DIR") ?? ".artifacts";

var mode = "single";
var labelKind = "reco";
var requestCount = 500;
var seedsPerRequest = 3;
var limit = 40;
var minLabels = 5;
var holdout = 0.2;
var minLibrary = 20;
var maxLibrary = 300;
var workPath = Path.Combine(artifactsDir, "coread-graph.db");
string? muPathOverride = null;
string? tastePathOverride = null;
string? coReadPathOverride = null;
string? easePathOverride = null;
string? feelPathOverride = null;
var rngSeed = 20260827;
var strata = false;
var negatives = false;
var feel = false;
var shelfJudged = false;
var nextRead = false;
var pageSize = 20;
var householdShare = 0.10;
string? dumpFeatures = null;
string? dumpPicks = null;
string? dumpCaptions = null;
var buildPages = false;
string? commonPathOverride = null;
var commonUnchecked = false;
var shelfStatus = "COMPLETED";
string? dumpPool = null;
var foldIndex = -1;
var foldCount = 0;
HashSet<int>? requiredExcludedFolds = null;
var requiredExcludedFoldsSpec = "";
var reserveSpec = "none";
(string Salt, int Bps)? reserveParsed = null;
var excludeReserveSpec = "none";
(string Salt, int Bps)? excludeReserveParsed = null;
var excludeReserveExplicit = false;
var allowLegacyUnreservedArtifacts = false;
var appParity = false;
var lossReport = false;
var normAuditEnabled = false;
string? normAuditOut = null;
List<string>? filterTypes = null;
var useNextCache = true;
var anchorMode = "consensus";
var csvMetric = "rr";
var facetPassage = false;
string? modelOverride = null;
var quantBits = 0;
var quantTaste = false;
var split = "dev";
var splitExplicit = false;
string? panelPath = null;
var panelSet = "dev";
string? syntheticPath = null;
string? exportIndexMetaPath = null;
string? requestsJsonlPath = null;
var depth = 10;
string? judge = null;
var rubric = "v1";
var variantArgs = new List<string>();

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "single" or "small" or "library":
            mode = args[i];
            break;
        case "--labels":
            labelKind = args[++i].ToLowerInvariant();
            break;
        case "--requests" or "--seeds":
            requestCount = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--per-request":
            seedsPerRequest = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--limit":
            limit = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--min-labels":
            minLabels = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--holdout":
            holdout = double.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--min-library":
            minLibrary = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--max-library":
            maxLibrary = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--work":
            workPath = args[++i];
            break;
        case "--mu":
            muPathOverride = args[++i];
            break;
        // A taste artifact other than the installed one, so `library --fold-users` can grade a
        // fold-limited build without copying it into the config dir.
        case "--taste":
            tastePathOverride = args[++i];
            break;
        // A co-read artifact other than the installed one, so a build-knob sweep can grade
        // several fold-limited builds on one config dir.
        case "--coread":
            coReadPathOverride = args[++i];
            break;
        // An EASE table other than the installed one, for the same reason: `library --fold-users`
        // grades a fold-limited build (`build-ease-table.py --fold-out`) without installing it.
        case "--ease":
            easePathOverride = args[++i];
            break;
        // A feel-vectors build other than the installed one (`build-feel-vectors.py` over a
        // fold-limited coread-edges.db), so `library --fold-users` can grade it in place.
        // Named apart from `--feel`, which is the feel measurement table.
        case "--feel-vectors":
            feelPathOverride = args[++i];
            break;
        case "--rng":
            rngSeed = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--strata":
            strata = true;
            break;
        // Splits a held-out reading list into titles the reader liked and titles they did NOT, and
        // hands the disliked half of the SEED slice to the avoid channel. `library` only: it is the
        // one mode that reads per-entry scores, and a pair graph has no notion of a negative.
        case "--negatives":
            negatives = true;
            break;
        case "--feel":
            feel = true;
            break;
        // Judges each top pick of a held-out reader's page against two of that reader's own series:
        // the one nearest to it in the text space, and the one its card names. `library` only.
        case "--shelf-judged":
            shelfJudged = true;
            break;
        // The next-read grader: would this reader want to read the pick next, and have they
        // probably not met it already. `library` only, because it reads the rest of each reader's
        // list (planning, reading, paused, dropped) and how many other readers list each title.
        case "--next":
            nextRead = true;
            break;
        // How many leading picks count as "the page" for the next-read grader's page columns.
        case "--page":
            pageSize = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        // The listed share from which a title counts as household for the next-read grader.
        case "--household":
            householdShare = double.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        // Writes every pooled candidate's unblended channel values, with the label, for
        // distribution/fit-weights.cs. Only the first variant is dumped: the point is to fit
        // coefficients over one pool, not to compare two.
        case "--dump-features":
            dumpFeatures = args[++i];
            break;
        // Writes every variant's ranked ids per request, for cross-reader overlap
        // (distribution/eval-overlap.py) and for building a page-frequency table.
        case "--dump-picks":
            dumpPicks = args[++i];
            break;
        // --shelf-judged only: each variant's top 20 cards with their reason fields and the shelf
        // series nearest to each pick in the text space, for distribution/eval-captions.py.
        case "--dump-captions":
            dumpCaptions = args[++i];
            break;
        // Pages for distribution/build-page-share.py, from the engine as an install runs it: every
        // channel on and every reader, so the leakage guard below is lifted. Nothing printed by such
        // a run is a result.
        case "--build-pages":
            buildPages = true;
            break;
        // The page-frequency table that commonweight variants read (distribution/eval-overlap.py table).
        case "--common":
            commonPathOverride = args[++i];
            break;
        // Grades against a page-share table without checking that its pages came from readers
        // outside the graded set. For deliberate research runs only; the run's numbers may have
        // seen the readers they grade.
        case "--common-unchecked":
            commonUnchecked = true;
            break;
        // Library mode: which list status makes up a reader's shelf. COMPLETED is what every
        // recorded number uses. CURRENT builds shelves of series still being read, which is closer
        // to what an install holds; the reader-trained artifacts never saw those entries. A comma
        // list (CURRENT,COMPLETED) builds one shelf from both.
        case "--shelf-status":
            shelfStatus = args[++i].ToUpperInvariant();
            if (!shelfStatus.Split(',').All(s => s.Length > 0 && s.All(char.IsAsciiLetterUpper)))
            {
                Console.WriteLine("error: --shelf-status takes list statuses, comma separated.");
                return 1;
            }

            break;
        // The first variant's whole scored pool as float32 records (see PoolDump), plus
        // <path>.requests.csv with each request's seeds, labels and picks and their popularity ranks.
        // For decomposing a ranking by term and for trying a re-ranking offline before building it.
        case "--dump-pool":
            dumpPool = args[++i];
            break;
        // Which slice of the reader population `library` mode is allowed to evaluate on, so a model
        // trained on the other slice can be graded without reading its own training data.
        case "--fold-users":
            var parts = args[++i].Split('/');
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out foldIndex)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out foldCount)
                || foldCount < 2 || foldIndex < 0 || foldIndex >= foldCount)
            {
                Console.WriteLine($"error: --fold-users wants k/n with n >= 2 and 0 <= k < n, not '{args[i]}'.");
                return 2;
            }

            break;
        // Grade an index built by `build-embeddings.cs base-facets`, whose rows carry a different
        // model version and would otherwise all be dropped at load as incompatible - leaving an
        // empty index and a table of zeroes rather than an error.
        case "--facets":
            facetPassage = true;
            break;
        // Score an index built by `build-embeddings.cs <candidate>` with that candidate's model,
        // one of EmbeddingModelProfile.Candidates, instead of the one the settings name.
        case "--model":
            modelOverride = args[++i];
            break;
        // Which per-request metric the .csv carries for eval-compare.py: rr (default), ndcg or r40.
        case "--csv":
            csvMetric = args[++i].ToLowerInvariant();
            break;
        // Prices a NARROWER stored vector without re-embedding anything. Each int8 element is
        // rounded onto the grid a vector of this many bits would have, which is the exact loss
        // packing them at that width would cause - see Requantize. 4 halves the text vectors,
        // which are the single largest thing the process holds. --quant-taste extends it to the
        // behavioural layer, which is a different width and worth pricing separately.
        case "--quant":
            quantBits = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--quant-taste":
            quantTaste = true;
            break;
        // Which slice of the seeds (pair modes) or readers (library) a run may draw requests from.
        // `dev` is four buckets of five and is what every sweep and fit uses; `confirm` is the
        // fifth, looked at once per decision; `all` is the request set every row before v7 used.
        case "--split":
            split = args[++i].ToLowerInvariant();
            splitExplicit = true;
            break;
        // Judged mode: the seeds come from a fixed panel file instead of a label graph, and the
        // top --depth picks are graded against stored judgements rather than against edges.
        case "--panel":
            panelPath = args[++i];
            break;
        case "--synthetic":
            syntheticPath = args[++i];
            break;
        case "--export-index-meta":
            exportIndexMetaPath = args[++i];
            break;
        case "--requests-jsonl":
            requestsJsonlPath = args[++i];
            break;
        case "--panel-set":
            panelSet = args[++i].ToLowerInvariant();
            break;
        case "--depth":
            depth = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--judge":
            judge = args[++i];
            break;
        case "--rubric":
            rubric = args[++i];
            break;
        case "--reserve":
            if (!UserReserve.TryParse(args[++i], out reserveParsed, out reserveSpec))
            {
                Console.WriteLine($"error: --reserve wants '<salt>:<bps>', 'default', or 'none', not '{args[i]}'.");
                return 2;
            }

            break;
        case "--require-excluded-folds":
            var reqSpec = args[++i];
            var reqParts = reqSpec.Split('/');
            var reqKs = reqParts.Length == 2
                ? reqParts[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [];
            var reqSet = new HashSet<int>();
            var reqN = 0;
            var reqOk = reqParts.Length == 2
                && int.TryParse(reqParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out reqN)
                && reqN >= 2
                && reqKs.Length > 0;
            if (reqOk)
            {
                foreach (var item in reqKs)
                {
                    if (!int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fk)
                        || fk < 0 || fk >= reqN || !reqSet.Add(fk))
                    {
                        reqOk = false;
                        break;
                    }
                }
            }

            if (!reqOk || reqSet.Count >= reqN)
            {
                Console.WriteLine($"error: --require-excluded-folds wants k1,k2/n with n >= 2 and 1..(n-1) distinct folds, not '{reqSpec}'.");
                return 2;
            }

            requiredExcludedFolds = reqSet;
            requiredExcludedFoldsSpec = $"{string.Join(',', reqSet.Order())}/{reqN}";
            break;
        case "--exclude-reserve":
            if (!UserReserve.TryParse(args[++i], out excludeReserveParsed, out excludeReserveSpec))
            {
                Console.WriteLine($"error: --exclude-reserve wants '<salt>:<bps>', 'default', or 'none', not '{args[i]}'.");
                return 2;
            }

            excludeReserveExplicit = true;
            break;
        case "--allow-legacy-unreserved-artifacts":
            allowLegacyUnreservedArtifacts = true;
            break;
        case "--app-parity":
            appParity = true;
            break;
        case "--loss-report":
            lossReport = true;
            break;
        case "--norm-audit":
            normAuditEnabled = true;
            break;
        case "--norm-audit-out":
            normAuditOut = args[++i];
            normAuditEnabled = true;
            break;
        case "--filter-type":
            filterTypes = args[++i]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (filterTypes.Count == 0)
            {
                Console.WriteLine("error: --filter-type requires at least one non-empty type name.");
                return 2;
            }

            break;
        case "--no-next-cache":
            useNextCache = false;
            break;
        case "--anchor-mode":
            anchorMode = args[++i].ToLowerInvariant();
            if (anchorMode is not ("consensus" or "content"))
            {
                Console.WriteLine($"error: --anchor-mode wants 'consensus' or 'content', not '{anchorMode}'.");
                return 2;
            }

            break;
        // An unrecognised flag is an error, never a variant. Variant names are free-form (they
        // become CSV filenames), so a mistyped or borrowed flag used to be accepted silently as
        // one: `--libraries 300` scored two variants called "--libraries" and "300", each at the
        // DEFAULT request count, and printed a table that looked entirely normal. The flag names
        // here and in run-reco-suite.ps1 are not the same set, which is how that happens.
        case var flag when flag.StartsWith("--", StringComparison.Ordinal):
            Console.WriteLine($"error: unknown option '{flag}'.");
            return 2;
        default:
            variantArgs.Add(args[i]);
            break;
    }
}

if (split is not ("dev" or "confirm" or "all" or "reserve"))
{
    Console.WriteLine($"error: --split wants 'dev', 'confirm', 'reserve' or 'all', not '{split}'.");
    return 2;
}

if (split == "reserve")
{
    if (mode != "library")
    {
        Console.WriteLine("error: --split reserve is for `library` mode only.");
        return 2;
    }

    if (foldCount > 0)
    {
        Console.WriteLine("error: --split reserve cannot be combined with --fold-users; the outer reserve spans all folds.");
        return 2;
    }

    if (excludeReserveParsed is not null)
    {
        Console.WriteLine("error: --split reserve cannot be combined with --exclude-reserve.");
        return 2;
    }

    if (reserveParsed is null)
    {
        UserReserve.TryParse(UserReserve.DefaultSpec, out reserveParsed, out reserveSpec);
    }
}

if (mode == "library" && split != "reserve" && !buildPages && syntheticPath is null && !excludeReserveExplicit)
{
    UserReserve.TryParse(UserReserve.DefaultSpec, out excludeReserveParsed, out excludeReserveSpec);
}

if (allowLegacyUnreservedArtifacts && (split == "reserve" || buildPages))
{
    Console.WriteLine("error: --allow-legacy-unreserved-artifacts cannot be used with --split reserve or --build-pages.");
    return 2;
}

if (commonUnchecked && (split == "reserve" || buildPages))
{
    Console.WriteLine("error: --common-unchecked cannot be used with --split reserve or --build-pages.");
    return 2;
}

var activeReserveSpec = split == "reserve" ? reserveSpec : excludeReserveSpec;
var activeReserveParsed = split == "reserve" ? reserveParsed : excludeReserveParsed;
var reserveMode = split == "reserve";

// The split and --fold-users hash the same id the same way, so five folds line up with the split's
// five buckets: fold 4 is exactly the confirm set and every other fold is empty inside it.
if (foldCount == 5 && split != "all")
{
    Console.WriteLine("error: --fold-users k/5 selects the same buckets --split does. Use another fold count, or --split all.");
    return 2;
}

if (panelPath is not null && depth > limit)
{
    Console.WriteLine($"error: --depth {depth} is deeper than the {limit} picks each request asks for (--limit).");
    return 2;
}

if (panelPath is not null)
{
    if (mode != "single")
    {
        Console.WriteLine("error: --panel is single-seed only. The panel is a list of seeds, one request each.");
        return 2;
    }

    if (panelSet is not ("dev" or "holdout" or "all"))
    {
        Console.WriteLine($"error: --panel-set wants 'dev', 'holdout' or 'all', not '{panelSet}'.");
        return 2;
    }

    if (!File.Exists(panelPath))
    {
        Console.WriteLine($"error: no panel at {panelPath}. Build it: python distribution/build-eval-panel.py");
        return 2;
    }

    labelKind = "judged";
}

if (shelfJudged && (mode != "library" || panelPath is not null))
{
    Console.WriteLine("error: --shelf-judged is library mode only, and replaces --panel there.");
    return 2;
}

if (dumpCaptions is not null && !shelfJudged)
{
    Console.WriteLine("error: --dump-captions needs --shelf-judged.");
    return 2;
}

if (nextRead && mode != "library")
{
    Console.WriteLine("error: --next is library mode only. It grades against whole reading lists.");
    return 2;
}

if (nextRead && (pageSize < 1 || pageSize > limit))
{
    Console.WriteLine($"error: --page {pageSize} has to be between 1 and the {limit} picks each request asks for (--limit).");
    return 2;
}

if (shelfJudged && depth > limit)
{
    Console.WriteLine($"error: --depth {depth} is deeper than the {limit} picks each request asks for (--limit).");
    return 2;
}

if (labelKind == "judged" && panelPath is null)
{
    Console.WriteLine("error: --labels judged needs --panel. Judgements only exist for the panel's seeds.");
    return 2;
}

if (labelKind is not ("reco" or "coread" or "mu" or "mu-human" or "judged"))
{
    Console.WriteLine($"error: --labels wants 'reco', 'coread', 'mu' or 'mu-human', not '{labelKind}'.");
    return 2;
}

if (csvMetric is not ("rr" or "ndcg" or "r40" or "neg"))
{
    Console.WriteLine($"error: --csv wants 'rr', 'ndcg', 'r40' or 'neg', not '{csvMetric}'.");
    return 2;
}

if (negatives && mode != "library")
{
    Console.WriteLine("error: --negatives only means anything in `library` mode.");
    Console.WriteLine("  A pair graph says which titles go together, never which one somebody");
    Console.WriteLine("  disliked. Only a reading list carries a score to read that off.");
    return 2;
}

if (csvMetric == "neg" && !negatives)
{
    Console.WriteLine("error: --csv neg needs --negatives, which is what produces that column.");
    return 2;
}

if (mode == "single")
{
    seedsPerRequest = 1;
}

var dumpPath = Path.Combine(configDir, "mangabaka.db");
if (!File.Exists(dumpPath) && Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR") is { Length: > 0 } sharedDumpDir)
{
    dumpPath = Path.Combine(sharedDumpDir, "mangabaka.db");
}
var vectorPath = Path.Combine(configDir, "embeddings.db");
var graphPath = Path.Combine(configDir, "reco-edges.db");
var coReadPath = coReadPathOverride ?? Path.Combine(configDir, "coread-edges.db");
// Built by distribution/build-mu-graph.cs out of the MangaBaka FULL dump. Unlike the other two it
// is not part of an install, so it defaults to .artifacts/ like the co-read working database does.
// Prefer an installed copy if one exists, so this keeps working once an MU channel ships.
var muInstalled = Path.Combine(configDir, "mu-edges.db");
var muPath = muPathOverride ?? (File.Exists(muInstalled) ? muInstalled : Path.Combine(artifactsDir, "mu-edges.db"));
// Behavioural vectors. Declared beside the other artifacts because the fold guard below has to see
// it: this is the one artifact actually TRAINED on readers, so it is the one the guard exists for.
var tastePath = tastePathOverride ?? Path.Combine(configDir, "taste-vectors.db");
var feelPath = feelPathOverride ?? Path.Combine(configDir, "feel-vectors.db");
if (feelPathOverride is not null && !File.Exists(feelPathOverride))
{
    Console.WriteLine($"error: no feel vectors at {feelPathOverride}");
    return 2;
}
// The EASE table, where the app installs it (AppPaths.EaseDbPath). Variants that do not name an
// `easepath` read it, so `default` stays the engine as shipped.
var easePath = easePathOverride ?? Path.Combine(configDir, "ease-table.db");

if (!File.Exists(dumpPath))
{
    Console.WriteLine($"error: no dump at {dumpPath}");
    return 2;
}

if (!File.Exists(vectorPath) && !File.Exists(Path.ChangeExtension(vectorPath, ".mkemb")))
{
    Console.WriteLine($"error: no vector index at {vectorPath}");
    return 2;
}

var labelPath = labelKind switch
{
    "reco" => graphPath,
    "coread" => coReadPath,
    _ => muPath,
};

if (mode != "library" && panelPath is null && syntheticPath is null && !File.Exists(labelPath))
{
    Console.WriteLine($"error: no {labelKind} graph at {labelPath} - that file IS the label set here.");
    if (labelKind.StartsWith("mu", StringComparison.Ordinal))
    {
        Console.WriteLine("  Build it first: dotnet run distribution/build-mu-graph.cs");
        Console.WriteLine("  It needs the MangaBaka FULL dump, which is not what an install downloads by default.");
    }

    return 2;
}

if (mode == "library" && syntheticPath is null && !File.Exists(workPath))
{
    Console.WriteLine($"error: no co-read working database at {workPath}.");
    Console.WriteLine("  `library` mode reads real reading lists out of the fetcher's working state,");
    Console.WriteLine("  which lives in .artifacts/ and does not ship with an install. Pass --work.");
    return 2;
}

var isLibrary = mode == "library";
var variants = variantArgs.Count > 0
    ? variantArgs.Select(spec => Variants.Parse(spec, isLibrary)).ToList()
    : [Variants.Parse("nocrowd", isLibrary), Variants.Parse("default", isLibrary)];

if (labelKind == "judged" && variants.Find(v => v.Baseline is not null) is { } control)
{
    Console.WriteLine($"error: `{control.Name}` is a control that never calls the recommender. The judged panel reads card reasons, so it runs in the plain modes only.");
    return 2;
}

// A variant that runs the EASE channel without naming a table reads the installed one, and with no
// table installed the channel is off, exactly as in the app. An explicit `easepath` that is missing
// is still an error below.
for (var v = 0; v < variants.Count; v++)
{
    if (variants[v].Ease.Weight > 0 && variants[v].EasePath is null)
    {
        variants[v] = File.Exists(easePath)
            ? variants[v] with { EasePath = easePath }
            : variants[v] with { Ease = variants[v].Ease with { Weight = 0 } };
    }
}

if (variants.Any(v => v.Ease.Weight > 0 && v.EasePath == easePath))
{
    Console.WriteLine($"ease     : {easePath}");
}
else if (easePathOverride is null && variants.Any(v => Variants.RunsEase(v.Name)))
{
    Console.WriteLine($"note     : no EASE table at {easePath}, so 'default' runs without that channel.");
}

var modelKind = modelOverride ?? Settings.ReadEmbeddingModel(Path.Combine(configDir, "maki.db")) ?? "base";
var modelProfile = EmbeddingModelProfile.Resolve(modelKind);
if (modelOverride is not null)
{
    if (!EmbeddingModelProfile.Candidates.TryGetValue(modelOverride, out var candidate))
    {
        Console.WriteLine($"error: unknown --model '{modelOverride}'. Known: {string.Join(", ", EmbeddingModelProfile.Candidates.Keys)}");
        return 2;
    }

    modelProfile = candidate;
}
if (facetPassage)
{
    modelProfile = modelProfile with
    {
        Version = modelProfile.Version + "-facets",
        PassageFacets = true,
    };
}

var options = new EmbeddingOptions(
    Path.Combine(configDir, "models"), vectorPath, Path.Combine(configDir, "cache"),
    modelProfile)
{
    Enabled = true,
};
var dumpOptions = new MangaBakaDumpOptions(dumpPath, Path.Combine(configDir, "cache"));

Console.WriteLine($"config   : {configDir}");
Console.WriteLine($"model    : {modelKind} ({options.Model.Version}, {options.Dimensions} dims)");
Console.WriteLine($"mode     : {mode}");
Console.WriteLine($"limit    : top {limit} per request");
if (panelPath is not null)
{
    Console.WriteLine($"panel    : {panelPath}, set '{panelSet}', judged at depth {depth}");
}
else
{
    Console.WriteLine(split switch
    {
        "dev" => "split    : dev (four buckets of five). Sweep and fit here; confirm once with --split confirm.",
        "confirm" => "split    : CONFIRM (the held-back fifth). One look per decision, never a sweep.",
        _ => "split    : all (the request sets every row before v7 was scored on)",
    });
}

var store = new EmbeddingStore(options);
var dumpStore = new MangaBakaLocalStore(dumpOptions, new Quiet<MangaBakaLocalStore>());

// Reader-trained layers the index would load. The ranking channels are not their only readers:
// --shelf-judged picks each pick's anchor seed with them and blind-spot lanes cluster on taste.
// So in `library` mode a layer not shown to hold out the graded readers stays out of the index,
// unless a ranking variant asks for it, in which case the fold guard below refuses the run.
bool KeepLayer(string path, bool ranked)
{
    var durablePath = Path.ChangeExtension(path, ".mkvec");
    var hasDb = File.Exists(path);
    var hasDurable = File.Exists(durablePath);
    if (mode != "library" || buildPages || syntheticPath is not null || (!hasDb && !hasDurable))
    {
        return true;
    }

    // Compact durable layers (.mkvec) are always full-population (trainingFold=all, reserveSpec=none),
    // so they cannot be kept in a held-out library eval unless a variant explicitly asked for them
    // (in which case the fold/reserve guard below refuses the run).
    if (hasDurable && (!hasDb || File.GetLastWriteTimeUtc(durablePath) >= File.GetLastWriteTimeUtc(path)))
    {
        return ranked;
    }

    if (reserveMode)
    {
        return ranked || string.Equals(ReadReserveSpec(path), reserveSpec, StringComparison.Ordinal);
    }

    if (foldCount == 0)
    {
        return false;
    }

    var expectedFolds = requiredExcludedFolds ?? [foldIndex];
    var foldOk = ReadTrainingFolds(path) is { Count: > 0 } folds && HoldsOut(folds, expectedFolds, foldCount);
    var resOk = allowLegacyUnreservedArtifacts || excludeReserveParsed is null || string.Equals(ReadReserveSpec(path), excludeReserveSpec, StringComparison.Ordinal);
    return ranked || (foldOk && resOk);
}

var excludedFolds = foldCount > 0
    ? (requiredExcludedFolds ?? [foldIndex])
    : new HashSet<int>();
if (requiredExcludedFolds is not null)
{
    var reqN = int.Parse(requiredExcludedFoldsSpec.Split('/')[1], CultureInfo.InvariantCulture);
    if (foldCount <= 0 || foldCount != reqN || !requiredExcludedFolds.Contains(foldIndex))
    {
        Console.WriteLine($"error: --require-excluded-folds {requiredExcludedFoldsSpec} requires --fold-users k/{reqN} where k is in the excluded set.");
        return 2;
    }
}

bool HoldsOutExpected(HashSet<int> trained) =>
    HoldsOut(trained, excludedFolds, foldCount);

var keepTaste = KeepLayer(tastePath, variants.Any(v => v.Taste.Weight > 0));
var keepFeel = KeepLayer(feelPath, variants.Any(v => v.Recommender.UseFeelVectors));
var absentLayer = Path.Combine(configDir, "cache", "layer-left-out.db");
foreach (var (name, kept, path) in new[] { ("taste", keepTaste, tastePath), ("feel", keepFeel, feelPath) })
{
    if (!kept)
    {
        Console.WriteLine($"note     : {name} vectors at {path} are left out of the index: nothing shows they held out the graded readers.");
    }
}

// One cache across every variant: tuning changes scoring, never the index, and a rebuild per
// variant would dominate the run.
var cache = new VectorIndexCache(
    options, dumpOptions, new Quiet<VectorIndexCache>(),
    new TasteVectorOptions(keepTaste ? tastePath : absentLayer, Path.Combine(configDir, "cache")),
    new FeelVectorOptions(keepFeel ? feelPath : absentLayer, Path.Combine(configDir, "cache")));
var graphCache = new RecoGraphCache(
    new RecoGraphOptions(graphPath, Path.Combine(configDir, "cache")), new Quiet<RecoGraphCache>());
var coReadCache = new CoReadCache(
    new CoReadOptions(coReadPath, Path.Combine(configDir, "cache")), new Quiet<CoReadCache>());

var warm = Stopwatch.StartNew();
if (await cache.GetAsync() is not { } index)
{
    Console.WriteLine("error: the vector index is empty — nothing embedded yet.");
    return 1;
}

Console.WriteLine($"index    : {index.Count} series, built in {warm.Elapsed.TotalSeconds:F1}s");

if (exportIndexMetaPath is not null)
{
    var dir = Path.GetDirectoryName(Path.GetFullPath(exportIndexMetaPath));
    if (!string.IsNullOrEmpty(dir))
    {
        Directory.CreateDirectory(dir);
    }

    var metaSb = new StringBuilder("id\tfranchise\ttype_id\tauthors\tartists\tpopularity\n");
    for (var row = 0; row < index.Count; row++)
    {
        metaSb.Append(index.IdAt(row)).Append('\t')
            .Append(index.FranchiseAt(row)).Append('\t')
            .Append(index.TypeAt(row)).Append('\t')
            .AppendJoin(',', index.AuthorsAt(row).ToArray()).Append('\t')
            .AppendJoin(',', index.ArtistsAt(row).ToArray()).Append('\t')
            .Append(index.PopularityAt(row)).Append('\n');
    }

    File.WriteAllText(exportIndexMetaPath, metaSb.ToString());
    Console.WriteLine($"exported : {index.Count} index metadata rows to {exportIndexMetaPath}");
    return 0;
}

if (quantBits is > 0 and < 8)
{
    if (EmbeddingMath.ShouldPack(index.Dimensions))
    {
        Console.WriteLine($"error: --quant prices int8 rows, and this {index.Dimensions}-dim index already stores 4-bit levels.");
        Console.WriteLine($"  Raise EmbeddingMath.PackMinimumDimensions above {index.Dimensions} to compare against int8.");
        return 2;
    }

    index = index.Requantized(quantBits, quantTaste, out var text, out var taste);
    cache.ReplaceLoadedForEval(index);
    Console.WriteLine(
        $"quant    : {quantBits}-bit grid, {text.Changed * 100.0 / text.Total:F1}% of text elements moved" +
        (quantTaste ? $", {taste.Changed * 100.0 / Math.Max(1, taste.Total):F1}% of behavioural" : "") +
        $" (text vectors would be {index.Count * (long)index.Dimensions * quantBits / 8 / 1048576.0:F0} MB packed" +
        $" against {index.Count * (long)index.Dimensions / 1048576.0:F0} MB)");
}

if (foldCount > 0)
{
    if (mode != "library")
    {
        Console.WriteLine("error: --fold-users only means anything in `library` mode.");
        Console.WriteLine("  The pair modes are seeded from a label graph, not from readers, so there is no");
        Console.WriteLine("  user population to split. Use `library`.");
        return 2;
    }

    Console.WriteLine(requiredExcludedFolds is not null
        ? $"fold     : evaluating on user fold {foldIndex} of {foldCount} (requiring artifacts exclude folds {requiredExcludedFoldsSpec})"
        : $"fold     : evaluating on user fold {foldIndex} of {foldCount}");

    // The leakage rule at the user level, enforced here rather than trusted to whoever built the
    // artifact. An artifact that recorded no training fold was built from everybody, which is the
    // normal state today and only an error once something claims otherwise.
    var expectedExcludedLabel = string.Join(',', excludedFolds.Order());
    foreach (var (name, path) in new[]
             {
                 ("reco", graphPath), ("coread", coReadPath), ("mu", muPath), ("taste", tastePath), ("feel", feelPath),
             })
    {
        if (ReadTrainingFolds(path) is not { Count: > 0 } trained || HoldsOutExpected(trained))
        {
            continue;
        }

        Console.WriteLine($"error: {name} artifact at {path} was trained on folds {string.Join(',', trained.Order())}, "
            + $"not every fold of {foldCount} except {expectedExcludedLabel}.");
        Console.WriteLine("       A different split or a fold it saw puts graded/held-out readers in its training data.");
        Console.WriteLine($"       Rebuild it with --fold-out {expectedExcludedLabel}/{foldCount}.");
        return 2;
    }

    // The artifacts TRAINED on readers must also say which folds they saw: one that says "all", or
    // nothing, learned from the readers being graded too. The check above lets that through, which
    // is right for the pair graphs and wrong for these.
    var readerTrained = new List<(string Name, string Path)>();
    if (variants.Any(v => v.Taste.Weight > 0))
    {
        readerTrained.Add(("taste", tastePath));
    }

    if (variants.Any(v => v.Recommender.UseFeelVectors))
    {
        readerTrained.Add(("feel", feelPath));
    }

    readerTrained.AddRange(variants
        .Where(v => v.EasePath is not null && v.Ease.Weight > 0)
        .Select(v => v.EasePath!).Distinct().Select(p => ("ease", p)));
    readerTrained.AddRange(variants
        .Where(v => v.RankerPath is not null)
        .Select(v => v.RankerPath!).Distinct().Select(p => ("ranker", p)));
    foreach (var (name, path) in readerTrained)
    {
        var durableExt = name switch
        {
            "ease" => ".mkweights",
            "ranker" => ".mkranker",
            _ => ".mkvec",
        };
        var durablePath = Path.ChangeExtension(path, durableExt);
        if (File.Exists(durablePath)
            && (!File.Exists(path) || File.GetLastWriteTimeUtc(durablePath) >= File.GetLastWriteTimeUtc(path)))
        {
            Console.WriteLine($"error: {name} durable binary artifact at {durablePath} is a full-population build and cannot be used in a fold-out evaluation.");
            Console.WriteLine($"       Build a fold-out SQLite artifact with --fold-out {foldIndex}/{foldCount} and pass it explicitly.");
            return 2;
        }

        if (!File.Exists(path))
        {
            continue;
        }

        if (ReadTrainingFolds(path) is not { Count: > 0 } trained)
        {
            Console.WriteLine($"error: {name} artifact at {path} records no training fold, so it learned from every reader.");
            Console.WriteLine($"       Build it with fold {foldIndex} held out{(name == "taste" ? " and pass it with --taste" : string.Empty)}.");
            return 2;
        }

        if (!HoldsOutExpected(trained))
        {
            Console.WriteLine($"error: {name} artifact at {path} was trained on folds {string.Join(',', trained.Order())}, "
                + $"not every fold of {foldCount} except {expectedExcludedLabel}.");
            Console.WriteLine($"       Rebuild it with --fold-out {expectedExcludedLabel}/{foldCount}.");
            return 2;
        }
    }
}

if (mode == "library" && syntheticPath is null && activeReserveParsed is not null)
{
    Console.WriteLine(reserveMode
        ? $"reserve  : evaluating on outer reserved test set '{reserveSpec}' (every look is logged)"
        : $"reserve  : excluding outer reserved test set '{excludeReserveSpec}' from {(buildPages ? "page-share build" : "dev/cross-fit")} pool");

    if (allowLegacyUnreservedArtifacts)
    {
        Console.WriteLine("WARNING  : --allow-legacy-unreserved-artifacts active; reserved readers are excluded from evaluation/reference sets,");
        Console.WriteLine("           but upstream artifacts are not checked for reserveSpec (diagnostic baseline only).");
    }
    else
    {
        var reserveChecked = new List<(string Name, string Path)>();
        if (variants.Any(v => v.Taste.Weight > 0))
        {
            reserveChecked.Add(("taste", tastePath));
        }

        if (variants.Any(v => v.Recommender.UseFeelVectors))
        {
            reserveChecked.Add(("feel", feelPath));
        }

        if (variants.Any(v => v.CoRead)
            && (reserveMode || buildPages
                || (foldCount > 0 && ReadTrainingFolds(coReadPath) is { Count: > 0 } coReadFoldsForReserve && HoldsOutExpected(coReadFoldsForReserve))))
        {
            reserveChecked.Add(("coread", coReadPath));
        }

        reserveChecked.AddRange(variants
            .Where(v => v.EasePath is not null && v.Ease.Weight > 0)
            .Select(v => v.EasePath!).Distinct().Select(p => ("ease", p)));
        reserveChecked.AddRange(variants
            .Where(v => v.RankerPath is not null)
            .Select(v => v.RankerPath!).Distinct().Select(p => ("ranker", p)));

        foreach (var (name, path) in reserveChecked)
        {
            var durableExt = name switch
            {
                "coread" => ".mkpairs",
                "ease" => ".mkweights",
                "ranker" => ".mkranker",
                _ => ".mkvec",
            };
            var durablePath = Path.ChangeExtension(path, durableExt);
            if (File.Exists(durablePath)
                && (!File.Exists(path) || File.GetLastWriteTimeUtc(durablePath) >= File.GetLastWriteTimeUtc(path)))
            {
                Console.WriteLine($"error: {name} durable binary artifact at {durablePath} is a full-population build (reserveSpec='none'), expected '{activeReserveSpec}'.");
                Console.WriteLine($"       Rebuild it with --exclude-reserve {activeReserveSpec} and pass the SQLite artifact explicitly.");
                return 2;
            }

            if (!File.Exists(path))
            {
                continue;
            }

            var actual = ReadReserveSpec(path);
            if (!string.Equals(actual, activeReserveSpec, StringComparison.Ordinal))
            {
                Console.WriteLine($"error: {name} artifact at {path} declares reserveSpec '{actual}', expected '{activeReserveSpec}'.");
                Console.WriteLine($"       Rebuild it with --exclude-reserve {activeReserveSpec} so reserved test readers never enter training.");
                return 2;
            }
        }
    }
}

var feelIndex = feel ? FeelIndex.Build(dumpPath, index) : null;

// A recommender per distinct tuning triple. Near-free to construct: the expensive state (the vector
// index, both graphs) lives in the caches and is shared across all of them.
var recommenders = new Dictionary<
    (RecoGraphTuning, CoReadTuning, RecommenderTuning, TasteVectorTuning, EaseTuning, string?, string?, string?), SemanticRecommender>();
var easeCaches = new Dictionary<string, EaseCache>(StringComparer.OrdinalIgnoreCase);
var pageFrequencies = new Dictionary<string, PageFrequency>(StringComparer.OrdinalIgnoreCase);
var rankerModels = new Dictionary<string, RankerModel>(StringComparer.OrdinalIgnoreCase);
var fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
SemanticRecommender RecommenderFor(
    RecoGraphTuning graphTuning, CoReadTuning coReadTuning, RecommenderTuning recoTuning,
    TasteVectorTuning tasteTuning, EaseTuning? easeTuning = null, string? easePath = null,
    string? commonPath = null, string? rankerPath = null)
{
    if (recoTuning.CommonWeight <= 0)
    {
        commonPath = null;
    }

    easeTuning ??= EaseTuning.Default;
    if (easeTuning.Weight <= 0)
    {
        easePath = null;
    }

    var key = (graphTuning, coReadTuning, recoTuning, tasteTuning, easeTuning, easePath, commonPath, rankerPath);
    if (!recommenders.TryGetValue(key, out var found))
    {
        PageFrequency? pageFrequency = null;
        if (commonPath is not null && !pageFrequencies.TryGetValue(commonPath, out pageFrequency))
        {
            pageFrequency = pageFrequencies[commonPath] = PageFrequency.Load(commonPath);
        }

        EaseCache? easeCache = null;
        if (easePath is not null && !easeCaches.TryGetValue(easePath, out easeCache))
        {
            easeCache = easeCaches[easePath] = new EaseCache(new EaseOptions(easePath), new Quiet<EaseCache>());
        }

        RankerModel? rankerModel = null;
        if (rankerPath is not null && !rankerModels.TryGetValue(rankerPath, out rankerModel))
        {
            rankerModel = rankerModels[rankerPath] = RankerModel.LoadFromSqlite(rankerPath);
        }

        found = new SemanticRecommender(
            options, dumpOptions, store, cache, graphCache, graphTuning, coReadCache, coReadTuning,
            new Quiet<SemanticRecommender>(), recoTuning, tasteTuning, easeCache, easeTuning, pageFrequency,
            ranker: rankerModel);
        recommenders[key] = found;
    }

    return found;
}

// The engine drops back to the linear blend without an error when a layer the ranker needs is
// missing. A page graded under a ranker's name has to have been ordered by it, unless `rankeroptional`
// lets the engine choose as the app does. `rankedRows` beside the picks then says which pages it ordered.
static void RequireRanked(Variant variant, SemanticRecommender recommender, long rankedBefore, int picks)
{
    if (variant.RankerPath is not null && !variant.RankerOptional && picks > 0 && recommender.RankedRequests == rankedBefore)
    {
        throw new InvalidOperationException(
            $"variant '{variant.Name}' asks for the ranker {variant.RankerPath}, but the engine ranked this page "
            + "without it. It needs feel vectors, a taste layer and a mixed EASE table (--ease or easepath), "
            + "and rankerwithfactors=true when that table has factors.");
    }
}

// The leakage rule, enforced here rather than trusted to the caller. A variant asking for the
// graded channel is told, not silently obeyed: a run where the graph reads its own answers looks
// like a spectacular result and is worth nothing.
// `mu` and `mu-human` forbid nothing: no shipped channel reads mu-edges.db, which is the entire
// point of them. THIS MUST CHANGE THE DAY AN MU CHANNEL SHIPS, or that channel will be graded
// against its own input and look spectacular.
var forbidGraph = mode == "library" || syntheticPath is not null ? false : labelKind == "reco";
// A co-read graph built with `fetch-coread-graph.cs build --fold-out` is the exception in `library`
// mode: the fold guard above has already refused one that saw the graded fold.
var coReadFoldLimited = mode == "library"
    && ((reserveMode && string.Equals(ReadReserveSpec(coReadPath), reserveSpec, StringComparison.Ordinal))
        || (foldCount > 0
            && ReadTrainingFolds(coReadPath) is { Count: > 0 } coReadFolds
            && HoldsOutExpected(coReadFolds)
            && (allowLegacyUnreservedArtifacts || excludeReserveParsed is null || string.Equals(ReadReserveSpec(coReadPath), excludeReserveSpec, StringComparison.Ordinal))));
var forbidCoRead = !buildPages && syntheticPath is null && ((mode == "library" && !coReadFoldLimited) || labelKind == "coread");
if (coReadFoldLimited)
{
    Console.WriteLine("note     : the co-read graph was built without the graded readers, so it stays on.");
}

var forbidTaste = !buildPages && syntheticPath is null && (labelKind == "coread" || (mode == "library" && foldCount == 0 && !reserveMode));
var forbidFeel = !buildPages && syntheticPath is null
    && ((mode != "library" && labelKind is "reco" or "coread") || (mode == "library" && foldCount == 0 && !reserveMode));

// Everything that decides how a variant ranks, except how it weighs the seeds: its settings, and the
// content of every file it reads. Two runs with the same engine record ran the same engine, whatever
// the variants were called, which is how eval-dated-decision.py matches its readN report.
System.Text.Json.Nodes.JsonObject EngineOf(Variant variant)
{
    string Content(bool used, string? path) =>
        !used ? "off"
        : path is null || !File.Exists(path) ? "absent"
        : fileHashes.TryGetValue(path, out var known) ? known : fileHashes[path] = FileSha256(path);
    var settings = variant with
    {
        Name = string.Empty,
        EasePath = null,
        CommonPath = null,
        RankerPath = null,
        PriorPath = null,
        ScoreWeights = false,
        DateWeights = null,
    };
    return new System.Text.Json.Nodes.JsonObject
    {
        ["settings"] = settings.ToString(),
        ["votes"] = Content(variant.CoGraph && !forbidGraph, graphPath),
        ["coread"] = Content(variant.CoRead && !forbidCoRead, coReadPath),
        ["taste"] = Content(variant.Taste.Weight > 0 && !forbidTaste, tastePath),
        ["feel"] = Content(variant.Recommender.UseFeelVectors && !forbidFeel, feelPath),
        ["ease"] = Content(variant.Ease.Weight > 0 && !forbidTaste, variant.EasePath),
        ["common"] = Content(variant.Recommender.CommonWeight > 0, variant.CommonPath ?? commonPathOverride),
        ["prior"] = Content(variant.PriorWeight != 0, variant.PriorPath),
        ["ranker"] = variant.RankerPath is null ? "off" : RankerPayloadSha256(variant.RankerPath),
        ["rankerCohorts"] = variant.RankerPath is null ? "" : ReadTrainingCohorts(variant.RankerPath),
    };
}

if (buildPages)
{
    if (mode != "library" || dumpPicks is null || foldCount > 0)
    {
        Console.WriteLine("error: --build-pages is for `library --dump-picks` over every reader (no --fold-users).");
        return 2;
    }

    Console.WriteLine("note     : --build-pages lifts the leakage guard; every column below reads its own training data and is NOT a result.");
    Console.WriteLine("note     : --build-pages holds nothing out: each reader's whole shelf seeds and is excluded from their page.");
}
foreach (var v in variants)
{
    if ((forbidGraph && v.CoGraph) || (forbidCoRead && v.CoRead))
    {
        var which = forbidGraph && v.CoGraph ? "vote" : "co-read";
        Console.WriteLine($"note     : forcing the {which} channel off for '{v.Name}' — it provides the labels.");
    }

    if (v.EasePath is not null && !File.Exists(v.EasePath))
    {
        Console.WriteLine($"error: no EASE table at {v.EasePath}.");
        return 2;
    }

    if (v.RankerPath is not null && !File.Exists(v.RankerPath))
    {
        Console.WriteLine($"error: no ranker artifact at {v.RankerPath}.");
        return 2;
    }

    if (v.RankerPath is not null && v.Baseline is not null)
    {
        Console.WriteLine($"error: '{v.Name}' is a fixed list, so it cannot use a ranker.");
        return 2;
    }

    if (v.RankerPath is not null && (forbidTaste || forbidFeel))
    {
        Console.WriteLine(
            $"error: variant '{v.Name}' asks for a ranker, but this run forces off the taste or feel layer it "
            + "needs, so it would grade the linear blend. Pass --fold-users with fold-limited artifacts.");
        return 2;
    }

    if (forbidTaste && v.Ease.Weight > 0)
    {
        Console.WriteLine(
            $"note     : forcing the EASE channel off for '{v.Name}': it is trained on the "
            + "reading lists these labels come from.");
    }

    if (forbidTaste && v.Taste.Weight > 0)
    {
        Console.WriteLine(
            $"note     : forcing the behavioural channel off for '{v.Name}' — it is trained on the "
            + "reading lists these labels come from.");
    }

    if (forbidFeel && v.Recommender.UseFeelVectors)
    {
        Console.WriteLine(
            $"note     : forcing feel vectors off for '{v.Name}': they are trained on the pairs or "
            + "reading lists these labels come from.");
    }
}

// The one label set that shares a population with the behavioural model without sharing a signal.
// Not forced off, because submitted "if you liked X, try Y" pairs are a curatorial act the trainer
// never sees, which is the same relationship the vote and co-read graphs already have with each
// other. Worth saying out loud all the same.
if (labelKind == "reco" && variants.Any(v => v.Taste.Weight > 0))
{
    Console.WriteLine(
        "note     : these labels come from the same AniList population the behavioural channel "
        + "trains on. Different signal, shared readers - read mu-human beside it.");
}

// What the per-request CSVs are keyed on. `library` mode grades against held-out slices of real
// reading lists, not against any label artifact, so its runs must not land in a label set's file.
var csvSuffix = mode == "library" ? "library" : labelKind;

// The confirmation set draws from its own stream, so it is not the dev sample with rows removed.
var rng = new Random(split == "confirm" ? rngSeed + 7919 : rngSeed);
/// <summary>
/// Scored entries a reader needs before their own mean is worth subtracting from. Below this the
/// mean is one or two numbers and "well under it" is noise, which would hand the avoid channel
/// titles nobody disliked.
/// </summary>
const int MinScoredForMean = 5;

/// <summary>Upper popularity ranks of the three label bands the strata report splits recall by.</summary>
long[] TargetBounds = [1_000L, 20_000L, long.MaxValue];

/// <summary>
/// How hard a held-out dislike pushes, from how far under the reader's own mean it sits.
///
/// <para>
/// The app's own scale is <c>(5 - rating) / 4</c>: four steps between the neutral point and the
/// bottom. This lays the same four-step band over the gap instead of over an absolute score,
/// because a reader's own zero is where most of the variance in these lists is - the qualifying
/// gap of 15 POINT_100 points maps to 0.25 and a 40-point one to 1.0.
/// </para>
/// </summary>
static double AvoidStrength(double gap) => Math.Clamp(0.25 + (0.75 * (gap - 15.0) / 25.0), 0.25, 1.0);

if (requestsJsonlPath is not null)
{
    if (panelPath is not null)
    {
        Console.Error.WriteLine("error: --panel and --requests-jsonl cannot be used together.");
        return 2;
    }

    if (foldCount == 0)
    {
        Console.Error.WriteLine("error: --requests-jsonl requires --fold-users <k>/<n> so artifact fold checks are enforced.");
        return 2;
    }

    if (splitExplicit && split != "all")
    {
        Console.Error.WriteLine($"error: --requests-jsonl uses its own prepared cohort and does not support --split {split} (use --split all or omit --split).");
        return 2;
    }

    split = "all";
}

if (normAuditOut is not null && variants.Count > 1)
{
    Console.WriteLine("error: --norm-audit-out writes a single JSON file and requires exactly one variant (omit --norm-audit-out to write per-variant files).");
    return 2;
}

if (normAuditEnabled && (syntheticPath is not null || labelKind == "judged" || shelfJudged))
{
    Console.WriteLine("error: --norm-audit is not supported in --synthetic, --labels judged, or --shelf-judged modes.");
    return 2;
}

if (filterTypes is { Count: > 0 })
{
    if (!normAuditEnabled)
    {
        Console.WriteLine("error: --filter-type filters pages without filtering held-out labels and requires --norm-audit.");
        return 2;
    }

    if (syntheticPath is not null || labelKind == "judged" || shelfJudged)
    {
        Console.WriteLine("error: --filter-type is not supported in --synthetic, --labels judged, or --shelf-judged modes.");
        return 2;
    }

    if (dumpPicks is not null || reserveMode)
    {
        Console.WriteLine("error: --filter-type is diagnostic only and cannot be combined with --dump-picks or --split reserve.");
        return 2;
    }

    if (variants.Any(v => v.Baseline is not null))
    {
        Console.WriteLine("error: --filter-type cannot be combined with baseline variants.");
        return 2;
    }

    var unknownTypes = filterTypes.Where(t => !index.TryGetTypeId(t, out _)).ToList();
    if (unknownTypes.Count > 0)
    {
        Console.WriteLine($"error: unknown --filter-type value(s): {string.Join(", ", unknownTypes)}.");
        return 2;
    }
}

if (syntheticPath is not null)
{
    // A public shelf has no reading dates, scores or watched list, and this path runs the engine's own
    // lanes. An option it would drop leaves two arms with the same pages, which reads as a tie.
    foreach (var v in variants.Where(v =>
                 v.ScoreWeights || v.DateWeights is not null || v.AiredWeight > 0 || v.PriorWeight != 0 || v.Lanes > 0))
    {
        Console.Error.WriteLine(
            $"error: '{v.Name}' sets seed weights, airedweight, priorweight or lanes, which --synthetic pages cannot use.");
        return 2;
    }

    var synDir = dumpPicks ?? Path.Combine(artifactsDir, "eval", "synthetic");
    Directory.CreateDirectory(synDir);
    var lines = File.ReadAllLines(syntheticPath).Skip(1).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
    var synShelves = lines.Select(line =>
    {
        var cells = line.Split('\t');
        var seeds = cells[4].Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => long.Parse(s, CultureInfo.InvariantCulture))
            .ToList();
        return (Id: cells[0], Seeds: seeds);
    }).ToList();
    Console.WriteLine($"synthetic: {synShelves.Count} public shelves from {syntheticPath}");
    List<long>? synPopular = null;
    foreach (var variant in variants)
    {
        var recommender = RecommenderFor(
            variant.Graph, variant.CoReadTuning, variant.Recommender, variant.Taste, variant.Ease,
            variant.EasePath, variant.CommonPath ?? commonPathOverride, variant.RankerPath);
        var rankedPages = 0;
        var fallbacksAtStart = recommender.RankerFallbacks;
        var sb = new StringBuilder("shelf_id\tpicks\n");
        var sw = Stopwatch.StartNew();
        foreach (var (shelfId, seeds) in synShelves)
        {
            List<long> ids;
            if (variant.Baseline == "popular")
            {
                synPopular ??= Enumerable.Range(0, index.Count)
                    .Where(r => index.PopularityAt(r) > 0)
                    .OrderBy(r => index.PopularityAt(r))
                    .Select(r => index.IdAt(r))
                    .ToList();
                var seedSet = seeds.ToHashSet();
                ids = synPopular.Where(id => !seedSet.Contains(id)).Take(limit).ToList();
            }
            else
            {
                var rankedBefore = recommender.RankedRequests;
                var picks = await recommender.GetSimilarAsync(
                    seeds, seeds, limit, RecommendationFilters.None,
                    obscurity: variant.Obscurity, diversity: variant.Diversity,
                    weights: variant.Weights, coGraph: variant.CoGraph, coRead: variant.CoRead,
                    common: true, lanes: true,
                    useRanker: variant.RankerPath is not null, rankerOnLanes: variant.RankerOnLanes);
                RequireRanked(variant, recommender, rankedBefore, picks.Count);
                rankedPages += recommender.RankedRequests > rankedBefore ? 1 : 0;
                ids = picks.Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture)).ToList();
            }

            sb.Append(shelfId).Append('\t').AppendJoin(',', ids).Append('\n');
        }

        var outPath = Path.Combine(synDir, $"pages-{variant.Name}.tsv");
        var pageBytes = Encoding.UTF8.GetBytes(sb.ToString());
        File.WriteAllBytes(outPath, pageBytes);
        // What ordered these pages. judge-page.py refuses pages without it, because two arms that
        // silently ran the same engine look like an honest tie.
        var synAbout = new System.Text.Json.Nodes.JsonObject
        {
            ["variant"] = variant.Name,
            ["shelves"] = synShelves.Count,
            ["shelvesSha256"] = FileSha256(syntheticPath),
            ["limit"] = limit,
            ["pagesTsvSha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pageBytes)).ToLowerInvariant(),
            ["ranker"] = variant.RankerPath is null ? "off" : "on",
            ["rankerPayloadSha256"] = variant.RankerPath is null ? null : RankerPayloadSha256(variant.RankerPath),
            ["rankerOnLanes"] = variant.RankerOnLanes,
            ["rankedPages"] = rankedPages,
            ["rankerFallbacks"] = recommender.RankerFallbacks - fallbacksAtStart,
            ["engine"] = EngineOf(variant),
        };
        File.WriteAllText(
            Path.ChangeExtension(outPath, ".json"),
            synAbout.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(
            $"  {variant.Name,-24} wrote {outPath} ({sw.Elapsed.TotalSeconds:F1}s"
            + (variant.RankerPath is null ? ")" : $", ranker ordered {rankedPages} of {synShelves.Count}, {recommender.RankerFallbacks - fallbacksAtStart} lanes fell back)"));
    }

    return 0;
}

var requests = panelPath is not null
    ? BuildPanelRequests()
    : requestsJsonlPath is not null
        ? BuildJsonlRequests()
        : mode == "library"
            ? BuildLibraryRequests()
            : BuildPairRequests();

if (requests.Count == 0)
{
    Console.WriteLine("error: no scorable requests — nothing has enough labels.");
    return 1;
}

Console.WriteLine($"requests : {requests.Count}");

// The page-share table is read off reader pages, so like the taste vectors and EASE it carries the
// shelves it was built from. A table holding a graded reader's page is refused, not graded.
if ((appParity || lossReport || normAuditEnabled) && variants.Any(v => v.Lanes > 0))
{
    Console.WriteLine("error: --app-parity, --loss-report and --norm-audit use the engine's compact pool and cannot be combined with legacy harness `lanes=` overrides (use `lanes2=` instead).");
    return 2;
}

if (mode == "library" && panelPath is null)
{
    var graded = requests.Select(r => r.User).ToHashSet();
    foreach (var path in variants
                 .Where(v => v.Recommender.CommonWeight > 0)
                 .Select(v => v.CommonPath ?? commonPathOverride)
                 .OfType<string>()
                 .Distinct(StringComparer.OrdinalIgnoreCase))
    {
        if (CommonTableLeak(
                path, graded,
                activeReserveParsed is not null && !allowLegacyUnreservedArtifacts ? activeReserveSpec : null,
                excludedFolds, foldCount) is not { } problem)
        {
            continue;
        }

        if (commonUnchecked)
        {
            Console.WriteLine($"note     : --common-unchecked: {problem}");
            continue;
        }

        Console.WriteLine($"error: {problem}");
        Console.WriteLine("       Build it from readers outside the graded set (eval-overlap.py table --skip on a dump that");
        Console.WriteLine("       records its readers, or pages from another fold), or pass --common-unchecked for a");
        Console.WriteLine("       deliberate research run.");
        return 2;
    }
}

if (requestsJsonlPath is not null && variants.Any(v => v.ScoreWeights))
{
    Console.Error.WriteLine(
        "error: score-weighted seeds (seedweights=score) are forbidden with --requests-jsonl because snapshot ratings can postdate the temporal cutoff.");
    return 2;
}

foreach (var v in variants.Where(v => v.DateWeights is { ReleaseAge: false } || (v.DateWeights is not null && requestsJsonlPath is not null)))
{
    if (requestsJsonlPath is null || requests.Any(r => r.SeedDates is null))
    {
        Console.Error.WriteLine(
            $"error: '{v.Name}' asks for seedweights=dates, which needs --requests-jsonl from `eval-temporal.py prepare` with seed_dates.");
        return 2;
    }
}

string? requestsJsonlSha256 = requestsJsonlPath is not null
    ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(requestsJsonlPath))).ToLowerInvariant()
    : null;

string? cachedIndexIdDigest = null;
string? cachedIndexMetaDigest = null;
string? cachedDumpSeriesDigest = null;
var requestDigest = RequestDigest.Of(
    requests, mode, labelKind, shelfStatus, split, foldCount == 0 ? "all" : $"{foldIndex}/{foldCount}",
    buildPages ? 0 : holdout, panelPath, activeReserveSpec, appParity, limit, pageSize);
var next = nextRead || (appParity && requestsJsonlPath is null) ? LoadNextData() : null;
Console.WriteLine();

Directory.CreateDirectory(Path.Combine(artifactsDir, "eval"));

var rows = new List<ResultRow>();
List<long>? popularOrder = null;
List<long>? recencyOrder = null;
Dictionary<long, DateOnly>? publishDates = null;
Dictionary<DateOnly, HashSet<long>> futureCensorCache = [];

static bool TryParseEffectivePublishDate(string? raw, int? year, out DateOnly parsed)
{
    if (!string.IsNullOrWhiteSpace(raw))
    {
        var s = raw.Trim();
        if (s.Length >= 10 && s[4] == '-' && s[7] == '-'
            && DateOnly.TryParseExact(s.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d10)
            && d10.Year is >= 1900 and <= 2100)
        {
            parsed = d10;
            return true;
        }

        if (s.Length == 7 && s[4] == '-'
            && int.TryParse(s.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y7)
            && int.TryParse(s.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m7)
            && y7 is >= 1900 and <= 2100 && m7 is >= 1 and <= 12)
        {
            parsed = new DateOnly(y7, m7, 1);
            return true;
        }

        if (s.Length == 4
            && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var y4)
            && y4 is >= 1900 and <= 2100)
        {
            parsed = new DateOnly(y4, 1, 1);
            return true;
        }
    }

    if (year is >= 1900 and <= 2100)
    {
        parsed = new DateOnly(year.Value, 1, 1);
        return true;
    }

    parsed = default;
    return false;
}

Dictionary<long, DateOnly> LoadPublishDates()
{
    if (publishDates is not null)
    {
        return publishDates;
    }

    publishDates = new Dictionary<long, DateOnly>(index.Count);
    using var conn = new SqliteConnection($"Data Source={dumpPath};Mode=ReadOnly;Pooling=False");
    conn.Open();
    var hasPubStart = false;
    using (var colCmd = conn.CreateCommand())
    {
        colCmd.CommandText = "PRAGMA table_info(series)";
        using var colReader = colCmd.ExecuteReader();
        while (colReader.Read())
        {
            if (colReader.GetString(1).Equals("published_start_date", StringComparison.OrdinalIgnoreCase))
            {
                hasPubStart = true;
                break;
            }
        }
    }

    if (!hasPubStart && requestsJsonlPath is not null)
    {
        throw new InvalidOperationException(
            $"dump {dumpPath} is missing required column series.published_start_date for temporal evaluation.");
    }

    using var cmd = conn.CreateCommand();
    cmd.CommandText = hasPubStart
        ? "SELECT id, published_start_date, year FROM series WHERE state = 'active' AND type != 'novel'"
        : "SELECT id, NULL, year FROM series WHERE state = 'active' AND type != 'novel'";
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
        var id = reader.GetInt64(0);
        if (!index.TryGetRow(id, out _))
        {
            continue;
        }

        var raw = reader.IsDBNull(1) ? null : reader.GetString(1);
        int? year = reader.IsDBNull(2) ? null : reader.GetInt32(2);
        if (TryParseEffectivePublishDate(raw, year, out var parsed))
        {
            publishDates[id] = parsed;
        }
    }

    return publishDates;
}

string IndexIdDigest()
{
    if (cachedIndexIdDigest is not null)
    {
        return cachedIndexIdDigest;
    }

    var ids = Enumerable.Range(0, index.Count).Select(index.IdAt).Order().ToArray();
    var sb = new StringBuilder(ids.Length * 8);
    foreach (var id in ids)
    {
        sb.Append(id).Append('\n');
    }

    cachedIndexIdDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    return cachedIndexIdDigest;
}

string IndexMetaDigest()
{
    if (cachedIndexMetaDigest is not null)
    {
        return cachedIndexMetaDigest;
    }

    var ordered = Enumerable.Range(0, index.Count)
        .Select(row => (Id: index.IdAt(row), Row: row))
        .OrderBy(x => x.Id)
        .ToArray();
    var sb = new StringBuilder(ordered.Length * 32);
    foreach (var (id, row) in ordered)
    {
        sb.Append(id).Append('\t')
            .Append(index.FranchiseAt(row)).Append('\t')
            .Append(index.TypeAt(row)).Append('\t')
            .AppendJoin(',', index.AuthorsAt(row).ToArray()).Append('\t')
            .AppendJoin(',', index.ArtistsAt(row).ToArray()).Append('\t')
            .Append(index.PopularityAt(row)).Append('\n');
    }

    cachedIndexMetaDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    return cachedIndexMetaDigest;
}

string DumpSeriesDigest()
{
    if (cachedDumpSeriesDigest is not null)
    {
        return cachedDumpSeriesDigest;
    }

    var dates = LoadPublishDates();
    var sb = new StringBuilder(dates.Count * 18);
    foreach (var kv in dates.OrderBy(k => k.Key))
    {
        sb.Append(kv.Key).Append('\t').Append(kv.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
    }

    cachedDumpSeriesDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    return cachedDumpSeriesDigest;
}

HashSet<long>? FutureCensorSet(DateOnly? maxPublishDate)
{
    if (maxPublishDate is not { } ceiling)
    {
        return null;
    }

    if (futureCensorCache.TryGetValue(ceiling, out var cached))
    {
        return cached;
    }

    var dates = LoadPublishDates();
    var set = new HashSet<long>();
    foreach (var (id, pubDate) in dates)
    {
        if (pubDate > ceiling)
        {
            set.Add(id);
        }
    }

    futureCensorCache[ceiling] = set;
    return set;
}
// Every (shelf, top pick) of a --shelf-judged --next run, with the pick's three nearest shelf
// series, for distribution/judge-shelf.py.
var shelfWantQueue = new SortedDictionary<(long Shelf, long Candidate), List<long>>();
if (panelPath is not null)
{
    var judgements = Judgements.Load(Path.Combine(artifactsDir, "judgements.db"), rubric, ref judge);
    Console.WriteLine(judgements.Count == 0
        ? "judge    : no judgements stored yet. This run only builds the judging queue."
        : $"judge    : {judge}, rubric {rubric}, {judgements.Count} judged pairs");
    Console.WriteLine();

    var judgedRows = new List<JudgedRow>();
    var queue = new SortedSet<(long Seed, long Candidate)>();
    foreach (var variant in variants)
    {
        judgedRows.Add(await ScoreJudged(variant, judgements, queue));
    }

    ReportJudged(judgedRows, queue);
    return 0;
}

var reserveRunId = reserveMode ? Guid.NewGuid().ToString("N") : null;
var reserveCompleted = false;
string? reserveError = null;
if (reserveMode)
{
    AppendReserveLookLog(reserveRunId!, "start", null);
}

try
{
    if (shelfJudged)
    {
        var judgements = Judgements.Load(Path.Combine(artifactsDir, "judgements.db"), rubric, ref judge);
        Console.WriteLine($"judge    : {judge ?? "none yet"}, rubric {rubric}, {judgements.Count} judged pairs");
        Console.WriteLine();
        var shelfRows = new List<ShelfRow>();
        var shelfQueue = new SortedSet<(long Seed, long Candidate)>();
        foreach (var variant in variants)
        {
            shelfRows.Add(await ScoreShelf(variant, judgements, shelfQueue));
        }

        ReportShelf(shelfRows, shelfQueue);
        reserveCompleted = true;
        return 0;
    }

    foreach (var variant in variants)
    {
        rows.Add(await Score(variant));
    }

    Report();
    reserveCompleted = true;
    return 0;
}
catch (Exception ex)
{
    reserveError = $"{ex.GetType().Name}: {ex.Message}";
    throw;
}
finally
{
    if (reserveMode)
    {
        AppendReserveLookLog(reserveRunId!, reserveCompleted ? "complete" : "aborted", reserveError);
    }
}

void AppendReserveLookLog(string runId, string phase, string? error)
{
    static System.Text.Json.Nodes.JsonObject ArtifactFingerprint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new System.Text.Json.Nodes.JsonObject { ["present"] = false };
        }

        var fi = new FileInfo(path);
        var folds = ReadTrainingFolds(path);
        return new System.Text.Json.Nodes.JsonObject
        {
            ["present"] = true,
            ["path"] = Path.GetFullPath(path),
            ["reserveSpec"] = ReadReserveSpec(path),
            ["trainingFold"] = folds is { Count: > 0 } ? string.Join(',', folds.Order()) : "all",
            ["sizeBytes"] = fi.Length,
            ["lastWriteUtc"] = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
        };
    }

    var logPath = Path.Combine(artifactsDir, "eval", "reserve-looks.jsonl");
    var entry = new System.Text.Json.Nodes.JsonObject
    {
        ["runId"] = runId,
        ["phase"] = phase,
        ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        ["reserveSpec"] = reserveSpec,
        ["mode"] = mode,
        ["shelfJudged"] = shelfJudged,
        ["shelfStatus"] = shelfStatus,
        ["requests"] = requests.Count,
        ["appParity"] = appParity,
        ["requestDigest"] = requestDigest.Digest,
        ["variants"] = new System.Text.Json.Nodes.JsonArray(variants.Select(v => (System.Text.Json.Nodes.JsonNode?)v.Name).ToArray()),
        ["variantSpecs"] = new System.Text.Json.Nodes.JsonArray(variantArgs.Select(a => (System.Text.Json.Nodes.JsonNode?)a).ToArray()),
        ["artifacts"] = new System.Text.Json.Nodes.JsonObject
        {
            ["taste"] = ArtifactFingerprint(tastePath),
            ["feel"] = ArtifactFingerprint(feelPath),
            ["coread"] = ArtifactFingerprint(coReadPath),
            ["ease"] = ArtifactFingerprint(easePathOverride ?? Path.Combine(configDir, "ease-table.db")),
            ["common"] = ArtifactFingerprint(commonPathOverride),
            ["variantEase"] = new System.Text.Json.Nodes.JsonArray(
                variants.Select(v => v.EasePath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => (System.Text.Json.Nodes.JsonNode?)ArtifactFingerprint(p)).ToArray()),
            ["variantCommon"] = new System.Text.Json.Nodes.JsonArray(
                variants.Select(v => v.CommonPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => (System.Text.Json.Nodes.JsonNode?)ArtifactFingerprint(p)).ToArray()),
            ["variantRanker"] = new System.Text.Json.Nodes.JsonArray(
                variants.Select(v => v.RankerPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => (System.Text.Json.Nodes.JsonNode?)ArtifactFingerprint(p)).ToArray()),
        },
    };
    if (error is not null)
    {
        entry["error"] = error;
    }

    File.AppendAllText(logPath, entry.ToJsonString() + "\n");
    Console.WriteLine($"reserve  : logged look ({phase}, run {runId[..8]}) to {logPath}");
}

// -------------------------------------------------------------------------------------------------
// Request construction
// -------------------------------------------------------------------------------------------------

/// <summary>
/// One request per seed (or per <c>--per-request</c> seeds), graded against those seeds' neighbours
/// in the label graph. This is the shape the "More like this" rail and a seeded Discover receive.
/// </summary>
List<Request> BuildPairRequests()
{
    var labels = new Dictionary<long, List<(long Id, double Gain)>>();
    using (var conn = new SqliteConnection($"Data Source={labelPath};Mode=ReadOnly;Pooling=False"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        // The vote graph's two providers are on different scales and RecoGraphCache rescales them;
        // as a GAIN their sum is fine, because nDCG normalizes by the ideal ordering of these very
        // numbers and a monotone relabelling of one provider cannot reorder the other.
        // MangaUpdates' two lists are different units and live in different columns: a category
        // weight sits near 18,000 and a human submitter count near 4, so summing them would make
        // the human list arithmetically invisible - the same mistake RecoGraphCache's per-provider
        // rescaling exists to avoid. Each is graded on its own.
        cmd.CommandText = labelKind switch
        {
            "reco" => "SELECT a_id, b_id, anilist_votes + mal_votes FROM pair",
            "mu" => "SELECT a_id, b_id, category_weight FROM pair WHERE category_weight > 0",
            "mu-human" => "SELECT a_id, b_id, human_weight FROM pair WHERE human_weight > 0",
            _ => "SELECT a_id, b_id, strength FROM pair",
        };
        cmd.CommandTimeout = 600;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var a = reader.GetInt64(0);
            var b = reader.GetInt64(1);
            var gain = reader.GetDouble(2);
            if (gain <= 0)
            {
                continue;
            }

            // The artifact stores each pair once in a canonical order; both directions are labels.
            Add(a, b);
            Add(b, a);

            void Add(long from, long to)
            {
                // A candidate the index does not carry can never be returned, so counting it as a
                // miss measures index coverage rather than ranking. Dropped, not scored.
                if (!index.TryGetRow(to, out _))
                {
                    return;
                }

                if (!labels.TryGetValue(from, out var list))
                {
                    labels[from] = list = [];
                }

                list.Add((to, gain));
            }
        }
    }

    var labelled = labels
        .Where(kv => kv.Value.Count >= minLabels && index.TryGetRow(kv.Key, out _))
        .Select(kv => kv.Key)
        .Order()
        .ToList();
    var eligible = labelled.Where(InSplit).ToList();
    Console.WriteLine(
        $"labels   : {labelKind}, {labelled.Count} seeds with >= {minLabels} in-index neighbours" +
        (split == "all" ? string.Empty : $", {eligible.Count} in the {split} split"));

    var shuffled = eligible.OrderBy(_ => rng.Next()).ToList();
    var built = new List<Request>();
    for (var i = 0; i + seedsPerRequest <= shuffled.Count && built.Count < requestCount; i += seedsPerRequest)
    {
        var seeds = shuffled.GetRange(i, seedsPerRequest);
        var positives = new Dictionary<long, double>();
        foreach (var seed in seeds)
        {
            foreach (var (id, gain) in labels[seed])
            {
                if (seeds.Contains(id))
                {
                    continue;
                }

                // A candidate several seeds vouch for keeps its strongest endorsement rather than a
                // sum: summing would make "one seed loves it" and "three seeds mildly like it"
                // indistinguishable, and only the second is evidence the fusion is working.
                positives[id] = Math.Max(positives.GetValueOrDefault(id), gain);
            }
        }

        if (positives.Count > 0)
        {
            built.Add(new Request(seeds, null, positives));
        }
    }

    return built;
}

/// <summary>
/// Whether a seed (pair modes) or a reader (library) belongs to the split this run may use. The
/// confirmation bucket is one of five by the same stable hash the reader folds use, so it is the
/// same set on every machine and in every run.
/// </summary>
bool InSplit(long id) => split switch
{
    "reserve" => reserveParsed is { } r && UserReserve.IsReserved(id, r.Salt, r.Bps),
    "confirm" => (excludeReserveParsed is not { } er || !UserReserve.IsReserved(id, er.Salt, er.Bps)) && UserFold.Of(id, 5) == 4,
    "dev" => (excludeReserveParsed is not { } er || !UserReserve.IsReserved(id, er.Salt, er.Bps)) && UserFold.Of(id, 5) != 4,
    _ => excludeReserveParsed is not { } er || !UserReserve.IsReserved(id, er.Salt, er.Bps),
};

/// <summary>
/// One request per panel seed. No positives: a panel request is graded against stored judgements
/// of what the variants actually returned, not against a label graph.
/// </summary>
List<Request> BuildPanelRequests()
{
    var lines = File.ReadAllLines(panelPath!);
    var header = lines[0].Split('	');
    var idColumn = Array.IndexOf(header, "id");
    var setColumn = Array.IndexOf(header, "set");
    if (idColumn < 0 || setColumn < 0)
    {
        throw new InvalidOperationException("The panel file needs 'id' and 'set' columns in its header row.");
    }

    var built = new List<Request>();
    var missing = 0;
    foreach (var line in lines.Skip(1))
    {
        var cells = line.Split('	');
        if (cells.Length <= Math.Max(idColumn, setColumn)
            || (panelSet != "all" && cells[setColumn] != panelSet))
        {
            continue;
        }

        var id = long.Parse(cells[idColumn], CultureInfo.InvariantCulture);
        if (!index.TryGetRow(id, out _))
        {
            missing++;
            continue;
        }

        built.Add(new Request([id], null, []));
    }

    Console.WriteLine(
        $"panel    : {built.Count} seeds" + (missing > 0 ? $", {missing} not in this index and skipped" : string.Empty));
    return built;
}

string ShelfStatusList() => string.Join(",", shelfStatus.Split(',').Select(s => $"'{s}'"));

/// <summary>
/// One request per real reading list: seed from most of it, ask for the rest back. The only mode
/// whose n is a population rather than one install, and the only one that measures the whole-library
/// Recommendations tab as a user experiences it.
/// </summary>
List<Request> BuildLibraryRequests()
{
    var mapClock = Stopwatch.StartNew();
    var crossRef = CrossReference(dumpPath);
    Console.WriteLine(
        $"cross-ref: {crossRef.Count} AniList ids map to MangaBaka series ({mapClock.Elapsed.TotalSeconds:F0}s)");

    var byUser = new Dictionary<int, List<(long Id, int Score)>>();
    using (var conn = new SqliteConnection($"Data Source={workPath};Mode=ReadOnly;Pooling=False"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        // COMPLETED only, exactly the status the co-read matrix is built from: a PLANNING entry is
        // an intention, and asking the recommender to predict one measures something else.
        cmd.CommandText = $"SELECT user_id, media_id, score FROM user_entry WHERE status IN ({ShelfStatusList()})";
        cmd.CommandTimeout = 600;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!crossRef.TryGetValue(reader.GetInt64(1), out var mangaBakaId))
            {
                continue;
            }

            // Same rule as the pair modes: a series the index cannot return is not a fair label,
            // and as a seed it contributes no vector either.
            if (!index.TryGetRow(mangaBakaId, out _))
            {
                continue;
            }

            var user = (int)reader.GetInt64(0);
            if (foldCount > 0 && UserFold.Of(user, foldCount) != foldIndex)
            {
                continue;
            }

            if (!byUser.TryGetValue(user, out var list))
            {
                byUser[user] = list = [];
            }

            list.Add((mangaBakaId, reader.GetInt32(2)));
        }
    }

    var listed = byUser.Where(kv => kv.Value.Count >= minLibrary).ToList();
    var usable = listed.Where(kv => InSplit(kv.Key)).ToList();
    Console.WriteLine(
        $"libraries: {listed.Count} of {byUser.Count} reading lists have >= {minLibrary} in-index {shelfStatus.ToLowerInvariant()} titles" +
        (split == "all" ? string.Empty : $", {usable.Count} in the {split} split"));

    var built = new List<Request>();
    var unscored = 0;
    var unusable = 0;
    foreach (var (readerId, entries) in usable.OrderBy(_ => rng.Next()))
    {
        if (built.Count >= requestCount)
        {
            break;
        }

        // Deduplicated and shuffled before the split, so the held-out slice is a random sample of
        // the list rather than whatever order SQLite returned it in.
        var shuffled = entries
            .GroupBy(e => e.Id)
            .Select(g => (Id: g.Key, Score: g.Max(e => e.Score)))
            .OrderBy(_ => rng.Next())
            .ToList();

        // A page for the page-share table is the page an install shows, so it holds nothing out and
        // excludes the whole shelf; a held-out title would otherwise land on its own reader's page.
        var heldOut = buildPages ? 0 : Math.Max(1, (int)Math.Round(shuffled.Count * holdout));
        if (shuffled.Count - heldOut < 2)
        {
            continue;
        }

        // Capped, because a 4,000-title list costs one dot product per catalogue row per seed query
        // and buys nothing a 300-title one does not: MaxSeedQueries stops at 8 either way.
        var seedEntries = shuffled.Skip(heldOut).Take(maxLibrary).ToList();
        var heldOutEntries = shuffled.Take(heldOut).ToList();

        // A reader's own zero is where most of the variance is (see the reader-cohort phase), so a
        // dislike here is relative to their own mean rather than to an absolute score. 15 points on
        // AniList's POINT_100 scale is the 1.5 the plan asks for on a /10 one.
        var scoredEntries = shuffled.Where(e => e.Score > 0).ToList();
        var readerMean = scoredEntries.Count >= MinScoredForMean
            ? scoredEntries.Average(e => e.Score)
            : double.NaN;
        var threshold = readerMean - 15.0;
        bool Disliked((long Id, int Score) e) =>
            negatives && !double.IsNaN(readerMean) && e.Score > 0 && e.Score <= threshold;

        if (negatives && double.IsNaN(readerMean))
        {
            unscored++;
            continue;
        }

        var positives = heldOutEntries.Where(e => !Disliked(e)).ToDictionary(e => e.Id, _ => 1.0);
        var heldOutNegatives = heldOutEntries.Where(Disliked).Select(e => e.Id).ToList();
        if (negatives && (positives.Count == 0 || heldOutNegatives.Count == 0))
        {
            // Every graded reader has to carry both halves, or the two columns would be averaged
            // over different populations and the table would compare them anyway.
            unusable++;
            continue;
        }

        var seeds = seedEntries.Where(e => !Disliked(e)).ToList();
        var avoid = seedEntries.Where(Disliked)
            .ToDictionary(e => e.Id, e => AvoidStrength(readerMean - e.Score));
        var scores = seeds
            .Where(e => e.Score > 0)
            .ToDictionary(e => e.Id, e => e.Score / 50.0); // POINT_100, mirroring rating/5.0 locally

        built.Add(new Request(
            seeds.Select(e => e.Id).ToList(),
            scores.Count > 0 ? scores : null,
            positives,
            avoid.Count > 0 ? avoid : null,
            heldOutNegatives,
            readerId)
        {
            Shelf = shuffled.Select(e => e.Id).ToList(),
        });
    }

    if (dumpPicks is not null)
    {
        AttachOtherStatuses(built, crossRef);
    }

    if (negatives)
    {
        Console.WriteLine(
            $"negatives: {built.Count} readers graded, {unscored} skipped for fewer than "
            + $"{MinScoredForMean} scored entries, {unusable} for holding out only one of the two halves");
        Console.WriteLine(
            $"           mean avoided seeds {built.Average(r => r.Avoid?.Count ?? 0):F1}, "
            + $"mean held-out negatives {built.Average(r => r.Negatives!.Count):F1}");
    }

    return built;
}

List<Request> BuildJsonlRequests()
{
    if (mode != "library")
    {
        throw new InvalidOperationException("--requests-jsonl is only supported in `library` mode.");
    }

    var built = new List<Request>();
    var lineNo = 0;
    foreach (var rawLine in File.ReadLines(requestsJsonlPath!))
    {
        lineNo++;
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            continue;
        }

        using var doc = JsonDocument.Parse(rawLine);
        var root = doc.RootElement;
        var user = root.GetProperty("user").GetInt32();
        if (activeReserveParsed is { } res)
        {
            var isRes = UserReserve.IsReserved(user, res.Salt, res.Bps);
            if (reserveMode && !isRes)
            {
                throw new InvalidOperationException(
                    $"requests-jsonl line {lineNo}: user {user} is not in reserve '{activeReserveSpec}'.");
            }

            if (!reserveMode && isRes)
            {
                throw new InvalidOperationException(
                    $"requests-jsonl line {lineNo}: user {user} belongs to excluded reserve '{activeReserveSpec}'.");
            }
        }

        if (foldCount > 0 && UserFold.Of(user, foldCount) != foldIndex)
        {
            throw new InvalidOperationException(
                $"requests-jsonl line {lineNo}: user {user} is not in fold {foldIndex}/{foldCount}.");
        }

        var seeds = new List<long>();
        foreach (var el in root.GetProperty("seeds").EnumerateArray())
        {
            var id = el.GetInt64();
            if (!index.TryGetRow(id, out _))
            {
                throw new InvalidOperationException(
                    $"requests-jsonl line {lineNo}: seed {id} is not present in the loaded vector index.");
            }

            seeds.Add(id);
        }

        if (seeds.Count == 0)
        {
            throw new InvalidOperationException(
                $"requests-jsonl line {lineNo}: user {user} has an empty seed list.");
        }

        Dictionary<long, double>? scores = null;
        if (root.TryGetProperty("scores", out var scoresEl) && scoresEl.ValueKind == JsonValueKind.Object)
        {
            scores = new Dictionary<long, double>();
            foreach (var prop in scoresEl.EnumerateObject())
            {
                if (long.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid)
                    && index.TryGetRow(sid, out _))
                {
                    scores[sid] = prop.Value.GetDouble();
                }
            }

            if (scores.Count == 0)
            {
                scores = null;
            }
        }

        // Last read date of each seed before the reader's cutoff, and the cutoff itself. Only
        // `seedweights=dates` reads them, and a date at or past the cutoff is future evidence.
        Dictionary<long, DateOnly>? seedDates = null;
        DateOnly? cutoffDate = null;
        if (root.TryGetProperty("seed_dates", out var datesEl))
        {
            if (!root.TryGetProperty("cutoff", out var cutEl)
                || !DateOnly.TryParseExact(cutEl.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var cut))
            {
                throw new InvalidOperationException($"requests-jsonl line {lineNo}: seed_dates needs an ISO cutoff.");
            }

            cutoffDate = cut;
            seedDates = [];
            foreach (var prop in datesEl.EnumerateObject())
            {
                if (!DateOnly.TryParseExact(prop.Value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var read)
                    || read >= cut)
                {
                    throw new InvalidOperationException(
                        $"requests-jsonl line {lineNo}: seed date for {prop.Name} is invalid or not before the cutoff.");
                }

                seedDates[long.Parse(prop.Name, CultureInfo.InvariantCulture)] = read;
            }

            if (seeds.Any(id => !seedDates.ContainsKey(id) && !IdSet("unread").Contains(id)))
            {
                throw new InvalidOperationException($"requests-jsonl line {lineNo}: a seed has no entry in seed_dates.");
            }
        }

        HashSet<long> IdSet(string name) => root.TryGetProperty(name, out var ids)
            ? ids.EnumerateArray().Select(e => e.GetInt64()).ToHashSet()
            : [];

        IReadOnlyList<string>? Names(string name) => root.TryGetProperty(name, out var names)
            ? names.EnumerateArray().Select(e => e.GetString()!).ToList()
            : null;

        Dictionary<long, DateTime> DayMap(string name) => root.TryGetProperty(name, out var days)
            ? days.EnumerateObject().ToDictionary(
                p => long.Parse(p.Name, CultureInfo.InvariantCulture),
                p => DateTime.ParseExact(p.Value.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture))
            : [];

        var positives = new Dictionary<long, double>();
        if (root.TryGetProperty("positives", out var posEl) && posEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in posEl.EnumerateArray())
            {
                var id = el.GetInt64();
                if (index.TryGetRow(id, out _))
                {
                    positives[id] = 1.0;
                }
            }
        }

        var explicitExclude = new HashSet<long>(seeds);
        if (root.TryGetProperty("exclude", out var excEl) && excEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in excEl.EnumerateArray())
            {
                var id = el.GetInt64();
                explicitExclude.Add(id);
            }
        }

        if (!root.TryGetProperty("max_publish_date", out var maxDateEl)
            || maxDateEl.ValueKind != JsonValueKind.String
            || maxDateEl.GetString() is not { } maxDateRaw
            || !DateOnly.TryParseExact(maxDateRaw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var maxPublishDate)
            || maxPublishDate.Year is < 1900 or > 2100)
        {
            throw new InvalidOperationException(
                $"requests-jsonl line {lineNo}: missing or invalid ISO YYYY-MM-DD max_publish_date.");
        }

        built.Add(new Request(seeds, scores, positives, null, null, user)
        {
            Shelf = explicitExclude.ToList(),
            ExplicitExclude = explicitExclude,
            Candidates = root.TryGetProperty("candidates", out var candEl) && candEl.ValueKind == JsonValueKind.Array
                ? candEl.EnumerateArray().Select(el => el.GetInt64()).ToHashSet()
                : null,
            MaxPublishDate = maxPublishDate,
            SeedDates = seedDates,
            Unread = IdSet("unread"),
            UnreadAdded = DayMap("unread_added"),
            Ratings = root.TryGetProperty("ratings", out var ratedEl)
                ? ratedEl.EnumerateObject().ToDictionary(p => long.Parse(p.Name, CultureInfo.InvariantCulture), p => p.Value.GetDouble())
                : [],
            Tracker = IdSet("tracker"),
            Undated = IdSet("undated"),
            EarlyDrops = IdSet("early_drops"),
            Drops = IdSet("drops"),
            Rereads = IdSet("rereads"),
            LowScores = root.TryGetProperty("low_scores", out var lowEl)
                ? lowEl.EnumerateObject().ToDictionary(p => long.Parse(p.Name, CultureInfo.InvariantCulture), p => p.Value.GetDouble())
                : [],
            Cutoff = cutoffDate,
            FilterTag = root.TryGetProperty("filter_tag", out var tagEl) ? tagEl.GetString() : null,
            FilterTypes = Names("filter_types"),
            FilterGenres = Names("filter_genres"),
            FilterStatuses = Names("filter_statuses"),
            FilterYearMin = root.TryGetProperty("filter_year_min", out var yearEl) ? yearEl.GetInt32() : null,
            PoolDepth = root.TryGetProperty("pool_depth", out var depthEl) && depthEl.ValueKind == JsonValueKind.Number ? depthEl.GetInt32() : null,
            Seeded = root.TryGetProperty("seeded", out var seededEl) && seededEl.ValueKind == JsonValueKind.True,
        });
    }

    if (shelfJudged && built.Any(r => r.Candidates is not null))
    {
        throw new InvalidOperationException("--shelf-judged does not read a request's candidates list.");
    }

    var distinctCutoffs = built.Select(r => r.MaxPublishDate).Where(d => d is not null).Distinct().Count();
    Console.WriteLine($"jsonl    : {built.Count} temporal requests from {requestsJsonlPath} ({distinctCutoffs} distinct publish-date cutoffs)");
    return built;
}
/// <summary>
/// What else each graded reader's list holds: statuses outside the shelf kind, plan-to-read and
/// dropped. None of it is a seed or a label. It goes into the pick dump so a page can be read for
/// how much of it the reader demonstrably already knew.
/// </summary>
void AttachOtherStatuses(List<Request> built, Dictionary<long, long> crossRef)
{
    using var conn = new SqliteConnection($"Data Source={workPath};Mode=ReadOnly;Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText =
        $"SELECT media_id, status FROM user_entry WHERE user_id = $user AND status NOT IN ({ShelfStatusList()})";
    var userParameter = cmd.Parameters.Add("$user", SqliteType.Integer);
    foreach (var request in built)
    {
        var listed = new Dictionary<long, char>();
        userParameter.Value = request.User;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (crossRef.TryGetValue(reader.GetInt64(0), out var id))
            {
                listed[id] = reader.GetString(1) switch
                {
                    "CURRENT" or "REPEATING" => 'C',
                    "COMPLETED" => 'F',
                    "PLANNING" => 'P',
                    "DROPPED" => 'D',
                    _ => 'H',
                };
            }
        }

        request.Listed = listed;
    }
}

// -------------------------------------------------------------------------------------------------
// Scoring
// -------------------------------------------------------------------------------------------------

// The seed weights a request carries: none, the reader's own scores, or a rule on its dated reads.
IReadOnlyDictionary<long, double>? SeedWeightsOf(Variant variant, Request request)
{
    if (variant.DateWeights is not { } dating)
    {
        return variant.ScoreWeights ? request.Scores : null;
    }

    // A reader without dates is a shelf of undated reads, so a page-share table can be built from pages with the release rule.
    var undatedShelf = request.SeedDates is null && dating.ReleaseAge;
    var cutoff = undatedShelf ? DateOnly.FromDateTime(DateTime.UtcNow) : request.Cutoff!.Value;
    var weights = dating.Weigh(
        request.User, undatedShelf ? request.Seeds.ToDictionary(id => id, _ => cutoff) : request.SeedDates!, cutoff, request.Unread, request.Tracker,
        undatedShelf ? request.Seeds.ToHashSet() : request.Undated, request.UnreadAdded, request.Ratings,
        dating.ReleaseAge ? ReleaseYears(request.Seeds) : null);
    foreach (var id in request.Rereads.Where(weights.ContainsKey))
    {
        weights[id] *= dating.RereadBoost;
    }

    return weights;
}

Dictionary<long, int> ReleaseYears(IEnumerable<long> ids)
{
    var years = new Dictionary<long, int>();
    foreach (var id in ids)
    {
        if (index.TryGetRow(id, out var row) && index.YearAt(row) != VectorIndex.Unknown)
        {
            years[id] = index.YearAt(row);
        }
    }

    return years;
}

// The titles a page is built from. Under `apprule` a low rating takes a title out, as in the app.
static IReadOnlyList<long> SeedsOf(Variant variant, Request request) =>
    variant.DateWeights is { AppRule: true } && request.Seeds.Where(id => !SeedDating.RatedLow(request.Ratings, id)).ToList() is { Count: > 0 } kept
        ? kept
        : request.Seeds;

// The titles a page should move away from: low-scored drops at the app's strength, and unscored ones when the variant says so.
static IReadOnlyDictionary<long, double>? AvoidOf(Variant variant, Request request)
{
    var appRule = variant.DateWeights is { AppRule: true };
    if (request.LowScores.Count == 0 && request.EarlyDrops.Count == 0 && request.Drops.Count == 0 && !appRule)
    {
        return request.Avoid;
    }

    var avoid = new Dictionary<long, double>(request.Avoid ?? new Dictionary<long, double>());
    foreach (var (id, score) in request.LowScores)
    {
        avoid[id] = RecommendationFeedbackPolicy.AvoidStrength(Math.Max(1, score / 10.0));
    }

    if (appRule)
    {
        foreach (var id in request.Seeds.Where(id => SeedDating.RatedLow(request.Ratings, id)))
        {
            avoid[id] = RecommendationFeedbackPolicy.AvoidStrength(SeedDating.AppRating(request.Ratings[id]));
        }
    }

    if (variant.DateWeights is { DropAvoid: > 0 } rule)
    {
        foreach (var id in rule.EveryDrop ? request.Drops : request.EarlyDrops)
        {
            avoid[id] = rule.DropAvoid;
        }
    }

    return avoid.Count == 0 ? null : avoid;
}

async Task<ResultRow> Score(Variant variant)
{
    var coGraph = variant.CoGraph && !forbidGraph;
    var coRead = variant.CoRead && !forbidCoRead;
    var tasteTuning = forbidTaste ? variant.Taste with { Weight = 0 } : variant.Taste;
    var easeTuning = forbidTaste ? variant.Ease with { Weight = 0 } : variant.Ease;
    var recoTuning = forbidFeel ? variant.Recommender with { UseFeelVectors = false } : variant.Recommender;
    var activeRankerPath = variant.RankerPath;
    var recommender = RecommenderFor(
        variant.Graph, variant.CoReadTuning, recoTuning, tasteTuning, easeTuning, variant.EasePath,
        variant.CommonPath ?? commonPathOverride, activeRankerPath);
    var demote = await AiredDemotion(variant);
    var fallbacksAtStart = recommender.RankerFallbacks;

    // Only the first variant in a run is dumped. Two pools would interleave under one requestId and
    // the fit would pair candidates that never competed.
    var dumping = dumpFeatures is not null && ReferenceEquals(variant, variants[0])
        ? new StringBuilder("request,label,semantic,genre,tag,author,quality,graph,coread,taste,distinct,avoid,ease,avoidtag,pop\n")
        : null;
    var poolMeta = dumpPool is not null && ReferenceEquals(variant, variants[0])
        ? new System.Text.Json.Nodes.JsonObject
        {
            ["columns"] = PoolDump.Columns,
            ["variant"] = variant.Name,
            ["foldUsers"] = foldCount == 0 ? "all" : $"{foldIndex}/{foldCount}",
            ["requiredExcludedFolds"] = requiredExcludedFolds is not null ? requiredExcludedFoldsSpec : null,
            ["reserveSpec"] = activeReserveSpec,
            ["split"] = split,
            ["shelfStatus"] = shelfStatus,
            ["appParity"] = appParity,
            ["typeVocabulary"] = new System.Text.Json.Nodes.JsonObject(
                index.TypeVocabulary.Select(kv => KeyValuePair.Create<string, System.Text.Json.Nodes.JsonNode?>(kv.Key, kv.Value))),
            ["statusVocabulary"] = new System.Text.Json.Nodes.JsonObject(
                index.StatusVocabulary.Select(kv => KeyValuePair.Create<string, System.Text.Json.Nodes.JsonNode?>(kv.Key, kv.Value))),
            ["artifactFolds"] = new System.Text.Json.Nodes.JsonObject
            {
                ["taste"] = variant.Taste.Weight > 0 ? (ReadTrainingFolds(tastePath) is { Count: > 0 } tf ? string.Join(',', tf.Order()) : "all") : "off",
                ["feel"] = variant.Recommender.UseFeelVectors && !forbidFeel ? (ReadTrainingFolds(feelPath) is { Count: > 0 } ff ? string.Join(',', ff.Order()) : "all") : "off",
                ["ease"] = variant.Ease.Weight > 0 && variant.EasePath is not null ? (ReadTrainingFolds(variant.EasePath) is { Count: > 0 } ef ? string.Join(',', ef.Order()) : "all") : "off",
                ["coread"] = variant.CoRead && !forbidCoRead ? (ReadTrainingFolds(coReadPath) is { Count: > 0 } cf ? string.Join(',', cf.Order()) : "all") : "off",
                ["ranker"] = activeRankerPath is not null ? (ReadTrainingFolds(activeRankerPath) is { Count: > 0 } rf ? string.Join(',', rf.Order()) : "all") : "off",
            },
            ["artifactReserves"] = new System.Text.Json.Nodes.JsonObject
            {
                ["taste"] = variant.Taste.Weight > 0 ? ReadReserveSpec(tastePath) : "off",
                ["feel"] = variant.Recommender.UseFeelVectors && !forbidFeel ? ReadReserveSpec(feelPath) : "off",
                ["ease"] = variant.Ease.Weight > 0 && variant.EasePath is not null ? ReadReserveSpec(variant.EasePath) : "off",
                ["coread"] = variant.CoRead && !forbidCoRead ? ReadReserveSpec(coReadPath) : "off",
                ["ranker"] = activeRankerPath is not null ? ReadReserveSpec(activeRankerPath) : "off",
            },
        }
        : null;
    using var poolDump = dumpPool is not null && ReferenceEquals(variant, variants[0])
        ? new PoolDump(
            dumpPool,
            index,
            variant.Ease.Weight > 0 && variant.EasePath is not null ? ReadEaseSeedIds(variant.EasePath) : null,
            variant.CoRead && !forbidCoRead ? ReadPairGraphNodeIds(coReadPath) : null,
            variant.CoGraph && !forbidGraph ? ReadPairGraphNodeIds(graphPath) : null,
            poolMeta)
        : null;

    // Request position, ranked ids, held-out ids. Position rather than the request key, so a run
    // over more requests keeps the first N rows identical to an N-request run.
    var pickRows = dumpPicks is null ? null : new StringBuilder();

    var reciprocal = new double[requests.Count];
    var r10 = new double[requests.Count];
    var r20 = new double[requests.Count];
    var r40 = new double[requests.Count];
    var ndcg = new double[requests.Count];
    var named = new double[requests.Count];
    var fans = new double[requests.Count];
    var negativeHit = new double[requests.Count];
    var top1k = new double[requests.Count];
    var excess = new double[requests.Count];
    var pickSets = new List<HashSet<long>>(requests.Count);
    var rankedRows = new List<int>();
    var targetRecall = new double[TargetBounds.Length][];
    for (var t = 0; t < targetRecall.Length; t++)
    {
        targetRecall[t] = new double[requests.Count];
    }

    var popularity = new List<double>();
    var feelRows = new List<FeelRow>();
    var hits = 0;
    var clock = Stopwatch.StartNew();
    var nextScorer = next is null ? null : new NextScorer(next, index, requests, limit, pageSize);
    var lossFunnel = lossReport || (appParity && nextRead) ? new LossFunnel(limit, pageSize) : null;
    var normAudit = normAuditEnabled && variant.Baseline is null ? new ChannelNormAudit() : null;
    var evalFilters = filterTypes is { Count: > 0 }
        ? new RecommendationFilters(Types: filterTypes)
        : RecommendationFilters.None;
    long preExcludedTotal = 0;
    long editionRemovedTotal = 0;
    long spreadMovedTotal = 0;
    long shortageCount = 0;

    for (var i = 0; i < requests.Count; i++)
    {
        var request = requests[i];
        var seedWeights = SeedWeightsOf(variant, request);
        var seedIds = SeedsOf(variant, request);
        var pageFilters = evalFilters with
        {
            Tags = request.FilterTag is { } tag ? [tag] : null,
            Types = request.FilterTypes ?? evalFilters.Types,
            Genres = request.FilterGenres,
            Statuses = request.FilterStatuses,
            YearMin = request.FilterYearMin,
        };
        var lanes = variant.Lanes <= 0 && !request.Seeded;

        IReadOnlyCollection<long> ownedExcludeIds;
        if (request.ExplicitExclude is not null)
        {
            ownedExcludeIds = request.ExplicitExclude;
            preExcludedTotal += Math.Max(0, ownedExcludeIds.Count - request.Seeds.Count);
        }
        else if (buildPages)
        {
            ownedExcludeIds = request.Shelf ?? request.Seeds;
        }
        else if (appParity && next is not null && next.Lists.TryGetValue(request.User, out var readerLists))
        {
            var exc = new HashSet<long>(request.Seeds);
            foreach (var id in readerLists.Finished)
            {
                if (!request.Positives.ContainsKey(id)) exc.Add(id);
            }

            foreach (var id in readerLists.Reading)
            {
                if (!request.Positives.ContainsKey(id)) exc.Add(id);
            }

            foreach (var id in readerLists.Paused)
            {
                if (!request.Positives.ContainsKey(id)) exc.Add(id);
            }

            preExcludedTotal += Math.Max(0, exc.Count - request.Seeds.Count);
            ownedExcludeIds = exc;
        }
        else
        {
            ownedExcludeIds = request.Seeds;
        }

        IReadOnlyCollection<long> excludeIds = ownedExcludeIds;
        if (FutureCensorSet(request.MaxPublishDate) is { Count: > 0 } futureIds)
        {
            var combined = new HashSet<long>(ownedExcludeIds);
            combined.UnionWith(futureIds);
            excludeIds = combined;
        }

        if (request.Candidates is { } allowed)
        {
            var combined = new HashSet<long>(excludeIds);
            combined.UnionWith(Enumerable.Range(0, index.Count).Select(index.IdAt).Where(id => !allowed.Contains(id)));
            excludeIds = combined;
        }

        var features = dumping is null && poolDump is null ? null : new List<EmbeddingMath.CandidateFeatures>();
        IReadOnlyList<MangaBakaRecommendation> picks = [];
        List<long> ids;
        RecommendationFunnelTrace? trace = lossFunnel is not null && variant.Baseline is null
            ? new RecommendationFunnelTrace()
            : null;
        HashSet<long>? removedEditions = null;
        List<long>? preSpreadIds = null;
        var rankedBefore = recommender.RankedRequests;

        if (variant.Baseline is { } baseline)
        {
            ids = BaselinePicks(baseline, request, i, (appParity || request.ExplicitExclude is not null || request.MaxPublishDate is not null) ? excludeIds : null);
        }
        else if (appParity || trace is not null || normAudit is not null)
        {
            var calLimit = appParity ? 200 : limit;
            var poolDepth = appParity ? request.PoolDepth ?? 1000 : limit;
            var compact = (trace is not null || normAudit is not null)
                ? await recommender.GetSimilarPoolWithTraceAsync(
                    seedIds,
                    excludeIds,
                    calLimit,
                    poolDepth,
                    trace,
                    pageFilters,
                    obscurity: variant.Obscurity,
                    seedWeights: seedWeights,
                    avoidWeights: AvoidOf(variant, request),
                    diversity: variant.Diversity,
                    weights: variant.Weights,
                    coGraph: coGraph,
                    coRead: coRead,
                    features: features,
                    demote: demote,
                    common: true,
                    lanes: lanes,
                    stampFranchises: true,
                    normAudit: normAudit,
                    useRanker: activeRankerPath is not null,
                    rankerOnLanes: variant.RankerOnLanes)
                : await recommender.GetSimilarPoolAsync(
                    seedIds,
                    excludeIds,
                    calLimit,
                    poolDepth,
                    pageFilters,
                    obscurity: variant.Obscurity,
                    seedWeights: seedWeights,
                    avoidWeights: AvoidOf(variant, request),
                    diversity: variant.Diversity,
                    weights: variant.Weights,
                    coGraph: coGraph,
                    coRead: coRead,
                    features: features,
                    demote: demote,
                    common: true,
                    lanes: lanes,
                    stampFranchises: true,
                    useRanker: activeRankerPath is not null,
                    rankerOnLanes: variant.RankerOnLanes);

            IReadOnlyList<RankedRecommendationPick> compactPicks = compact.Picks;
            if (appParity && compactPicks.Count > 0)
            {
                var editions = await dumpStore.GetOwnedEditionIdsAsync(
                    ownedExcludeIds, compactPicks.Select(p => p.SeriesId).ToList());
                if (editions.Count > 0)
                {
                    removedEditions = new HashSet<long>(editions);
                    editionRemovedTotal += editions.Count;
                    compactPicks = compactPicks.Where(p => !editions.Contains(p.SeriesId)).ToList();
                }

                preSpreadIds = compactPicks.Take(limit).Select(p => p.SeriesId).ToList();
                compactPicks = SpreadCompact(compactPicks);
                var postSpreadTop = compactPicks.Take(limit).Select(p => p.SeriesId).ToList();
                for (var idx = 0; idx < Math.Min(preSpreadIds.Count, postSpreadTop.Count); idx++)
                {
                    if (preSpreadIds[idx] != postSpreadTop[idx])
                    {
                        spreadMovedTotal++;
                    }
                }
            }

            ids = compactPicks.Take(limit).Select(p => p.SeriesId).ToList();
            if (ids.Count < limit)
            {
                shortageCount++;
            }

            if (poolDump is not null)
            {
                poolDump.WriteCompact(i, request, seedWeights, features!, compactPicks.Take(limit).ToList(), RankOf);
            }

            named[i] = compactPicks.Count == 0
                ? 0
                : (double)compactPicks.Take(limit).Count(p => p.PrimaryFeelSeedId is not null) / Math.Min(limit, compactPicks.Count);
            fans[i] = compactPicks.Count == 0
                ? 0
                : (double)compactPicks.Take(limit).Count(p => p.PrimaryCoReadSeedId is not null && p.PrimaryFeelSeedId is null && !p.AuthorMatch) / Math.Min(limit, compactPicks.Count);
        }
        else
        {
            picks = await recommender.GetSimilarAsync(
                seedIds,
                excludeIds,
                limit,
                pageFilters,
                obscurity: variant.Obscurity,
                seedWeights: seedWeights,
                avoidWeights: AvoidOf(variant, request),
                diversity: variant.Diversity,
                weights: variant.Weights,
                coGraph: coGraph,
                coRead: coRead,
                features: features,
                demote: demote,
                common: true,
                lanes: lanes,
                useRanker: activeRankerPath is not null,
                rankerOnLanes: variant.RankerOnLanes);

            if (variant.Lanes > 0)
            {
                picks = await LanePicks(
                    picks, seedIds, excludeIds as IReadOnlyList<long> ?? excludeIds.ToList(), seedWeights,
                    AvoidOf(variant, request), variant, recommender, coGraph, coRead, demote, pageFilters);
            }

            poolDump?.Write(i, request, seedWeights, features!, picks, RankOf);
            ids = picks.Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture)).ToList();
            named[i] = picks.Count == 0
                ? 0
                : (double)picks.Count(p => p.BecauseOfTitle is not null) / picks.Count;
            fans[i] = picks.Count == 0
                ? 0
                : (double)picks.Count(p => p.CoReadWithTitle is not null && p.BecauseOfTitle is null && !p.AuthorMatch) / picks.Count;
        }

        RequireRanked(variant, recommender, rankedBefore, ids.Count);
        if (recommender.RankedRequests > rankedBefore)
        {
            rankedRows.Add(i);
        }

        if (lossFunnel is not null && trace is not null)
        {
            lossFunnel.Record(request.Positives.Keys, trace, removedEditions, preSpreadIds, ids);
        }

        if (dumping is not null && features is not null)
        {
            foreach (var f in features)
            {
                dumping!.Append(i).Append(',')
                    .Append(request.Positives.ContainsKey(f.Id) ? 1 : 0).Append(',')
                    .Append(Csv(f.Semantic)).Append(',').Append(Csv(f.Genre)).Append(',')
                    .Append(Csv(f.Tag)).Append(',').Append(Csv(f.Author)).Append(',')
                    .Append(Csv(f.Quality)).Append(',').Append(Csv(f.Graph)).Append(',')
                    .Append(Csv(f.CoRead)).Append(',').Append(Csv(f.Taste)).Append(',')
                    .Append(Csv(f.Distinct)).Append(',').Append(Csv(f.Avoid)).Append(',')
                    .Append(Csv(f.Ease)).Append(',').Append(Csv(f.AvoidTag)).Append(',')
                    .Append(Csv(f.Percentile)).Append('\n');
            }
        }

        pickRows?.Append(i).Append(';').Append(string.Join(',', ids)).Append(';')
            .Append(string.Join(',', request.Positives.Keys)).Append(';')
            .Append(string.Join(',', request.Seeds)).Append(';')
            .Append(string.Join(',', (request.Listed ?? []).Select(kv => $"{kv.Key}{kv.Value}"))).Append(';')
            .Append(string.Join(',', request.Shelf ?? request.Seeds)).AppendLine();
        // The column the avoid channel exists to move: what share of the titles this reader
        // actually disliked still made the page. Lower is better, and it is only meaningful read
        // together with nDCG on the positives - dropping everything moves both.
        negativeHit[i] = request.Negatives is { Count: > 0 } wanted
            ? (double)ids.Take(limit).Count(wanted.Contains) / wanted.Count
            : 0;
        r10[i] = RecallAt(ids, request.Positives, 10);
        r20[i] = RecallAt(ids, request.Positives, 20);
        r40[i] = RecallAt(ids, request.Positives, limit);
        ndcg[i] = Ndcg(ids, request.Positives, limit);

        var first = ids.FindIndex(request.Positives.ContainsKey);
        reciprocal[i] = first >= 0 ? 1.0 / (first + 1) : 0;
        if (first >= 0)
        {
            hits++;
        }

        if (MedianPopularity(ids) is { } median)
        {
            popularity.Add(median);
        }

        top1k[i] = ids.Count == 0 ? 0 : (double)ids.Count(id => RankOf(id) is > 0 and <= 1000) / ids.Count;
        excess[i] = top1k[i] - ((double)request.Seeds.Count(id => RankOf(id) is > 0 and <= 1000) / request.Seeds.Count);
        pickSets.Add([.. ids]);

        // Recall split by how famous the LABEL is. A variant that wins only on top-1k targets is
        // returning famous titles; one that wins past rank 20,000 is finding something.
        for (var t = 0; t < TargetBounds.Length; t++)
        {
            var low = t == 0 ? 0 : TargetBounds[t - 1];
            var high = TargetBounds[t];
            var inBand = request.Positives.Keys.Where(id => RankOf(id) is var r && r > low && r <= high).ToHashSet();
            targetRecall[t][i] = inBand.Count == 0
                ? double.NaN
                : (double)ids.Take(limit).Count(inBand.Contains) / Math.Min(limit, inBand.Count);
        }

        if (feelIndex is not null)
        {
            feelRows.Add(feelIndex.Measure(request.Seeds, ids));
        }

        nextScorer?.Measure(i, request, ids);

        if (i % 20 == 0 || i == requests.Count - 1)
        {
            Console.Write($"\r  {variant.Name}: {i + 1}/{requests.Count}, {clock.Elapsed.TotalSeconds:F0}s   ");
        }
    }

    Console.Write("\r".PadRight(72) + "\r");
    nextScorer?.Finish();

    // Named rr-<variant>-<suffix>.csv, not rr-<suffix>-<variant>.csv: eval-compare.py builds its
    // paths as rr-<candidate>-<mode>.csv, so this layout is what lets it read these files
    // unmodified. Headerless for the same reason — it int-parses the first column of every line.
    // That column is the request's identity (RequestKeys), not its position: two files from
    // different splits or panel sets then share no key and eval-compare.py refuses to pair them,
    // where a row index paired request 7 of one seed set with request 7 of another.
    // The suffix carries the label set, not the literal string "reco". It used to be "reco" for
    // every run, so grading the same variant against two label sets silently overwrote the first
    // file and the paired test compared a run against itself.
    // Which per-request metric gets the interval. Reciprocal rank is the default because that is
    // what eval-compare.py was written for, but a change can move recall without moving the rank of
    // the FIRST hit — `maxseedqueries` does exactly that, recovering more of a held-out list while
    // leaving what it finds first alone — and testing only rr would call that no difference.
    var series = csvMetric switch
    {
        "ndcg" => ndcg,
        "r40" => r40,
        "neg" => negativeHit,
        _ => reciprocal,
    };

    var keys = RequestKeys.Of(requests);
    var csv = new StringBuilder();
    for (var i = 0; i < series.Length; i++)
    {
        csv.Append(keys[i]).Append(',').Append(series[i].ToString("R", CultureInfo.InvariantCulture)).Append('\n');
    }

    File.WriteAllText(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-{csvSuffix}.csv"), csv.ToString());

    // One file per next-read column, so eval-compare.py can put an interval on any of them:
    // `eval-compare.py <a> <b> next-wantn`. A request where a column is undefined (no plan list, no
    // label in the band) is left out, and the comparison runs on the requests both variants have.
    var variantRunId = Guid.NewGuid().ToString("N");
    if (nextScorer is not null)
    {
        foreach (var metric in NextScorer.Metrics)
        {
            var column = nextScorer.Columns[metric];
            var text = new StringBuilder();
            for (var i = 0; i < column.Length; i++)
            {
                if (!double.IsNaN(column[i]))
                {
                    text.Append(keys[i]).Append(',').Append(Csv(column[i])).Append('\n');
                }
            }

            File.WriteAllText(
                Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-next-{metric}.csv"), text.ToString());
        }

        // Which ordered request set and run those rows belong to, so eval-decision.py can refuse to
        // pair files or picks from different runs or cutoffs.
        File.WriteAllText(
            Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-next.requests.json"),
            requestDigest.Json(variantRunId));

        // How many of the graded readers' pages each title is on, for reading one real page
        // against the panel: "this pick is on 31% of 500 readers' pages".
        var frequency = new StringBuilder("id\tpages\treaders\n");
        foreach (var (id, pages) in nextScorer.PageFrequency().OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key))
        {
            frequency.Append(id).Append('\t').Append(pages).Append('\t').Append(requests.Count).Append('\n');
        }

        File.WriteAllText(
            Path.Combine(artifactsDir, "eval", $"next-pages-{variant.Name}.tsv"), frequency.ToString());
    }

    // The negative hit rate gets its own file whenever it exists, under the suffix `library-neg`,
    // so one run answers both questions the avoid channel has to pass: the drop has to be real AND
    // nDCG on the positives has to hold. Two runs to read two columns is how a sweep this size
    // stops being affordable.
    if (negatives)
    {
        var negCsv = new StringBuilder();
        for (var i = 0; i < negativeHit.Length; i++)
        {
            negCsv.Append(keys[i]).Append(',')
                .Append(negativeHit[i].ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }

        File.WriteAllText(
            Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-library-neg.csv"), negCsv.ToString());
    }

    if (appParity && variant.Baseline is null)
    {
        Console.WriteLine(
            $"  parity   : {variant.Name}: pre-excl {preExcludedTotal / (double)requests.Count:F1}/req, " +
            $"editions -{editionRemovedTotal / (double)requests.Count:F2}/req, " +
            $"spread-moved {spreadMovedTotal / (double)requests.Count:F2}/req, shortages {shortageCount}/{requests.Count}");
    }

    if (lossFunnel is not null && lossFunnel.TotalTargets > 0)
    {
        var lossPath = Path.Combine(artifactsDir, "eval", $"loss-report-{variant.Name}.json");
        File.WriteAllText(lossPath, lossFunnel.ToJson(variant.Name));
        lossFunnel.PrintSummary(variant.Name);
    }

    if (normAudit is not null)
    {
        var auditPath = normAuditOut ?? Path.Combine(artifactsDir, "eval", $"norm-audit-{variant.Name}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(auditPath))!);
        var auditJson = new System.Text.Json.Nodes.JsonObject
        {
            ["variant"] = variant.Name,
            ["mode"] = mode,
            ["shelfStatus"] = shelfStatus,
            ["split"] = split,
            ["appParity"] = appParity,
            ["requests"] = requests.Count,
            ["filterTypes"] = filterTypes is { Count: > 0 } ? string.Join(",", filterTypes) : "none",
        };
        var channels = new System.Text.Json.Nodes.JsonObject();
        Console.WriteLine($"  norm-audit ({variant.Name}, filter={(filterTypes is { Count: > 0 } ? string.Join(",", filterTypes) : "none")}):");
        foreach (var ch in new[] { normAudit.Ease, normAudit.CoRead, normAudit.Graph })
        {
            var act = Math.Max(1, ch.ActiveRequests);
            var ratios = ch.IneligibleMaxRatios.Order().ToList();
            double Pct(double q) => ratios.Count == 0 ? 1.0 : ratios[Math.Clamp((int)((ratios.Count - 1) * q), 0, ratios.Count - 1)];
            var meanRatio = ratios.Count == 0 ? 1.0 : ratios.Average();
            var rawRatios = ch.RawIneligibleMaxRatios.OrderBy(x => x).ToList();
            double RawPct(double q) => rawRatios.Count == 0 ? 1.0 : rawRatios[Math.Clamp((int)((rawRatios.Count - 1) * q), 0, rawRatios.Count - 1)];
            var rawMeanRatio = rawRatios.Count == 0 ? 1.0 : rawRatios.Average();
            Console.WriteLine(
                $"    {ch.Name,-6} : active={ch.ActiveRequests,4}  maxInelig={ch.MaxIneligibleRequests,4} ({100.0 * ch.MaxIneligibleRequests / act,5:F1}%; " +
                $"raw={ch.RawMaxIneligibleRequests,4}/{100.0 * ch.RawMaxIneligibleRequests / act,5:F1}%, zeroElig={ch.RawPositiveZeroEligibleRequests}; " +
                $"excl={ch.MaxExcludedRequests}, filt={ch.MaxFilteredRequests}, unidx={ch.MaxUnindexedRequests})  " +
                $"ratio[p10/p50/mean]={Pct(0.10):F2}/{Pct(0.50):F2}/{meanRatio:F2}  " +
                $"rawRatio[p50/mean]={RawPct(0.50):F2}/{rawMeanRatio:F2}  " +
                $"injChanged={ch.InjectedChangedRequests}/{ch.ActiveRequests} ({100.0 * ch.InjectedChangedRequests / act:F1}%)  " +
                $"baseInj={ch.BaselineInjectedTotal / (double)act:F2}/req  eligInj={ch.EligibleNormInjectedTotal / (double)act:F2}/req  " +
                $"+{ch.InjectedAddedTotal / (double)act:F2}/-{ch.InjectedRemovedTotal / (double)act:F2}");
            channels[ch.Name] = new System.Text.Json.Nodes.JsonObject
            {
                ["activeRequests"] = ch.ActiveRequests,
                ["eligiblePositiveRequests"] = ch.EligiblePositiveRequests,
                ["maxIneligibleRequests"] = ch.MaxIneligibleRequests,
                ["maxIneligiblePct"] = Math.Round(100.0 * ch.MaxIneligibleRequests / act, 2),
                ["maxExcludedRequests"] = ch.MaxExcludedRequests,
                ["maxFilteredRequests"] = ch.MaxFilteredRequests,
                ["maxUnindexedRequests"] = ch.MaxUnindexedRequests,
                ["rawMaxIneligibleRequests"] = ch.RawMaxIneligibleRequests,
                ["rawMaxIneligiblePct"] = Math.Round(100.0 * ch.RawMaxIneligibleRequests / act, 2),
                ["rawPositiveZeroEligibleRequests"] = ch.RawPositiveZeroEligibleRequests,
                ["rawMaxExcludedRequests"] = ch.RawMaxExcludedRequests,
                ["rawMaxFilteredRequests"] = ch.RawMaxFilteredRequests,
                ["rawMaxUnindexedRequests"] = ch.RawMaxUnindexedRequests,
                ["ineligibleRatioP10"] = Math.Round(Pct(0.10), 4),
                ["ineligibleRatioP25"] = Math.Round(Pct(0.25), 4),
                ["ineligibleRatioP50"] = Math.Round(Pct(0.50), 4),
                ["ineligibleRatioMean"] = Math.Round(meanRatio, 4),
                ["rawIneligibleRatioP10"] = Math.Round(RawPct(0.10), 4),
                ["rawIneligibleRatioP25"] = Math.Round(RawPct(0.25), 4),
                ["rawIneligibleRatioP50"] = Math.Round(RawPct(0.50), 4),
                ["rawIneligibleRatioMean"] = Math.Round(rawMeanRatio, 4),
                ["injectedChangedRequests"] = ch.InjectedChangedRequests,
                ["injectedChangedPct"] = Math.Round(100.0 * ch.InjectedChangedRequests / act, 2),
                ["baselineInjectedTotal"] = ch.BaselineInjectedTotal,
                ["eligibleNormInjectedTotal"] = ch.EligibleNormInjectedTotal,
                ["injectedAddedTotal"] = ch.InjectedAddedTotal,
                ["injectedRemovedTotal"] = ch.InjectedRemovedTotal,
            };
        }

        auditJson["channels"] = channels;
        File.WriteAllText(auditPath, auditJson.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    if (pickRows is not null)
    {
        Directory.CreateDirectory(dumpPicks!);
        var picksTsvText = pickRows.ToString();
        var picksTsvBytes = Encoding.UTF8.GetBytes(picksTsvText);
        var picksTsvSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picksTsvBytes)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(dumpPicks!, $"picks-{variant.Name}-{csvSuffix}.tsv"), picksTsvBytes);

        // What made these pages, for distribution/build-page-share.py: a table is publishable only
        // when the pages came from every reader and every reader-trained artifact saw every reader.
        string Folds(string? path) =>
            path is null || !File.Exists(path) ? "absent"
            : ReadTrainingFolds(path) is { Count: > 0 } folds ? string.Join(',', folds.Order()) : "all";
        string Reserve(string? path) =>
            path is null || !File.Exists(path) ? "absent" : ReadReserveSpec(path);
        var activeCommonPath = variant.Recommender.CommonWeight > 0 ? (variant.CommonPath ?? commonPathOverride) : null;
        var about = new System.Text.Json.Nodes.JsonObject
        {
            ["variant"] = variant.Name,
            ["runId"] = variantRunId,
            ["readers"] = requests.Count,
            ["limit"] = limit,
            ["pageSize"] = pageSize,
            ["foldUsers"] = foldCount == 0 ? "all" : $"{foldIndex}/{foldCount}",
            ["requiredExcludedFolds"] = requiredExcludedFolds is not null ? requiredExcludedFoldsSpec : null,
            ["reserveSpec"] = activeReserveSpec,
            ["legacyUnreservedArtifacts"] = allowLegacyUnreservedArtifacts,
            ["commonUnchecked"] = commonUnchecked,
            ["appParity"] = appParity,
            ["split"] = split,
            ["shelfStatus"] = shelfStatus,
            ["buildPages"] = buildPages,
            ["holdout"] = buildPages ? 0 : holdout,
            ["shelfExcluded"] = buildPages,
            ["requestDigest"] = requestDigest.Digest,
            ["picksTsvSha256"] = picksTsvSha256,
            ["requestsJsonlSha256"] = requestsJsonlSha256,
            ["indexCount"] = index.Count,
            ["indexIdDigest"] = IndexIdDigest(),
            ["indexMetaDigest"] = requestsJsonlPath is not null ? IndexMetaDigest() : null,
            ["dumpSeriesDigest"] = requestsJsonlPath is not null ? DumpSeriesDigest() : null,
            ["readerIds"] = mode == "library" && panelPath is null
                ? new System.Text.Json.Nodes.JsonArray(requests.Select(r => (System.Text.Json.Nodes.JsonNode?)r.User).ToArray())
                : null,
            ["artifactFolds"] = new System.Text.Json.Nodes.JsonObject
            {
                ["taste"] = variant.Taste.Weight > 0 ? Folds(tastePath) : "off",
                ["feel"] = variant.Recommender.UseFeelVectors && !forbidFeel ? Folds(feelPath) : "off",
                ["ease"] = variant.Ease.Weight > 0 ? Folds(variant.EasePath) : "off",
                ["coread"] = variant.CoRead && !forbidCoRead ? Folds(coReadPath) : "off",
                ["common"] = activeCommonPath is not null ? Folds(activeCommonPath) : "off",
                ["ranker"] = activeRankerPath is not null ? Folds(activeRankerPath) : "off",
            },
            ["artifactReserves"] = new System.Text.Json.Nodes.JsonObject
            {
                ["taste"] = variant.Taste.Weight > 0 ? Reserve(tastePath) : "off",
                ["feel"] = variant.Recommender.UseFeelVectors && !forbidFeel ? Reserve(feelPath) : "off",
                ["ease"] = variant.Ease.Weight > 0 ? Reserve(variant.EasePath) : "off",
                ["coread"] = variant.CoRead && !forbidCoRead ? Reserve(coReadPath) : "off",
                ["common"] = activeCommonPath is not null ? Reserve(activeCommonPath) : "off",
                ["ranker"] = activeRankerPath is not null ? Reserve(activeRankerPath) : "off",
            },
            ["engine"] = EngineOf(variant),
            ["rankerFallbacks"] = recommender.RankerFallbacks - fallbacksAtStart,
            ["rankedRows"] = new System.Text.Json.Nodes.JsonArray(rankedRows.Select(row => (System.Text.Json.Nodes.JsonNode?)row).ToArray()),
            // The hash of the model payload these pages came from, so a page-share table built from
            // them can only be bundled with that model (build-page-share.py, pack-ranker.cs).
            ["rankerPayloadSha256"] = activeRankerPath is not null ? RankerPayloadSha256(activeRankerPath) : null,
            ["seedWeighting"] = variant.DateWeights?.Label ?? (variant.ScoreWeights ? "score" : "equal"),
        };
        File.WriteAllText(
            Path.Combine(dumpPicks!, $"picks-{variant.Name}-{csvSuffix}.json"),
            about.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    if (dumping is not null)
    {
        File.WriteAllText(dumpFeatures!, dumping.ToString());
        Console.WriteLine($"  features written to {dumpFeatures}");
    }

    return new ResultRow(
        variant.Name, r10, r20, r40, ndcg, reciprocal, named, negativeHit, targetRecall, top1k.Average(),
        (double)hits / requests.Count,
        popularity.Count == 0 ? double.NaN : Median(popularity),
        clock.Elapsed.TotalMilliseconds / Math.Max(1, requests.Count),
        feelRows.Count == 0 ? null : new FeelRow(
            MeanDefined(feelRows, f => f.Demographic),
            MeanDefined(feelRows, f => f.Format),
            MeanDefined(feelRows, f => f.Publisher),
            MeanDefined(feelRows, f => f.Era),
            MeanDefined(feelRows, f => f.TagTree),
            MeanDefined(feelRows, f => f.Franchise)),
        fans,
        excess.Average(),
        Overlap(pickSets),
        nextScorer);
}

/// <summary>Mean share of picks two different requests have in common, over fixed pairs of requests.</summary>
static double Overlap(List<HashSet<long>> picks)
{
    var total = 0.0;
    var pairs = 0;
    for (var i = 0; i < picks.Count; i++)
    {
        for (var step = 1; step <= 8 && step < picks.Count; step++)
        {
            var other = picks[(i + step) % picks.Count];
            var smaller = Math.Min(picks[i].Count, other.Count);
            if (smaller == 0)
            {
                continue;
            }

            total += (double)picks[i].Count(other.Contains) / smaller;
            pairs++;
        }
    }

    return pairs == 0 ? double.NaN : total / pairs;
}

/// <summary>
/// The airedweight control: every famous manga with an aired anime is ranked lower, as
/// KnownTitleTuning does in the app for a reader whose watch list shows they skipped it. A held-out
/// reader has no watch list, so this applies the demotion to everybody at airedrate of full
/// strength, which prices the worst case.
/// </summary>
async Task<IReadOnlyDictionary<long, double>?> AiredDemotion(Variant variant)
{
    var aired = await AiredOnly(variant);
    if (variant.PriorWeight == 0 || variant.PriorPath is null)
    {
        return aired;
    }

    var demote = aired is null ? new Dictionary<long, double>() : new Dictionary<long, double>(aired);
    foreach (var line in File.ReadLines(variant.PriorPath))
    {
        var parts = line.Split('	');
        if (parts.Length < 2 || !long.TryParse(parts[0], CultureInfo.InvariantCulture, out var id))
        {
            continue;
        }

        var value = double.Parse(parts[1], CultureInfo.InvariantCulture);
        demote[id] = demote.GetValueOrDefault(id) - (variant.PriorWeight * value);
    }

    return demote;
}

async Task<IReadOnlyDictionary<long, double>?> AiredOnly(Variant variant)
{
    if (variant.AiredWeight <= 0)
    {
        return null;
    }

    var tuning = new Maki.Core.Recommendations.KnownTitleTuning
    {
        UnwatchedWeight = variant.AiredWeight, UnwatchedMaxRank = variant.AiredMaxRank, MinWatched = 0,
    };
    var aired = await new MangaBakaLocalStore(dumpOptions, new Quiet<MangaBakaLocalStore>())
        .GetAiredAnimeRanksAsync(variant.AiredMaxRank);
    var watched = (int)Math.Round(variant.AiredRate * tuning.FullAdaptationRate * aired.Count);
    return aired.ToDictionary(
        kv => kv.Key, kv => variant.AiredWeight * tuning.UnwatchedStrength(kv.Value, watched, aired.Count));
}

/// <summary>
/// The two controls that never call the recommender. `popular` is the most popular titles the
/// request has not seeded, the same for every reader but for their seeds; `random` is a uniform
/// draw from the index, fixed per request so a rerun returns the same page.
/// </summary>
List<long> BaselinePicks(string baseline, Request request, int position, IReadOnlyCollection<long>? extraExclude = null)
{
    var seeds = extraExclude is null ? request.Seeds.ToHashSet() : new HashSet<long>(extraExclude);
    var picked = new List<long>(limit);
    if (baseline == "popular")
    {
        popularOrder ??= Enumerable.Range(0, index.Count)
            .Where(row => index.PopularityAt(row) > 0)
            .OrderBy(row => index.PopularityAt(row))
            .Select(row => index.IdAt(row))
            .ToList();
        foreach (var id in popularOrder)
        {
            if (picked.Count >= limit)
            {
                break;
            }

            if (!seeds.Contains(id))
            {
                picked.Add(id);
            }
        }

        return picked;
    }

    if (baseline == "recency")
    {
        if (recencyOrder is null)
        {
            var dates = LoadPublishDates();
            recencyOrder = Enumerable.Range(0, index.Count)
                .Select(row =>
                {
                    var id = index.IdAt(row);
                    var year = dates.TryGetValue(id, out var d) ? d.Year : 0;
                    var pop = index.PopularityAt(row);
                    return (Id: id, Year: year, Pop: pop > 0 ? pop : int.MaxValue);
                })
                .OrderByDescending(x => x.Year)
                .ThenBy(x => x.Pop)
                .ThenBy(x => x.Id)
                .Select(x => x.Id)
                .ToList();
        }

        foreach (var id in recencyOrder)
        {
            if (picked.Count >= limit)
            {
                break;
            }

            if (!seeds.Contains(id))
            {
                picked.Add(id);
            }
        }

        return picked;
    }

    var draw = new Random(rngSeed + 104729 + position);
    var taken = new HashSet<long>(seeds);
    // The excluded ids can name series the index does not hold, so count what is left in it.
    var open = Enumerable.Range(0, index.Count).Count(row => !taken.Contains(index.IdAt(row)));
    while (picked.Count < Math.Min(limit, open))
    {
        var id = index.IdAt(draw.Next(index.Count));
        if (taken.Add(id))
        {
            picked.Add(id);
        }
    }

    return picked;
}

/// <summary>
/// Averages only the requests where the column is defined. A request whose picks carry no
/// demographic at all is a coverage gap, and folding it in as a zero would report a ranking failure
/// where the dump simply says nothing.
/// </summary>
static double MeanDefined(List<FeelRow> rows, Func<FeelRow, double> select)
{
    var sum = 0.0;
    var n = 0;
    foreach (var row in rows)
    {
        var value = select(row);
        if (!double.IsNaN(value))
        {
            sum += value;
            n++;
        }
    }

    return n == 0 ? double.NaN : sum / n;
}

/// <summary>Popularity rank of a series, or <c>long.MaxValue</c> when the dump has none.</summary>
long RankOf(long id) =>
    index.TryGetRow(id, out var row) && index.PopularityAt(row) is var rank and > 0 ? rank : long.MaxValue;

double? MedianPopularity(List<long> ids)
{
    var ranks = new List<double>(ids.Count);
    foreach (var id in ids)
    {
        if (index.TryGetRow(id, out var row))
        {
            var rank = index.PopularityAt(row);
            if (rank != VectorIndex.Unknown && rank > 0)
            {
                ranks.Add(rank);
            }
        }
    }

    return ranks.Count == 0 ? null : Median(ranks);
}

/// <summary>
/// Grades the top <c>--depth</c> picks for each panel seed against stored judgements. A pick with
/// no judgement is counted as unjudged and queued, never scored as wrong: the whole point of the
/// panel is that an unlabelled pick is not a miss.
/// </summary>
async Task<JudgedRow> ScoreJudged(
    Variant variant, Dictionary<(long Seed, long Candidate), Judgement> judgements,
    SortedSet<(long Seed, long Candidate)> queue)
{
    var recommender = RecommenderFor(
        variant.Graph, variant.CoReadTuning, variant.Recommender, variant.Taste, variant.Ease, variant.EasePath,
        rankerPath: variant.RankerPath);
    var n = requests.Count;
    var enjoy = new double[n];
    var feel = new double[n];
    var good = new double[n];
    var poor = new double[n];
    var ndcg = new double[n];
    var judgedShare = new double[n];
    var insufficient = new double[n];
    var top1k = new double[n];
    var franchise = new double[n];
    var popularity = new List<double>();
    var clock = Stopwatch.StartNew();

    for (var i = 0; i < n; i++)
    {
        var seed = requests[i].Seeds[0];
        var rankedBefore = recommender.RankedRequests;
        var picks = await recommender.GetSimilarAsync(
            requests[i].Seeds,
            requests[i].Seeds,
            limit,
            RecommendationFilters.None,
            obscurity: variant.Obscurity,
            diversity: variant.Diversity,
            weights: variant.Weights,
            coGraph: variant.CoGraph,
            coRead: variant.CoRead,
            useRanker: variant.RankerPath is not null,
            rankerOnLanes: variant.RankerOnLanes);
        RequireRanked(variant, recommender, rankedBefore, picks.Count);
        var ids = picks
            .Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture))
            .Take(depth)
            .ToList();

        var gains = new List<(double Enjoy, double Feel)>();
        var thin = 0;
        foreach (var id in ids)
        {
            if (!judgements.TryGetValue((seed, id), out var j))
            {
                queue.Add((seed, id));
            }
            else if (j.Insufficient)
            {
                thin++;
            }
            else
            {
                gains.Add((j.Enjoy, j.Feel));
            }
        }

        judgedShare[i] = ids.Count == 0 ? 0 : (double)(gains.Count + thin) / ids.Count;
        insufficient[i] = ids.Count == 0 ? 0 : (double)thin / ids.Count;
        if (gains.Count == 0)
        {
            enjoy[i] = feel[i] = good[i] = poor[i] = ndcg[i] = double.NaN;
        }
        else
        {
            enjoy[i] = gains.Average(g => g.Enjoy);
            feel[i] = gains.Average(g => g.Feel);
            // feel is the scale the judge is trusted on, so the shares and nDCG are taken on it.
            good[i] = (double)gains.Count(g => g.Feel >= 2) / gains.Count;
            poor[i] = (double)gains.Count(g => g.Feel == 0) / gains.Count;

            // Condensed: unjudged picks are removed and the rest close ranks. The ideal is the best
            // ordering of everything judged for this seed, whichever variant returned it, so a
            // variant is measured against the pool rather than against its own picks.
            var dcg = gains.Select((g, rank) => g.Feel / Math.Log2(rank + 2)).Sum();
            var ideal = judgements
                .Where(kv => kv.Key.Seed == seed && !kv.Value.Insufficient)
                .Select(kv => (double)kv.Value.Feel)
                .OrderByDescending(g => g)
                .Take(gains.Count)
                .Select((g, rank) => g / Math.Log2(rank + 2))
                .Sum();
            ndcg[i] = ideal > 0 ? dcg / ideal : 0;
        }

        var seedFranchise = index.TryGetRow(seed, out var seedRow) ? index.FranchiseAt(seedRow) : VectorIndex.Unknown;
        var famous = 0;
        var related = 0;
        foreach (var id in ids)
        {
            if (!index.TryGetRow(id, out var row))
            {
                continue;
            }

            var rank = index.PopularityAt(row);
            if (rank != VectorIndex.Unknown && rank > 0 && rank <= 1000)
            {
                famous++;
            }

            if (seedFranchise != VectorIndex.Unknown && index.FranchiseAt(row) == seedFranchise)
            {
                related++;
            }
        }

        top1k[i] = ids.Count == 0 ? 0 : (double)famous / ids.Count;
        franchise[i] = ids.Count == 0 ? 0 : (double)related / ids.Count;
        if (MedianPopularity(ids) is { } median)
        {
            popularity.Add(median);
        }

        if (i % 20 == 0 || i == n - 1)
        {
            Console.Write($"\r  {variant.Name}: {i + 1}/{n}, {clock.Elapsed.TotalSeconds:F0}s   ");
        }
    }

    Console.Write("\r".PadRight(72) + "\r");

    // Same layout eval-compare.py reads. A seed with nothing judged is left out rather than written
    // as zero, and the comparison runs on the seeds both variants have.
    var keys = RequestKeys.Of(requests);
    foreach (var (suffix, series) in new[] { ("judged", enjoy), ("judged-feel", feel) })
    {
        var csv = new StringBuilder();
        for (var i = 0; i < n; i++)
        {
            if (!double.IsNaN(series[i]))
            {
                csv.Append(keys[i]).Append(',').Append(Csv(series[i])).Append('\n');
            }
        }

        File.WriteAllText(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-{suffix}.csv"), csv.ToString());
    }

    return new JudgedRow(
        variant.Name, enjoy, feel, good, poor, ndcg, judgedShare, insufficient, top1k, franchise,
        popularity.Count == 0 ? double.NaN : Median(popularity));
}

/// <summary>
/// Measurement only (variant key <c>lanes</c>): gives a second taste its own request and its share
/// of the page. The side tastes are <see cref="ShelfLanes.Sides"/> with <c>lanes</c> as the minimum
/// share; each is scored on its own seeds, and its picks take page slots in proportion to that
/// weight (Sainte-Lague order) among the whole-shelf picks, which come without the engine's own
/// top-up. Not in the engine. The top-up that shipped is <see cref="ShelfLanes"/> (keys
/// <c>lanes2</c>, <c>lanes2min</c>, <c>lanes2max</c>, <c>lanes2from</c>, <c>lanes2page</c>,
/// <c>lanes2fame</c>, <c>lanes2held</c>; <c>lanes2=0</c> is the page before it).
/// </summary>
async Task<IReadOnlyList<MangaBakaRecommendation>> LanePicks(
    IReadOnlyList<MangaBakaRecommendation> whole, IReadOnlyList<long> seeds, IReadOnlyList<long> exclude,
    IReadOnlyDictionary<long, double>? seedWeights, IReadOnlyDictionary<long, double>? avoid, Variant variant,
    SemanticRecommender recommender, bool coGraph, bool coRead, IReadOnlyDictionary<long, double>? demote,
    RecommendationFilters filters)
{
    var sides = ShelfLanes.Sides(index, seeds, seedWeights, variant.Lanes, 3);
    if (sides.Count == 0)
    {
        return whole;
    }

    var lists = new List<(IReadOnlyList<MangaBakaRecommendation> Picks, double Weight)>
    {
        (whole, sides[0].Total - sides.Sum(g => g.Weight)),
    };
    foreach (var side in sides)
    {
        lists.Add((await recommender.GetSimilarAsync(
            side.Ids,
            exclude.Concat(seeds).Distinct().ToList(),
            limit,
            filters,
            obscurity: variant.Obscurity,
            seedWeights: seedWeights,
            avoidWeights: avoid,
            diversity: variant.Diversity,
            weights: variant.Weights,
            coGraph: coGraph,
            coRead: coRead,
            demote: demote,
            common: true,
            useRanker: variant.RankerPath is not null), side.Weight));
    }

    var merged = new List<MangaBakaRecommendation>(limit);
    var taken = new HashSet<string>();
    var served = new int[lists.Count];
    var cursor = new int[lists.Count];
    while (merged.Count < limit)
    {
        var lane = -1;
        var best = double.NegativeInfinity;
        for (var l = 0; l < lists.Count; l++)
        {
            while (cursor[l] < lists[l].Picks.Count && taken.Contains(lists[l].Picks[cursor[l]].ProviderId))
            {
                cursor[l]++;
            }

            var quotient = lists[l].Weight / ((2 * served[l]) + 1);
            if (cursor[l] < lists[l].Picks.Count && quotient > best)
            {
                best = quotient;
                lane = l;
            }
        }

        if (lane < 0)
        {
            break;
        }

        var pick = lists[lane].Picks[cursor[lane]++];
        taken.Add(pick.ProviderId);
        merged.Add(pick);
        served[lane]++;
    }

    return merged;
}

/// <summary>
/// The judged panel for whole-shelf requests. The rubric scores one seed against one pick, so each
/// pick is matched to a single variant-independent consensus shelf seed chosen by reciprocal rank
/// fusion across Arctic text, feel vectors (when loaded), behavioural taste (when covered), and
/// IDF-weighted tag/genre metadata ("does this feel like something they read"), avoiding bias toward
/// any single content space while keeping judging cost at one pair per pick. It also grades the
/// series each card names ("is the reason true").
/// </summary>
async Task<ShelfRow> ScoreShelf(
    Variant variant, Dictionary<(long Seed, long Candidate), Judgement> judgements,
    SortedSet<(long Seed, long Candidate)> queue)
{
    var coGraph = variant.CoGraph && !forbidGraph;
    var coRead = variant.CoRead && !forbidCoRead;
    var tasteTuning = forbidTaste ? variant.Taste with { Weight = 0 } : variant.Taste;
    var easeTuning = forbidTaste ? variant.Ease with { Weight = 0 } : variant.Ease;
    var recoTuning = forbidFeel ? variant.Recommender with { UseFeelVectors = false } : variant.Recommender;
    var recommender = variant.Baseline is not null
        ? null
        : RecommenderFor(
            variant.Graph, variant.CoReadTuning, recoTuning, tasteTuning, easeTuning, variant.EasePath,
            variant.CommonPath ?? commonPathOverride, variant.RankerPath);
    var demote = variant.Baseline is not null ? null : await AiredDemotion(variant);
    var vocab = store.GetVocab();
    var metaCache = new Dictionary<int, (Dictionary<int, double> Weights, double Norm)>();
    (Dictionary<int, double> Weights, double Norm) MetaOf(int r) =>
        metaCache.TryGetValue(r, out var cached) ? cached : metaCache[r] = RowTagGenreVector(r, vocab);
    var n = requests.Count;
    var nearFeelMean = new double[n];
    var nearPoor = new double[n];
    var nearGood = new double[n];
    var judged = new double[n];
    var top1k = new double[n];
    string[] kindNames = ["feels", "fans", "readers", "author", "other"];
    var claims = kindNames.ToDictionary(k => k, _ => new List<int>());
    var kinds = kindNames.ToDictionary(k => k, _ => 0);
    var fansNearer = new List<int>();
    var balancedFans = new List<int>();
    var movedFans = 0;
    var fansCards = 0;
    var total = 0;
    var clock = Stopwatch.StartNew();
    var want = new double[n];
    var verdicts = ShelfRow.VerdictNames.ToDictionary(v => v, _ => 0);
    var feelByVerdict = ShelfRow.FeelGroups.ToDictionary(v => v, _ => new List<int>());
    var shelfKeys = RequestKeys.Of(requests);
    var captionRows = dumpCaptions is null ? null : new StringBuilder(
        "shelf\trank\tpick\trelation\tfeel\tfeelSeeds\tauthor\tcoRead\tfans\tfansSeeds\tcoRecommended\ttaste\tnearest\tseeds\n");

    for (var i = 0; i < n; i++)
    {
        var request = requests[i];
        IReadOnlyList<MangaBakaRecommendation> picks;
        List<long> shownIds;
        if (variant.Baseline is { } baseline)
        {
            picks = [];
            shownIds = BaselinePicks(baseline, request, i).Take(depth).ToList();
        }
        else
        {
            var rankedBefore = recommender!.RankedRequests;
            picks = await recommender.GetSimilarAsync(
                SeedsOf(variant, request),
                request.Seeds,
                limit,
                RecommendationFilters.None,
                obscurity: variant.Obscurity,
                seedWeights: SeedWeightsOf(variant, request),
                avoidWeights: AvoidOf(variant, request),
                diversity: variant.Diversity,
                weights: variant.Weights,
                coGraph: coGraph,
                coRead: coRead,
                demote: demote,
                common: true,
                lanes: true,
                useRanker: variant.RankerPath is not null,
                rankerOnLanes: variant.RankerOnLanes);
            RequireRanked(variant, recommender, rankedBefore, picks.Count);
            shownIds = picks.Take(depth)
                .Select(p => long.Parse(p.ProviderId, CultureInfo.InvariantCulture))
                .ToList();
        }

        var seedRows = new List<(long Id, int Row)>();
        foreach (var id in request.Seeds)
        {
            if (index.TryGetRow(id, out var seedRow))
            {
                seedRows.Add((id, seedRow));
            }
        }

        var feels = new List<int>();
        var famous = 0;
        var wanted = 0;
        var counted = 0;
        var shown = picks.Take(depth).ToList();
        var balancedNames = picks.Count > 0 ? BalancedFansSeeds(picks) : [];
        if (captionRows is not null && picks.Count > 0)
        {
            AppendCaptions(captionRows, shelfKeys[i], picks, seedRows);
        }

        for (var pos = 0; pos < shownIds.Count; pos++)
        {
            var id = shownIds[pos];
            var pick = pos < shown.Count ? shown[pos] : null;
            if (!index.TryGetRow(id, out var row))
            {
                continue;
            }

            if (index.PopularityAt(row) is > 0 and <= 1000)
            {
                famous++;
            }

            var anchors = ShelfConsensusAnchors(seedRows, row, MetaOf, topK: 3);
            var nearest = anchors.Count > 0 ? anchors[0] : -1L;
            var (kind, named) = pick is null
                ? ("other", (long?)null)
                : pick.BecauseOfTitle is not null
                    ? ("feels", ParseId(pick.BecauseOfId))
                    : pick.AuthorMatch
                        ? ("author", (long?)null)
                        : pick.CoReadWithTitle is not null
                            ? ("fans", ParseId(pick.CoReadWithId))
                            : pick.CoRead
                                ? ("readers", (long?)null)
                                : ("other", (long?)null);
            kinds[kind]++;
            total++;

            int? nearFeel = null;
            if (nearest >= 0)
            {
                if (!judgements.TryGetValue((nearest, id), out var j))
                {
                    queue.Add((nearest, id));
                }
                else if (!j.Insufficient)
                {
                    feels.Add(j.Feel);
                    nearFeel = j.Feel;
                }
            }

            // The combined verdict: the reader's own list decides where it can, fame the reader
            // left alone counts against the pick, and the judge decides the rest.
            if (next is not null)
            {
                shelfWantQueue[(shelfKeys[i], id)] = anchors;
                var lists = next.Lists[request.User];
                var verdict = request.Positives.ContainsKey(id) || lists.Planned.Contains(id) ? "listed"
                    : lists.OnShelf(id) ? "onshelf"
                    : lists.Dropped.Contains(id) ? "dropped"
                    : next.Household(id) ? "passed"
                    : nearFeel is null ? "unjudged"
                    : nearFeel >= 2 ? "fits"
                    : "weak";
                verdicts[verdict]++;
                if (nearFeel is { } scored)
                {
                    feelByVerdict[verdict is "fits" or "weak" ? "unlisted" : verdict].Add(scored);
                }

                if (verdict is not ("unjudged" or "onshelf"))
                {
                    counted++;
                    if (verdict is "listed" or "fits")
                    {
                        wanted++;
                    }
                }
            }

            if (kind == "fans" && named is { } strongest)
            {
                fansCards++;
                var balanced = ParseId(balancedNames[pos]) ?? strongest;
                if (balanced != strongest)
                {
                    movedFans++;
                }

                if (!judgements.TryGetValue((balanced, id), out var jb))
                {
                    queue.Add((balanced, id));
                }
                else if (!jb.Insufficient)
                {
                    balancedFans.Add(jb.Feel);
                }
            }

            if (named is { } seed)
            {
                if (!judgements.TryGetValue((seed, id), out var j))
                {
                    queue.Add((seed, id));
                }
                else if (!j.Insufficient)
                {
                    claims[kind].Add(j.Feel);
                    if (kind == "fans" && nearest >= 0 && nearest != seed
                        && judgements.TryGetValue((nearest, id), out var jn) && !jn.Insufficient)
                    {
                        fansNearer.Add(jn.Feel - j.Feel);
                    }
                }
            }
        }

        judged[i] = shownIds.Count == 0 ? 0 : (double)feels.Count / shownIds.Count;
        top1k[i] = shownIds.Count == 0 ? 0 : (double)famous / shownIds.Count;
        want[i] = counted == 0 ? double.NaN : (double)wanted / counted;
        if (feels.Count == 0)
        {
            nearFeelMean[i] = nearPoor[i] = nearGood[i] = double.NaN;
        }
        else
        {
            nearFeelMean[i] = feels.Average();
            nearPoor[i] = (double)feels.Count(f => f == 0) / feels.Count;
            nearGood[i] = (double)feels.Count(f => f >= 2) / feels.Count;
        }

        if (i % 10 == 0 || i == n - 1)
        {
            Console.Write($"\r  {variant.Name}: {i + 1}/{n}, {clock.Elapsed.TotalSeconds:F0}s   ");
        }
    }

    Console.Write("\r".PadRight(72) + "\r");

    var keys = RequestKeys.Of(requests);
    var csv = new StringBuilder();
    for (var i = 0; i < n; i++)
    {
        if (!double.IsNaN(nearFeelMean[i]))
        {
            csv.Append(keys[i]).Append(',').Append(Csv(nearFeelMean[i])).Append('\n');
        }
    }

    File.WriteAllText(Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-shelf-feel.csv"), csv.ToString());
    if (captionRows is not null)
    {
        Directory.CreateDirectory(dumpCaptions!);
        File.WriteAllText(
            Path.Combine(dumpCaptions!, $"captions-{variant.Name}-{shelfStatus.ToLowerInvariant().Replace(',', '-')}.tsv"),
            captionRows.ToString());
    }


    if (next is not null)
    {
        var wantCsv = new StringBuilder();
        for (var i = 0; i < n; i++)
        {
            if (!double.IsNaN(want[i]))
            {
                wantCsv.Append(keys[i]).Append(',').Append(Csv(want[i])).Append('\n');
            }
        }

        File.WriteAllText(
            Path.Combine(artifactsDir, "eval", $"rr-{variant.Name}-shelf-want.csv"), wantCsv.ToString());
    }

    return new ShelfRow(
        variant.Name, nearFeelMean, nearGood, nearPoor, judged, top1k.Average(),
        kinds.ToDictionary(kv => kv.Key, kv => total == 0 ? 0 : (double)kv.Value / total),
        claims.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value),
        fansNearer, balancedFans, fansCards == 0 ? 0 : (double)movedFans / fansCards,
        next is null ? null : want,
        verdicts.ToDictionary(kv => kv.Key, kv => total == 0 ? 0 : (double)kv.Value / total),
        feelByVerdict.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value));

    static long? ParseId(string? id) =>
        long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}

/// <summary>
/// Engine-neutral consensus shelf anchors for a pick, ranked by reciprocal rank fusion across
/// Arctic text cosine, feel cosine (when loaded), behavioural taste cosine (when covered), and
/// IDF-weighted tag/genre cosine. Depends only on the shelf and candidate, never on which variant
/// produced the pick, and keeps judging cost at one pair per pick.
/// </summary>
List<long> ShelfConsensusAnchors(
    List<(long Id, int Row)> seedRows,
    int row,
    Func<int, (Dictionary<int, double> Weights, double Norm)> metaOf,
    int topK)
{
    var count = seedRows.Count;
    if (count == 0)
    {
        return [];
    }

    const double RrfK = 5.0;
    var rrf = new double[count];
    var order = new int[count];

    void AccumulateSpace(double[] scores)
    {
        var anyPositive = false;
        for (var i = 0; i < count; i++)
        {
            order[i] = i;
            if (scores[i] > 0)
            {
                anyPositive = true;
            }
        }

        if (!anyPositive)
        {
            return;
        }

        Array.Sort(order, (a, b) => scores[b].CompareTo(scores[a]));
        for (var rank = 0; rank < count; rank++)
        {
            var idx = order[rank];
            if (scores[idx] <= 0)
            {
                break;
            }

            rrf[idx] += 1.0 / (RrfK + rank + 1);
        }
    }

    var buf = new double[count];

    for (var i = 0; i < count; i++)
    {
        buf[i] = index.CosineBetween(seedRows[i].Row, row);
    }

    AccumulateSpace(buf);

    if (anchorMode != "content" && index.HasFeelAt(row))
    {
        for (var i = 0; i < count; i++)
        {
            buf[i] = index.HasFeelAt(seedRows[i].Row) ? index.FeelCosineBetween(seedRows[i].Row, row) : 0;
        }

        AccumulateSpace(buf);
    }

    if (anchorMode != "content" && index.HasTasteAt(row))
    {
        for (var i = 0; i < count; i++)
        {
            buf[i] = index.HasTasteAt(seedRows[i].Row) ? index.TasteCosineBetween(seedRows[i].Row, row) : 0;
        }

        AccumulateSpace(buf);
    }

    var rowMeta = metaOf(row);
    if (rowMeta.Norm > 0)
    {
        for (var i = 0; i < count; i++)
        {
            buf[i] = TagGenreCosine(rowMeta, metaOf(seedRows[i].Row));
        }

        AccumulateSpace(buf);
    }

    for (var i = 0; i < count; i++)
    {
        order[i] = i;
    }

    Array.Sort(order, (a, b) =>
    {
        var cmp = rrf[b].CompareTo(rrf[a]);
        return cmp != 0 ? cmp : seedRows[a].Id.CompareTo(seedRows[b].Id);
    });

    var take = Math.Min(topK, count);
    var result = new List<long>(take);
    for (var i = 0; i < take; i++)
    {
        result.Add(seedRows[order[i]].Id);
    }

    return result;
}

(Dictionary<int, double> Weights, double Norm) RowTagGenreVector(
    int row, IReadOnlyDictionary<int, TagInfo> vocab)
{
    var weights = new Dictionary<int, double>();
    foreach (var g in index.GenresAt(row))
    {
        weights[-1 - g] = 1.5;
    }

    var corpus = Math.Max(2.0, index.Count);
    foreach (var (tagId, cls) in TagMath.Unpack(index.TagsAt(row)))
    {
        var hasInfo = vocab.TryGetValue(tagId, out var info);
        var idf = hasInfo && info is not null && info.SeriesCount > 0
            ? Math.Log(corpus / info.SeriesCount)
            : 1.0;
        var catBoost = hasInfo && info is not null ? TagMath.CategoryWeight(info.Category, 2.0) : 1.0;
        var w = TagMath.ClassWeight(cls) * idf * catBoost;
        if (w > weights.GetValueOrDefault(tagId))
        {
            weights[tagId] = w;
        }
    }

    var sumSq = 0.0;
    foreach (var w in weights.Values)
    {
        sumSq += w * w;
    }

    return (weights, Math.Sqrt(sumSq));
}

static double TagGenreCosine(
    (Dictionary<int, double> Weights, double Norm) a,
    (Dictionary<int, double> Weights, double Norm) b)
{
    if (a.Norm <= 0 || b.Norm <= 0)
    {
        return 0;
    }

    var (small, large) = a.Weights.Count <= b.Weights.Count ? (a.Weights, b.Weights) : (b.Weights, a.Weights);
    var dot = 0.0;
    foreach (var (k, w) in small)
    {
        if (large.TryGetValue(k, out var ow))
        {
            dot += w * ow;
        }
    }

    return dot / (a.Norm * b.Norm);
}

/// <summary>
/// One row per card of the top 20: its reason fields as the recommender set them, and the eight shelf
/// series nearest to the pick by text cosine (<c>id:cosine</c>, nearest first).
/// </summary>
void AppendCaptions(
    StringBuilder rows, long shelf, IReadOnlyList<MangaBakaRecommendation> picks, List<(long Id, int Row)> seedRows)
{
    for (var r = 0; r < Math.Min(20, picks.Count); r++)
    {
        var pick = picks[r];
        var id = long.Parse(pick.ProviderId, CultureInfo.InvariantCulture);
        var nearest = index.TryGetRow(id, out var row)
            ? string.Join(';', seedRows
                .Select(s => (s.Id, Cos: index.CosineBetween(s.Row, row)))
                .OrderByDescending(s => s.Cos)
                .Take(8)
                .Select(s => $"{s.Id}:{s.Cos.ToString("F4", CultureInfo.InvariantCulture)}"))
            : string.Empty;
        static string Ids(IReadOnlyList<ReasonSeed>? seeds) =>
            seeds is null ? string.Empty : string.Join(';', seeds.Select(s => s.Id ?? string.Empty));
        rows.Append(shelf).Append('\t').Append(r + 1).Append('\t').Append(id).Append('\t')
            .Append(pick.RelationKind is not null && pick.RelatedToTitle is not null ? 1 : 0).Append('\t')
            .Append(pick.BecauseOfTitle is not null ? pick.BecauseOfId ?? "?" : string.Empty).Append('\t')
            .Append(Ids(pick.FeelSeeds)).Append('\t')
            .Append(pick.AuthorMatch ? 1 : 0).Append('\t')
            .Append(pick.CoRead ? 1 : 0).Append('\t')
            .Append(pick.CoReadWithTitle is not null ? pick.CoReadWithId ?? "?" : string.Empty).Append('\t')
            .Append(Ids(pick.CoReadSeeds)).Append('\t')
            .Append(pick.CoRecommended ? 1 : 0).Append('\t')
            .Append(pick.TasteMatch ? 1 : 0).Append('\t')
            .Append(nearest).Append('\t')
            .Append(string.Join(';', seedRows.Select(s => s.Id))).Append('\n');
    }
}

/// <summary>
/// The seed each card names after <c>RecommendationReasons.Balance</c> in <c>Maki.Api</c>, which this
/// tool cannot reference. A copy of its loop: 20-card window, two namings per seed, the next seed in
/// <c>FeelSeeds</c>/<c>CoReadSeeds</c> past that. Keep it in step with that class. Returns the
/// "Fans of" seed per card, null where the card shows another reason.
/// </summary>
static string?[] BalancedFansSeeds(IReadOnlyList<MangaBakaRecommendation> ranked)
{
    const int window = 20;
    const int maxPerWindow = 2;
    var result = new string?[ranked.Count];
    var named = new string?[ranked.Count];
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    for (var i = 0; i < ranked.Count; i++)
    {
        if (i >= window && named[i - window] is { } leaving)
        {
            counts[leaving]--;
        }

        var pick = ranked[i];
        IReadOnlyList<ReasonSeed>? seeds = null;
        var fans = false;
        if (pick.RelationKind is not null && pick.RelatedToTitle is not null)
        {
            seeds = null;
        }
        else if (pick.BecauseOfTitle is not null)
        {
            seeds = pick.FeelSeeds is { Count: > 0 } feel ? feel : null;
        }
        else if (!pick.AuthorMatch && pick.CoRead && pick.CoReadWithTitle is not null
            && pick.CoReadSeeds is { Count: > 0 } coRead)
        {
            seeds = coRead;
            fans = true;
        }

        if (seeds is null)
        {
            continue;
        }

        var chosen = seeds.FirstOrDefault(s => counts.GetValueOrDefault(s.Id ?? $"t:{s.Title}") < maxPerWindow) ?? seeds[0];
        var key = chosen.Id ?? $"t:{chosen.Title}";
        named[i] = key;
        counts[key] = counts.GetValueOrDefault(key) + 1;
        if (fans)
        {
            result[i] = chosen.Id;
        }
    }

    return result;
}

void ReportShelf(List<ShelfRow> shelfRows, SortedSet<(long Seed, long Candidate)> queue)
{
    static double MeanOf(double[] values)
    {
        var defined = values.Where(v => !double.IsNaN(v)).ToList();
        return defined.Count == 0 ? double.NaN : defined.Average();
    }

    static string Mean(IReadOnlyList<int> values) =>
        values.Count == 0 ? "-" : values.Average().ToString("F2", CultureInfo.InvariantCulture);

    Console.WriteLine(
        $"{"variant",-24}{"judged",8}{$"feel@{depth}",9}{"good",7}{"poor",7}{"top1k",7}" +
        $"{"feels",8}{"fans",7}{"readers",9}{"author",8}{"other",7}");
    Console.WriteLine(new string('-', 101));
    foreach (var row in shelfRows)
    {
        Console.WriteLine(
            $"{row.Name,-24}{MeanOf(row.Judged),8:P0}{MeanOf(row.NearFeel),9:F3}" +
            $"{MeanOf(row.NearGood),7:P0}{MeanOf(row.NearPoor),7:P0}{row.Top1k,7:P0}" +
            $"{row.Kinds["feels"],8:P0}{row.Kinds["fans"],7:P0}{row.Kinds["readers"],9:P0}" +
            $"{row.Kinds["author"],8:P0}{row.Kinds["other"],7:P0}");
    }

    foreach (var row in shelfRows)
    {
        var cov = MeanOf(row.Judged);
        if (!double.IsNaN(cov) && cov < 0.999)
        {
            Console.WriteLine($"WARNING  : '{row.Name}' has partial judgement coverage ({cov:P1}); judge the queue to 100% before comparing variants.");
        }
    }

    Console.WriteLine();
    Console.WriteLine(
        $"{"variant",-24}{"claim: feels",14}{"n",6}{"claim: fans",13}{"n",6}{"fans: nearest minus named",28}" +
        $"{"fans balanced",15}{"n",6}{"moved",7}");
    Console.WriteLine(new string('-', 119));
    foreach (var row in shelfRows)
    {
        var nearer = row.FansNearer.Count == 0
            ? "-"
            : row.FansNearer.Average().ToString("+0.00;-0.00", CultureInfo.InvariantCulture);
        Console.WriteLine(
            $"{row.Name,-24}{Mean(row.Claims["feels"]),14}{row.Claims["feels"].Count,6}" +
            $"{Mean(row.Claims["fans"]),13}{row.Claims["fans"].Count,6}{nearer,28}" +
            $"{Mean(row.BalancedFans),15}{row.BalancedFans.Count,6}{row.MovedFans,7:P0}");
    }

    Console.WriteLine();
    Console.WriteLine($"  feel@{depth} : judged feel (0-3) of each top pick against its multi-space consensus shelf seed");
    Console.WriteLine("            (RRF across text, feel, taste and IDF tag/genre spaces), averaged over judged picks. good = 2 or 3, poor = 0.");
    Console.WriteLine("  feels/fans/readers/author/other : share of top picks whose card shows that reason;");
    Console.WriteLine("            readers = \"Readers like you also finished this\", a crowd reason naming no series.");
    Console.WriteLine("  claim   : judged feel of a pick against the series its card names (strongest seed).");
    Console.WriteLine("  balanced: the same for \"Fans of\" cards after the app's two-per-20 reason cap;");
    Console.WriteLine("            moved = share of those cards whose named series the cap changed.");

    if (shelfRows.Any(r => r.Want is not null))
    {
        Console.WriteLine();
        Console.WriteLine(
            $"{"variant",-24}{$"want@{depth}",9}{"listed",8}{"fits",7}{"weak",7}{"passed",8}{"dropped",9}{"unjudged",10}{"onshelf",9}");
        Console.WriteLine(new string('-', 91));
        foreach (var row in shelfRows.Where(r => r.Want is not null))
        {
            var v = row.Verdicts!;
            Console.WriteLine(
                $"{row.Name,-24}{MeanOf(row.Want!),9:P1}{v["listed"],8:P1}{v["fits"],7:P1}{v["weak"],7:P1}" +
                $"{v["passed"],8:P1}{v["dropped"],9:P1}{v["unjudged"],10:P1}{v["onshelf"],9:P1}");
        }

        Console.WriteLine();
        Console.WriteLine(
            $"{"judged feel by group",-24}{"listed",9}{"n",5}{"onshelf",9}{"n",5}{"unlisted",10}{"n",5}{"passed",9}{"n",5}{"dropped",9}{"n",5}");
        Console.WriteLine(new string('-', 95));
        foreach (var row in shelfRows.Where(r => r.FeelByVerdict is not null))
        {
            var f = row.FeelByVerdict!;
            Console.WriteLine(
                $"{row.Name,-24}{Mean(f["listed"]),9}{f["listed"].Count,5}{Mean(f["onshelf"]),9}{f["onshelf"].Count,5}" +
                $"{Mean(f["unlisted"]),10}{f["unlisted"].Count,5}{Mean(f["passed"]),9}{f["passed"].Count,5}" +
                $"{Mean(f["dropped"]),9}{f["dropped"].Count,5}");
        }

        Console.WriteLine();
        Console.WriteLine("  judged feel by group: mean judged feel against the nearest series, for picks the reader");
        Console.WriteLine("            chose (listed), already has (onshelf), never listed and are not household");
        Console.WriteLine("            (unlisted), never listed and are household (passed), or dropped.");
        Console.WriteLine($"  want@{depth} : share of the top picks the reader would plausibly want and has not passed over.");
        Console.WriteLine("            listed  = they finished it (held out) or plan to read it: counts.");
        Console.WriteLine("            dropped = they dropped it: does not count.");
        Console.WriteLine($"            passed  = household (listed by {householdShare:P0} of readers) and on none of their lists:");
        Console.WriteLine("                      famous, met and left alone. Does not count.");
        Console.WriteLine("            fits / weak = everything else, by judged feel against their nearest series");
        Console.WriteLine("                      (2 or 3 counts). unjudged picks are left out, so judge the queue.");
        Console.WriteLine("            onshelf = they are reading it, paused it or finished it outside the held-out");
        Console.WriteLine("                      slice. The app would not show it; left out.");
        if (shelfRows.Count > 1)
        {
            Console.WriteLine(
                $"  paired stats: python distribution/eval-compare.py {shelfRows[1].Name} {shelfRows[0].Name} shelf-want want@{depth}");
        }
    }

    if (shelfWantQueue.Count > 0)
    {
        var shelfKeys = RequestKeys.Of(requests);
        var shelves = new StringBuilder("shelf\tseed_ids\n");
        for (var i = 0; i < requests.Count; i++)
        {
            shelves.Append(shelfKeys[i]).Append('\t').AppendJoin(',', requests[i].Seeds).Append('\n');
        }

        var pairs = new StringBuilder("shelf\tcand_id\tnear_ids\n");
        foreach (var ((shelf, candidate), near) in shelfWantQueue)
        {
            pairs.Append(shelf).Append('\t').Append(candidate).Append('\t').AppendJoin(',', near).Append('\n');
        }

        File.WriteAllText(Path.Combine(artifactsDir, "eval", "shelf-want-shelves.tsv"), shelves.ToString());
        File.WriteAllText(Path.Combine(artifactsDir, "eval", "shelf-want-queue.tsv"), pairs.ToString());
        Console.WriteLine();
        Console.WriteLine(
            $"  {shelfWantQueue.Count} (shelf, pick) pairs written to {Path.Combine(artifactsDir, "eval", "shelf-want-queue.tsv")}");
        Console.WriteLine("  for the whole-shelf rubric: python distribution/judge-shelf.py estimate");
    }

    var queuePath = Path.Combine(artifactsDir, "eval", "shelf-queue.tsv");
    var text = new StringBuilder("seed_id\tcand_id\n");
    foreach (var (s, c) in queue)
    {
        text.Append(s).Append('\t').Append(c).Append('\n');
    }

    File.WriteAllText(queuePath, text.ToString());
    Console.WriteLine();
    Console.WriteLine($"  {queue.Count} unjudged pairs written to {queuePath}");
    if (queue.Count > 0)
    {
        Console.WriteLine($"  judge them: python distribution/judge-pairs.py run --queue {queuePath}");
    }

    if (shelfRows.Count > 1)
    {
        Console.WriteLine(
            $"  paired stats: python distribution/eval-compare.py {shelfRows[1].Name} {shelfRows[0].Name} shelf-feel feel@{depth}");
    }
}

// -------------------------------------------------------------------------------------------------
// Reporting
// -------------------------------------------------------------------------------------------------

void Report()
{
    Console.WriteLine(
        $"{"variant",-24}{"R@10",8}{"R@20",8}{$"R@{limit}",8}{$"nDCG@{limit}",10}{"MRR",8}{"hit",8}" +
        $"{"named",8}{"fans",8}{(negatives ? $"{"neg",8}" : string.Empty)}{"pop",9}{"top1k",8}{"excess",8}{"overlap",9}{"ms",8}");
    Console.WriteLine(new string('-', negatives ? 130 : 122));
    foreach (var row in rows)
    {
        var pop = double.IsNaN(row.Popularity) ? "-" : row.Popularity.ToString("F0", CultureInfo.InvariantCulture);
        Console.WriteLine(
            $"{row.Name,-24}{row.R10.Average(),8:F3}{row.R20.Average(),8:F3}{row.R40.Average(),8:F3}" +
            $"{row.Ndcg.Average(),10:F3}{row.Rr.Average(),8:F3}{row.Hit,8:P0}" +
            $"{row.Named.Average(),8:P0}{(row.Fans is { Length: > 0 } f ? f.Average() : 0),8:P0}"
            + (negatives ? $"{row.NegativeHit.Average(),8:P0}" : string.Empty)
            + $"{pop,9}{row.Top1k,8:P0}{row.Excess,8:+0.0%;-0.0%}{row.Overlap,9:P1}{row.MillisecondsPerRequest,8:F0}");
    }

    Console.WriteLine();
    Console.WriteLine($"  R@k     : share of this request's held-out labels recovered in the top k.");
    var gainUnit = mode == "library"
        ? "1 per held-out title"
        : labelKind switch
        {
            "reco" => "vote count",
            "coread" => "co-read strength",
            "mu" => "MangaUpdates category weight",
            _ => "MangaUpdates submitter count",
        };
    Console.WriteLine($"  nDCG    : gain-weighted, gain = {gainUnit}.");
    Console.WriteLine("  MRR     : reciprocal rank of the FIRST label recovered; hit = requests recovering any.");
    Console.WriteLine("  pop     : median popularity rank of the picks; LOWER means more famous. A label set");
    Console.WriteLine("            skewed toward famous titles rewards a variant that simply returns them, and");
    Console.WriteLine("            no relevance column here can see that. Read the two together.");
    Console.WriteLine("  top1k   : share of picks inside the 1,000 most popular series. The same warning as");
    Console.WriteLine("            pop, as a share instead of a median.");
    Console.WriteLine("  excess  : top1k minus the same share over the request's own seeds. Above zero, the picks");
    Console.WriteLine("            are more famous than what the reader reads.");
    Console.WriteLine("  overlap : mean share of picks two different requests have in common.");
    Console.WriteLine("  named   : share of picks carrying a BecauseOfTitle, i.e. ones the UI can label");
    Console.WriteLine("            \"Feels like X\" instead of leaving unattributed. Not a quality measure -");
    Console.WriteLine("            read it against nDCG, never on its own.");
    if (negatives)
    {
        Console.WriteLine("  neg     : share of this reader's held-out DISLIKED titles still in the top 40.");
        Console.WriteLine("            LOWER is better, and it is only a result paired with nDCG holding:");
        Console.WriteLine("            a variant that returns fewer titles of any kind moves both.");
    }

    Console.WriteLine("  ms      : mean wall time for one GetSimilarAsync, so `maxseedqueries` has a price");
    Console.WriteLine("            next to its gain. Comparable within a run only.");
    Console.WriteLine();
    Console.WriteLine("  Recall is a LOWER BOUND: a missing edge is not evidence of irrelevance. Compare");
    Console.WriteLine("  variants against each other, never quote the absolute value as a quality score.");

    if (feelIndex is not null)
    {
        ReportFeel();
    }

    if (strata)
    {
        ReportStrata();
    }

    if (next is not null)
    {
        ReportNext();
    }

    if (rows.Count > 1)
    {
        Console.WriteLine();
        Console.WriteLine(
            $"  per-request {csvMetric} written to .artifacts/eval/rr-<variant>-{csvSuffix}.csv" +
            $"{(csvMetric == "rr" ? " (--csv ndcg|r40 to test a different column)" : string.Empty)}");
        if (negatives)
        {
            Console.WriteLine(
                "  per-request negative hit rate written to .artifacts/eval/rr-<variant>-library-neg.csv");
            Console.WriteLine(
                $"  paired stats: python distribution/eval-compare.py {rows[1].Name} {rows[0].Name} library-neg");
        }

        Console.WriteLine(
            $"  paired stats: python distribution/eval-compare.py {rows[1].Name} {rows[0].Name} {csvSuffix}" +
            $"{(csvMetric == "rr" ? string.Empty : $" {csvMetric}")}");
    }
}

void ReportJudged(List<JudgedRow> judgedRows, SortedSet<(long Seed, long Candidate)> queue)
{
    static double Mean(double[] values)
    {
        var defined = values.Where(v => !double.IsNaN(v)).ToList();
        return defined.Count == 0 ? double.NaN : defined.Average();
    }

    static string Num(double v) => double.IsNaN(v) ? "-" : v.ToString("F3", CultureInfo.InvariantCulture);
    static string Pct(double v) => double.IsNaN(v) ? "-" : v.ToString("P0", CultureInfo.InvariantCulture);

    Console.WriteLine(
        $"{"variant",-24}{"seeds",7}{"judged",8}{$"enjoy@{depth}",10}{$"feel@{depth}",9}{"good",7}{"poor",7}" +
        $"{"nDCG",8}{"thin",7}{"pop",8}{"top1k",7}{"franch",8}");
    Console.WriteLine(new string('-', 110));
    foreach (var row in judgedRows)
    {
        Console.WriteLine(
            $"{row.Name,-24}{row.Enjoy.Count(v => !double.IsNaN(v)),7}{Pct(row.Judged.Average()),8}" +
            $"{Num(Mean(row.Enjoy)),10}{Num(Mean(row.Feel)),9}{Pct(Mean(row.Good)),7}{Pct(Mean(row.Poor)),7}" +
            $"{Num(Mean(row.Ndcg)),8}{Pct(row.Insufficient.Average()),7}" +
            $"{(double.IsNaN(row.Popularity) ? "-" : row.Popularity.ToString("F0", CultureInfo.InvariantCulture)),8}" +
            $"{Pct(row.Top1k.Average()),7}{Pct(row.Franchise.Average()),8}");
    }

    foreach (var row in judgedRows)
    {
        var cov = row.Judged.Average();
        if (cov < 0.999)
        {
            Console.WriteLine($"WARNING  : '{row.Name}' has partial judgement coverage ({cov:P1}); judge the queue to 100% before comparing variants.");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"  seeds   : panel seeds with at least one usable judgement in this variant's top {depth}.");
    Console.WriteLine($"  judged  : share of the top {depth} that has a stored judgement. Below 100% the other");
    Console.WriteLine("            columns describe only the judged part; judge the queue and run again.");
    Console.WriteLine("  enjoy   : mean 0 to 3 score for \"a reader who liked the seed would enjoy this\",");
    Console.WriteLine("            over judged picks only. This judge scores it close to feel.");
    Console.WriteLine("  feel    : the same for \"similar story, tone and feel\".");
    Console.WriteLine("  good    : share of judged picks scored 2 or 3 on feel; poor is the share scored 0.");
    Console.WriteLine("  nDCG    : rank-aware, on feel, with unjudged picks removed and the ideal taken");
    Console.WriteLine("            from everything judged for the seed across all variants, so it moves");
    Console.WriteLine("            as more pairs are judged and does not compare across dates.");
    Console.WriteLine("  thin    : share of picks the judge could not score for lack of information.");
    Console.WriteLine($"  pop     : median popularity rank of the top {depth}; top1k is the share inside the top 1,000.");
    Console.WriteLine("  franch  : share of picks in the seed's own same-work component.");

    var bounds = new[] { 1_000L, 5_000L, 20_000L, long.MaxValue };
    var names = new[] { "top 1k", "1k-5k", "5k-20k", "20k+" };
    var bucketOf = new int[requests.Count];
    for (var i = 0; i < requests.Count; i++)
    {
        var rank = index.TryGetRow(requests[i].Seeds[0], out var row) ? index.PopularityAt(row) : VectorIndex.Unknown;
        bucketOf[i] = rank == VectorIndex.Unknown || rank <= 0
            ? bounds.Length - 1
            : Array.FindIndex(bounds, b => rank <= b);
    }

    Console.WriteLine();
    Console.WriteLine($"{"seed popularity",-18}{"variant",-24}{"n",6}{"judged",8}{$"enjoy@{depth}",10}{$"feel@{depth}",9}{"poor",7}");
    Console.WriteLine(new string('-', 82));
    for (var b = 0; b < bounds.Length; b++)
    {
        var members = Enumerable.Range(0, requests.Count).Where(i => bucketOf[i] == b).ToList();
        if (members.Count == 0)
        {
            continue;
        }

        foreach (var row in judgedRows)
        {
            Console.WriteLine(
                $"{names[b],-18}{row.Name,-24}{members.Count,6}{Pct(members.Average(i => row.Judged[i])),8}" +
                $"{Num(Mean(members.Select(i => row.Enjoy[i]).ToArray())),10}" +
                $"{Num(Mean(members.Select(i => row.Feel[i]).ToArray())),9}" +
                $"{Pct(Mean(members.Select(i => row.Poor[i]).ToArray())),7}");
        }
    }

    Console.WriteLine();
    var queuePath = Path.Combine(artifactsDir, "eval", "judge-queue.tsv");
    if (queue.Count == 0)
    {
        Console.WriteLine("  every pick in this run is judged.");
    }
    else
    {
        // Merged with what is already waiting, so two runs over different variants build one queue.
        var waiting = new SortedSet<(long Seed, long Candidate)>(queue);
        if (File.Exists(queuePath))
        {
            foreach (var line in File.ReadLines(queuePath).Skip(1))
            {
                var cells = line.Split('\t');
                if (cells.Length >= 2
                    && long.TryParse(cells[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                    && long.TryParse(cells[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c))
                {
                    waiting.Add((s, c));
                }
            }
        }

        var text = new StringBuilder("seed_id\tcand_id\n");
        foreach (var (s, c) in waiting)
        {
            text.Append(s).Append('\t').Append(c).Append('\n');
        }

        File.WriteAllText(queuePath, text.ToString());
        Console.WriteLine($"  {queue.Count} unjudged pairs from this run; {waiting.Count} waiting in {queuePath}");
        Console.WriteLine("  judge them: python distribution/judge-pairs.py run");
    }

    if (judgedRows.Count > 1)
    {
        Console.WriteLine(
            $"  paired stats: python distribution/eval-compare.py {judgedRows[1].Name} {judgedRows[0].Name} judged-feel feel@{depth}");
        Console.WriteLine($"                (judged enjoy@{depth} for the enjoy scale)");
    }
}

/// <summary>
/// Does a pick feel like the seed, as opposed to being a title some crowd paired with it. These
/// columns and the relevance table above can disagree, and when they do the disagreement is the
/// finding: a variant that lifts nDCG while dropping demographic and format agreement is buying
/// crowd-endorsed titles that read nothing like what the reader asked for.
/// </summary>
void ReportFeel()
{
    Console.WriteLine();
    Console.WriteLine($"{"variant",-24}{"demo",9}{"format",9}{"house",9}{"era",9}{"tree",9}{"franchise",11}");
    Console.WriteLine(new string('-', 80));
    foreach (var row in rows)
    {
        if (row.Feel is not { } f)
        {
            continue;
        }

        Console.WriteLine(
            $"{row.Name,-24}{Pct(f.Demographic),9}{Pct(f.Format),9}{Pct(f.Publisher),9}" +
            $"{Num(f.Era),9}{Num(f.TagTree),9}{Pct(f.Franchise),11}");
    }

    Console.WriteLine();
    Console.WriteLine("  demo    : share of picks whose Audience Demographics tag a seed also carries.");
    Console.WriteLine("  format  : same for Work Info > Publication Medium / Page Layout (longstrip, web,");
    Console.WriteLine("            4-koma, doujinshi). A webtoon returned for a tankoubon seed is a miss");
    Console.WriteLine("            no relevance metric here can see.");
    Console.WriteLine("  house   : share sharing an original-language publisher with a seed. The English");
    Console.WriteLine("            licensor is excluded: it is a fact about a market, not about the work.");
    Console.WriteLine("  era     : mean decades between a pick and the nearest seed. LOWER is closer.");
    Console.WriteLine("  tree    : mean taxonomy distance from a pick's tags to the nearest seed tag,");
    Console.WriteLine("            through name_path. LOWER is closer. The only column that sees \"nearly");
    Console.WriteLine("            the same kind of thing\" when no tag matches exactly.");
    Console.WriteLine("  franchise: share of picks in a seed's own relationships_v2 component. This one is");
    Console.WriteLine("            a DEFECT rate - another volume of what you are reading - so LOWER is");
    Console.WriteLine("            better, unlike every other column here.");
    Console.WriteLine();
    Console.WriteLine("  Agreement is not the goal on its own: a variant returning only the seed's own");
    Console.WriteLine("  demographic scores 100% and recommends nothing new. Read these against nDCG and");
    Console.WriteLine("  pop, the same way the diversity columns in eval-reco.cs are read.");

    static string Pct(double v) => double.IsNaN(v) ? "-" : v.ToString("P0", CultureInfo.InvariantCulture);
    static string Num(double v) => double.IsNaN(v) ? "-" : v.ToString("F2", CultureInfo.InvariantCulture);
}

/// <summary>
/// The same metrics split by how famous the SEEDS are. A change that helps only where the crowd
/// graphs are dense is a different feature from one that helps everywhere, and the pooled mean
/// cannot tell them apart — the famous buckets carry most of the labels.
/// </summary>
void ReportStrata()
{
    var bounds = new[] { 1_000L, 5_000L, 20_000L, long.MaxValue };
    var names = new[] { "top 1k", "1k-5k", "5k-20k", "20k+" };

    var bucketOf = new int[requests.Count];
    for (var i = 0; i < requests.Count; i++)
    {
        var ranks = new List<double>();
        foreach (var seed in requests[i].Seeds)
        {
            if (index.TryGetRow(seed, out var row))
            {
                var rank = index.PopularityAt(row);
                if (rank != VectorIndex.Unknown && rank > 0)
                {
                    ranks.Add(rank);
                }
            }
        }

        var median = ranks.Count == 0 ? double.MaxValue : Median(ranks);
        bucketOf[i] = Array.FindIndex(bounds, b => median <= b) is var found and >= 0 ? found : bounds.Length - 1;
    }

    Console.WriteLine();
    Console.WriteLine($"{"seed popularity",-18}{"variant",-24}{"n",6}{$"R@{limit}",8}{$"nDCG@{limit}",10}{"MRR",8}");
    Console.WriteLine(new string('-', 74));
    for (var b = 0; b < bounds.Length; b++)
    {
        var members = Enumerable.Range(0, requests.Count).Where(i => bucketOf[i] == b).ToList();
        if (members.Count == 0)
        {
            continue;
        }

        foreach (var row in rows)
        {
            Console.WriteLine(
                $"{names[b],-18}{row.Name,-24}{members.Count,6}" +
                $"{members.Average(i => row.R40[i]),8:F3}{members.Average(i => row.Ndcg[i]),10:F3}" +
                $"{members.Average(i => row.Rr[i]),8:F3}");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"{"label popularity",-18}{"variant",-24}{"n",6}{$"R@{limit}",8}");
    Console.WriteLine(new string('-', 56));
    var targetNames = new[] { "top 1k", "1k-20k", "20k+" };
    for (var t = 0; t < TargetBounds.Length; t++)
    {
        foreach (var row in rows)
        {
            var defined = row.TargetRecall[t].Where(v => !double.IsNaN(v)).ToList();
            Console.WriteLine(
                $"{targetNames[t],-18}{row.Name,-24}{defined.Count,6}" +
                $"{(defined.Count == 0 ? "-" : defined.Average().ToString("F3", CultureInfo.InvariantCulture)),8}");
        }
    }

    Console.WriteLine();
    Console.WriteLine("  label popularity: recall of the labels in each popularity band, over the requests");
    Console.WriteLine("  that have a label there. A gain confined to the top band is fame, not relevance.");
}

// -------------------------------------------------------------------------------------------------
// The next-read grader
// -------------------------------------------------------------------------------------------------

/// <summary>
/// Loads what the next-read grader needs beyond the held-out slice: the rest of each graded
/// reader's list by status, how many reference readers list each title in any status, and which
/// titles have an anime. Reference readers are everyone outside the graded fold (outside this run's
/// requests when there is no fold) with at least --min-library finished in-index titles, so the
/// share is taken over the same kind of reader the requests are.
/// </summary>
NextData LoadNextData()
{
    var clock = Stopwatch.StartNew();
    var crossRef = CrossReference(dumpPath);
    var graded = requests.Select(r => r.User).ToHashSet();
    var lists = new Dictionary<int, ReaderLists>(graded.Count);
    var listed = new Dictionary<long, int>();
    var anime = new HashSet<long>();
    var reference = 0;

    static string SqliteSnapshotToken(string dbPath)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void MixFile(string p, int headerBytes)
        {
            if (!File.Exists(p))
            {
                sha.AppendData(Encoding.UTF8.GetBytes("missing|"));
                return;
            }

            var fi = new FileInfo(p);
            sha.AppendData(Encoding.UTF8.GetBytes($"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}|"));
            if (headerBytes > 0 && fi.Length > 0)
            {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buf = new byte[Math.Min(headerBytes, fi.Length)];
                var read = fs.Read(buf, 0, buf.Length);
                if (read > 0)
                {
                    sha.AppendData(buf.AsSpan(0, read));
                }
            }
        }

        MixFile(dbPath, 100);
        MixFile(dbPath + "-wal", 32);
        MixFile(dbPath + "-shm", 0);
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16];
    }

    static string IndexIdentityToken(VectorIndex idx)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buf = new byte[8];
        for (var r = 0; r < idx.Count; r++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buf, idx.IdAt(r));
            sha.AppendData(buf);
        }

        return $"{idx.Count}:{Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16]}";
    }

    static string GradedSetToken(HashSet<int> gradedSet, int fCount, int fIndex)
    {
        if (fCount > 0)
        {
            return $"fold:{fIndex}/{fCount}";
        }

        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buf = new byte[4];
        foreach (var uid in gradedSet.Order())
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf, uid);
            sha.AppendData(buf);
        }

        return $"users:{gradedSet.Count}:{Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16]}";
    }

    var evalDir = Path.Combine(artifactsDir, "eval");
    Directory.CreateDirectory(evalDir);
    var workSnap = SqliteSnapshotToken(workPath);
    var dumpSnap = SqliteSnapshotToken(dumpPath);
    var indexToken = IndexIdentityToken(index);
    var gradedToken = GradedSetToken(graded, foldCount, foldIndex);
    var foldTag = foldCount == 0 ? "all" : $"{string.Join(',', excludedFolds.Order())}/{foldCount}";
    var cacheKeyText = $"NXT2|{workSnap}|{dumpSnap}|{indexToken}|{foldTag}|{gradedToken}|{activeReserveSpec}|{minLibrary}";
    var cacheHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(cacheKeyText))).ToLowerInvariant()[..16];
    var cachePath = Path.Combine(evalDir, $"next-ref-cache-{cacheHash}.bin");

    var cacheHit = false;
    if (useNextCache && File.Exists(cachePath))
    {
        try
        {
            using var reader = new BinaryReader(new BufferedStream(File.OpenRead(cachePath), 1 << 18));
            if (reader.ReadInt32() == 0x4E585432) // NXT2
            {
                reference = reader.ReadInt32();
                var listedCount = reader.ReadInt32();
                for (var k = 0; k < listedCount; k++)
                {
                    listed[reader.ReadInt64()] = reader.ReadInt32();
                }

                var animeCount = reader.ReadInt32();
                for (var k = 0; k < animeCount; k++)
                {
                    anime.Add(reader.ReadInt64());
                }

                cacheHit = true;
            }
        }
        catch
        {
            listed.Clear();
            anime.Clear();
            reference = 0;
            cacheHit = false;
        }
    }

    if (cacheHit)
    {
        using var conn = new SqliteConnection($"Data Source={workPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        var gradedList = graded.Order().ToList();
        const int batchSize = 500;
        var entries = new List<(long Id, int Status)>();
        for (var offset = 0; offset < gradedList.Count; offset += batchSize)
        {
            var chunk = gradedList.Skip(offset).Take(batchSize).ToList();
            var inClause = string.Join(',', chunk);
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"""
                SELECT user_id, media_id,
                       CASE status WHEN 'COMPLETED' THEN 0 WHEN 'CURRENT' THEN 1 WHEN 'REPEATING' THEN 1
                                   WHEN 'PLANNING' THEN 2 WHEN 'PAUSED' THEN 3 WHEN 'DROPPED' THEN 4 ELSE 5 END
                FROM user_entry
                WHERE user_id IN ({inClause})
                ORDER BY user_id
                """;
            cmd.CommandTimeout = 300;
            using var reader = cmd.ExecuteReader();
            var current = -1;
            entries.Clear();
            while (reader.Read())
            {
                var user = (int)reader.GetInt64(0);
                if (user != current)
                {
                    if (current >= 0 && entries.Count > 0)
                    {
                        lists[current] = ReaderLists.From(entries);
                    }

                    entries.Clear();
                    current = user;
                }

                if (crossRef.TryGetValue(reader.GetInt64(1), out var id) && index.TryGetRow(id, out _))
                {
                    entries.Add((id, reader.GetInt32(2)));
                }
            }

            if (current >= 0 && entries.Count > 0)
            {
                lists[current] = ReaderLists.From(entries);
            }
        }
    }
    else
    {
        var current = -1;
        var entries = new List<(long Id, int Status)>();

        void Flush()
        {
            if (current >= 0 && entries.Count > 0)
            {
                if (graded.Contains(current))
                {
                    lists[current] = ReaderLists.From(entries);
                }

                var inRefFold = foldCount == 0 || !excludedFolds.Contains(UserFold.Of(current, foldCount));
                var inRefReserve = activeReserveParsed is not { } res || !UserReserve.IsReserved(current, res.Salt, res.Bps);
                if (!graded.Contains(current) && inRefFold && inRefReserve
                    && entries.Where(e => e.Status == ReaderLists.Completed).Select(e => e.Id).Distinct().Count() >= minLibrary)
                {
                    reference++;
                    foreach (var id in entries.Select(e => e.Id).Distinct())
                    {
                        listed[id] = listed.GetValueOrDefault(id) + 1;
                    }
                }
            }

            entries.Clear();
        }

        using (var conn = new SqliteConnection($"Data Source={workPath};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // The primary key is (user_id, media_id), so this order is the table's own.
            cmd.CommandText =
                """
                SELECT user_id, media_id,
                       CASE status WHEN 'COMPLETED' THEN 0 WHEN 'CURRENT' THEN 1 WHEN 'REPEATING' THEN 1
                                   WHEN 'PLANNING' THEN 2 WHEN 'PAUSED' THEN 3 WHEN 'DROPPED' THEN 4 ELSE 5 END
                FROM user_entry
                ORDER BY user_id
                """;
            cmd.CommandTimeout = 900;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var user = (int)reader.GetInt64(0);
                if (user != current)
                {
                    Flush();
                    current = user;
                }

                if (crossRef.TryGetValue(reader.GetInt64(1), out var id) && index.TryGetRow(id, out _))
                {
                    entries.Add((id, reader.GetInt32(2)));
                }
            }

            Flush();
        }

        using (var conn = new SqliteConnection($"Data Source={dumpPath};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id FROM series WHERE has_anime = 1 AND state = 'active'";
            cmd.CommandTimeout = 900;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                anime.Add(reader.GetInt64(0));
            }
        }

        if (useNextCache)
        {
            var tmpCache = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var writer = new BinaryWriter(new BufferedStream(File.Create(tmpCache), 1 << 18)))
                {
                    writer.Write(0x4E585432);
                    writer.Write(reference);
                    writer.Write(listed.Count);
                    foreach (var (id, count) in listed)
                    {
                        writer.Write(id);
                        writer.Write(count);
                    }

                    writer.Write(anime.Count);
                    foreach (var id in anime)
                    {
                        writer.Write(id);
                    }
                }

                File.Move(tmpCache, cachePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpCache)) File.Delete(tmpCache); } catch { }
                throw;
            }
        }
    }

    var missing = requests.Count(r => !lists.ContainsKey(r.User));
    if (missing > 0)
    {
        throw new InvalidOperationException($"{missing} graded readers have no list in {workPath}.");
    }

    var awareness = listed.ToDictionary(kv => kv.Key, kv => (double)kv.Value / Math.Max(1, reference));

    // The same shares the columns use, on disk, so a page from outside the panel (one real
    // library) can be read on the same scale.
    var shares = new StringBuilder("id\tlisted_share\treaders\n");
    foreach (var (id, count) in listed.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key))
    {
        shares.Append(id).Append('\t').Append(Csv((double)count / Math.Max(1, reference))).Append('\t')
            .Append(count).Append('\n');
    }

    var listedPath = Path.Combine(evalDir, "next-listed.tsv");
    var listedBytes = Encoding.UTF8.GetBytes(shares.ToString());
    File.WriteAllBytes(listedPath, listedBytes);
    var listedMeta = new System.Text.Json.Nodes.JsonObject
    {
        ["reserveSpec"] = activeReserveSpec,
        ["foldUsers"] = foldCount == 0 ? "all" : $"{foldIndex}/{foldCount}",
        ["requiredExcludedFolds"] = requiredExcludedFolds is not null ? requiredExcludedFoldsSpec : null,
        ["referenceReaders"] = reference,
        ["indexIdDigest"] = IndexIdDigest(),
        ["listedSha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(listedBytes)).ToLowerInvariant(),
    };
    File.WriteAllText(listedPath + ".json", listedMeta.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(
        $"next     : {reference} reference readers, {awareness.Count} titles on a list, " +
        $"{awareness.Values.Count(a => a >= householdShare)} household (listed by >= " +
        $"{householdShare:P0}), {anime.Count} with an anime ({clock.Elapsed.TotalSeconds:F1}s{(cacheHit ? ", cached ref" : string.Empty)})");
    return new NextData(awareness, Math.Max(2, reference), lists, anime, householdShare);
}

void ReportNext()
{
    static double MeanOf(IEnumerable<double> values)
    {
        var defined = values.Where(v => !double.IsNaN(v)).ToList();
        return defined.Count == 0 ? double.NaN : defined.Average();
    }

    static string Num(double v) => double.IsNaN(v) ? "-" : v.ToString("F3", CultureInfo.InvariantCulture);
    static string Pct(double v) => double.IsNaN(v) ? "-" : v.ToString("P1", CultureInfo.InvariantCulture);

    var scored = rows.Where(r => r.Next is not null).ToList();
    Console.WriteLine();
    Console.WriteLine("NEXT-READ GRADER, labels: does the page find what this reader went on to read or plans to read");
    Console.WriteLine(
        $"{"variant",-24}{$"nDCG@{limit}",9}{"tnDCG",8}{"nicheR",8}{"mainR",8}{"want",8}{"wantN",8}{"wantT",8}" +
        $"{$"plan@{pageSize}",9}{"planN",8}");
    Console.WriteLine(new string('-', 98));
    foreach (var row in scored)
    {
        var c = row.Next!.Columns;
        Console.WriteLine(
            $"{row.Name,-24}{Num(row.Ndcg.Average()),9}{Num(MeanOf(c["tndcg"])),8}{Num(MeanOf(c["nicher"])),8}" +
            $"{Num(MeanOf(c["mainr"])),8}{Num(MeanOf(c["want"])),8}{Num(MeanOf(c["wantn"])),8}{Num(MeanOf(c["wantt"])),8}" +
            $"{Num(MeanOf(c["plan"])),9}{Num(MeanOf(c["plann"])),8}");
    }

    Console.WriteLine();
    Console.WriteLine($"NEXT-READ GRADER, page: the top {pageSize} as the reader would meet them");
    Console.WriteLine(
        $"{"variant",-24}{"known",8}{"house",8}{"passed",8}{"hprec",8}{"above",8}{"anime",8}{"dropped",9}" +
        $"{"top1k",8}{"overlap",9}{"onshelf",9}");
    Console.WriteLine(new string('-', 107));
    foreach (var row in scored)
    {
        var c = row.Next!.Columns;
        Console.WriteLine(
            $"{row.Name,-24}{Pct(MeanOf(c["known"])),8}{Pct(MeanOf(c["house"])),8}{Pct(MeanOf(c["passed"])),8}" +
            $"{Pct(row.Next.HouseholdPrecision),8}{Pct(MeanOf(c["above"])),8}{Pct(MeanOf(c["anime"])),8}" +
            $"{Pct(MeanOf(c["dropped"])),9}{Pct(MeanOf(c["top1k"])),8}{Pct(MeanOf(c["overlap"])),9}" +
            $"{Pct(MeanOf(c["onshelf"])),9}");
    }

    if (!buildPages && requests.All(r => r.Positives.Count > 0))
    {
        var own = NextScorer.OwnLists(next!, index, requests, pageSize);
        Console.WriteLine(
            $"{"(readers' own lists)",-24}{Pct(own.Known),8}{Pct(own.House),8}{"-",8}{"-",8}{Pct(own.Above),8}" +
            $"{Pct(own.Anime),8}{"-",9}{Pct(own.Top1k),8}{Pct(own.Overlap),9}{"-",9}");
    }

    Console.WriteLine();
    Console.WriteLine("  Both tables are taken on the list as the app would show it: titles the reader is reading,");
    Console.WriteLine("  paused or finished outside the held-out slice are on their shelf and are removed first.");
    Console.WriteLine("  A title's `listed share` is the share of reference readers with it on their list in any");
    Console.WriteLine($"  status. Household = listed by at least {householdShare:P0} of them (--household).");
    Console.WriteLine($"  tnDCG   : nDCG@{limit} on the held-out finished titles with gain = how rarely the title is");
    Console.WriteLine("            listed (log scale, 0 for one everybody lists, 1 for one nobody else does), so");
    Console.WriteLine("            finding a reader's niche next read counts several times a megahit.");
    Console.WriteLine($"  nicheR  : recall@{limit} of the held-out titles less widely listed than the reader's median");
    Console.WriteLine("            seed; mainR is the other half. Fame alone moves mainR and leaves nicheR.");
    Console.WriteLine($"  want    : nDCG@{limit} over what the reader went on to choose: the held-out finished titles");
    Console.WriteLine("            and their plan-to-read list. wantN is the same with the rarity gain, wantT with");
    Console.WriteLine("            household titles taken out of the labels, so neither is earned by returning hits.");
    Console.WriteLine($"  plan    : nDCG@{pageSize} against the plan-to-read list alone, with the held-out titles removed");
    Console.WriteLine("            from the page as well. planN has the rarity gain.");
    Console.WriteLine($"  known   : mean listed share of the top {pageSize}: the part of the page a comparable reader");
    Console.WriteLine("            already has on a list. house is the share of the page that is household.");
    Console.WriteLine("  passed  : share of the page that is household AND on none of this reader's lists: famous");
    Console.WriteLine("            titles they have met and left alone. LOWER is better.");
    Console.WriteLine("  hprec   : of the household picks, the share this reader finished (held out) or plans to read.");
    Console.WriteLine("            Popular picks are fine when this is high.");
    Console.WriteLine("  above   : share of the page more widely listed than the reader's median seed. Their own");
    Console.WriteLine("            held-out titles sit near 50%; above that the page is more mainstream than they are.");
    Console.WriteLine("  anime   : share of the page with an anime adaptation. dropped: share the reader dropped.");
    Console.WriteLine($"  overlap : share of a reader's top {pageSize} that is also on another graded reader's, averaged over");
    Console.WriteLine("            pairs. The last row is what two readers' own finished lists share at that size.");
    Console.WriteLine($"  onshelf : share of the raw top {pageSize} that was on the reader's shelf already and was removed.");
    Console.WriteLine("  The last row is the same column measured on the readers' own held-out titles.");

    Console.WriteLine();
    Console.WriteLine("NEXT-READ LABEL DECOMPOSITION (held-out reads vs plan-to-read vs discovery-only)");
    Console.WriteLine(
        $"{"variant",-24}{"readN@40",9}{"readN@20",9}{"readN@10",9}{"wantN50",9}{"wantN",8}" +
        $"{"readNew",9}{"wantNew",9}{"affHit",8}{"passExp",9}{"short",7}");
    Console.WriteLine(new string('-', 110));
    foreach (var row in scored)
    {
        var c = row.Next!.Columns;
        Console.WriteLine(
            $"{row.Name,-24}{Num(MeanOf(c["readn"])),9}{Num(MeanOf(c["readn20"])),9}{Num(MeanOf(c["readn10"])),9}" +
            $"{Num(MeanOf(c["wantn50"])),9}{Num(MeanOf(c["wantn"])),8}" +
            $"{Num(MeanOf(c["readn_new"])),9}{Num(MeanOf(c["wantn_new"])),9}" +
            $"{Pct(MeanOf(c["aff_hit"])),8}{Pct(MeanOf(c["passed_exp"])),9}{Pct(MeanOf(c["shortage"])),7}");
    }

    // One row per graded reader, keyed like the CSVs, so a column can be split by the kind of shelf
    // after the run without scoring anything again. Every slice column is formed strictly from
    // visible seeds (never held-out targets).
    var keys = RequestKeys.Of(requests);
    var shelfHousehold = requests
        .Select(r => (double)r.Seeds.Count(next!.Household) / Math.Max(1, r.Seeds.Count))
        .ToArray();
    var hasManhwa = index.TryGetTypeId("manhwa", out var manhwaType);
    var hasManhua = index.TryGetTypeId("manhua", out var manhuaType);
    var hasRomance = index.TryGetGenreId("Romance", out var romanceGenre);
    var hasAction = index.TryGetGenreId("Action", out var actionGenre);
    var easeSeedSet = ReadEaseSeedIds(easePathOverride ?? Path.Combine(configDir, "ease-table.db"));

    var readers = new StringBuilder(
        "key\tseeds\theld_out\tplanned\tseed_household\tseed_median_listed\treader_cluster\t" +
        "manhwa_share\tmanhua_share\tromance_share\taction_share\trom_manhwa_seeds\tact_manhwa_seeds\t" +
        "ease_seed_cov\ttaste_seed_cov\tshelf_len\n");
    for (var i = 0; i < requests.Count; i++)
    {
        var req = requests[i];
        var shares = req.Seeds.Select(next!.AwarenessOf).Order().ToList();
        var nSeeds = Math.Max(1, req.Seeds.Count);
        int manhwaCnt = 0, manhuaCnt = 0, romCnt = 0, actCnt = 0, romManhwaCnt = 0, actManhwaCnt = 0;
        int easeCovCnt = 0, tasteCovCnt = 0;
        foreach (var sid in req.Seeds)
        {
            if (easeSeedSet.Contains(sid)) easeCovCnt++;
            if (!index.TryGetRow(sid, out var srow)) continue;
            if (index.HasTasteAt(srow)) tasteCovCnt++;
            var isManhwa = hasManhwa && index.TypeAt(srow) == manhwaType;
            var isManhua = hasManhua && index.TypeAt(srow) == manhuaType;
            if (isManhwa) manhwaCnt++;
            if (isManhua) manhuaCnt++;
            var genres = index.GenresAt(srow);
            var isRom = false;
            var isAct = false;
            for (var g = 0; g < genres.Length; g++)
            {
                if (hasRomance && genres[g] == romanceGenre) isRom = true;
                if (hasAction && genres[g] == actionGenre) isAct = true;
            }

            if (isRom) romCnt++;
            if (isAct) actCnt++;
            if (isRom && isManhwa) romManhwaCnt++;
            if (isAct && isManhwa) actManhwaCnt++;
        }

        var clusterId = UserReserve.ClusterToken(req.User);
        readers.Append(keys[i]).Append('\t').Append(req.Seeds.Count).Append('\t')
            .Append(req.Positives.Count).Append('\t')
            .Append(next.Lists[req.User].Planned.Count).Append('\t')
            .Append(Csv(shelfHousehold[i])).Append('\t')
            .Append(Csv(shares.Count == 0 ? 0 : shares[shares.Count / 2])).Append('\t')
            .Append(clusterId).Append('\t')
            .Append(Csv((double)manhwaCnt / nSeeds)).Append('\t')
            .Append(Csv((double)manhuaCnt / nSeeds)).Append('\t')
            .Append(Csv((double)romCnt / nSeeds)).Append('\t')
            .Append(Csv((double)actCnt / nSeeds)).Append('\t')
            .Append(romManhwaCnt).Append('\t')
            .Append(actManhwaCnt).Append('\t')
            .Append(Csv((double)easeCovCnt / nSeeds)).Append('\t')
            .Append(Csv((double)tasteCovCnt / nSeeds)).Append('\t')
            .Append(req.Seeds.Count).Append('\n');
    }

    File.WriteAllText(Path.Combine(artifactsDir, "eval", "next-readers.tsv"), readers.ToString());
    File.WriteAllText(Path.Combine(artifactsDir, "eval", "next-readers.requests.json"), requestDigest.Json());

    if (strata)
    {
        // Thirds of the readers by how much of their own shelf is household. A change can hold the
        // page for a mainstream reader and turn a niche reader's into a chart of hits, and the
        // pooled mean is mostly the first kind.
        var order = Enumerable.Range(0, requests.Count).OrderBy(i => shelfHousehold[i]).ToList();
        var third = Math.Max(1, order.Count / 3);
        var groups = new (string Name, List<int> Members)[]
        {
            ("niche shelf", order.Take(third).ToList()),
            ("middle", order.Skip(third).Take(order.Count - (2 * third)).ToList()),
            ("mainstream shelf", order.Skip(order.Count - third).ToList()),
        };

        Console.WriteLine();
        Console.WriteLine(
            $"{"shelf",-18}{"variant",-24}{"n",5}{"own",7}{"wantN",8}{"wantT",8}{"house",8}{"passed",8}{"above",8}{"overlap",9}");
        Console.WriteLine(new string('-', 103));
        foreach (var (name, members) in groups)
        {
            if (members.Count == 0)
            {
                continue;
            }

            var ownShare = members.Average(i => shelfHousehold[i]);
            foreach (var row in scored)
            {
                var c = row.Next!.Columns;
                Console.WriteLine(
                    $"{name,-18}{row.Name,-24}{members.Count,5}{Pct(ownShare),7}" +
                    $"{Num(MeanOf(members.Select(i => c["wantn"][i]))),8}{Num(MeanOf(members.Select(i => c["wantt"][i]))),8}" +
                    $"{Pct(MeanOf(members.Select(i => c["house"][i]))),8}{Pct(MeanOf(members.Select(i => c["passed"][i]))),8}" +
                    $"{Pct(MeanOf(members.Select(i => c["above"][i]))),8}{Pct(MeanOf(members.Select(i => c["overlap"][i]))),9}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("  shelf   : thirds of the readers by the household share of their own seeds (own).");
        Console.WriteLine("            Read house against own: a page far above it is more famous than the shelf.");
    }

    if (scored.Count > 1)
    {
        Console.WriteLine(
            $"  paired stats: python distribution/eval-compare.py {scored[1].Name} {scored[0].Name} next-wantn wantN");
        Console.WriteLine($"                (next-<column> for any of: {string.Join(", ", NextScorer.Metrics)})");
    }
}

// -------------------------------------------------------------------------------------------------
// Metrics
// -------------------------------------------------------------------------------------------------

/// <summary>
/// Recall capped by the window, not by the label count: a seed with 300 neighbours cannot have them
/// all inside a 40-result page, and dividing by 300 would score every variant near zero and hide the
/// difference between them.
/// </summary>
static double RecallAt(List<long> ids, Dictionary<long, double> positives, int k)
{
    var found = 0;
    for (var i = 0; i < Math.Min(k, ids.Count); i++)
    {
        if (positives.ContainsKey(ids[i]))
        {
            found++;
        }
    }

    return (double)found / Math.Min(k, positives.Count);
}

static double Ndcg(List<long> ids, Dictionary<long, double> positives, int k)
{
    var dcg = 0.0;
    for (var i = 0; i < Math.Min(k, ids.Count); i++)
    {
        if (positives.TryGetValue(ids[i], out var gain))
        {
            dcg += gain / Math.Log2(i + 2);
        }
    }

    var ideal = positives.Values
        .OrderByDescending(g => g)
        .Take(k)
        .Select((g, i) => g / Math.Log2(i + 2))
        .Sum();
    return ideal > 0 ? dcg / ideal : 0;
}

/// <summary>Round-trippable and culture-pinned, so a fit reads what the eval wrote.</summary>
static string Csv(double value) => value.ToString("R", CultureInfo.InvariantCulture);

static double Median(List<double> values)
{
    var sorted = values.Order().ToList();
    return sorted[sorted.Count / 2];
}

/// <summary>
/// Which folds an artifact was trained on, from its <c>meta.trainingFold</c> ("0,2,3" or "all").
/// Absent or "all" means it saw every reader, which is what every shipped artifact says today.
/// </summary>
// The builders record every fold but the held-out one, so the same k/n split recorded is exactly
// the other n-1 folds. A list from a different n can still hold graded readers: 1,2,3,4 from
// --fold-out 0/5 trains on readers that --fold-users 0/4 grades.
static bool HoldsOut(HashSet<int> trained, HashSet<int> excludedFolds, int foldCount) =>
    foldCount > 0 && trained.SetEquals(Enumerable.Range(0, foldCount).Where(f => !excludedFolds.Contains(f)));

static HashSet<int>? ReadTrainingFolds(string path)
{
    if (!File.Exists(path))
    {
        return null;
    }

    try
    {
        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'trainingFold'";
        if (cmd.ExecuteScalar()?.ToString() is not { Length: > 0 } value
            || value.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : -1)
            .Where(f => f >= 0)
            .ToHashSet();
    }
    catch (SqliteException)
    {
        // No meta table at all is an older artifact, not a fold claim.
        return null;
    }
}

static string FileSha256(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
}

/// <summary>Hashes of the dated cohort files a ranker was trained on (train-ranker.py), empty when it names none.</summary>
static string ReadTrainingCohorts(string path)
{
    using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT value FROM meta WHERE key = 'trainingCohorts'";
    return cmd.ExecuteScalar()?.ToString() ?? "";
}

static string? RankerPayloadSha256(string path)
{
    using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT payload FROM model WHERE id = 1";
    return cmd.ExecuteScalar() is byte[] blob
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(blob)).ToLowerInvariant()
        : null;
}

static string ReadReserveSpec(string path)
{
    if (!File.Exists(path))
    {
        return "none";
    }

    try
    {
        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'reserveSpec'";
        var value = cmd.ExecuteScalar()?.ToString()?.Trim();
        return string.IsNullOrEmpty(value) ? "none" : value;
    }
    catch (SqliteException)
    {
        return "none";
    }
}

static HashSet<long> ReadPairGraphNodeIds(string path)
{
    var set = new HashSet<long>();
    if (!File.Exists(path))
    {
        return set;
    }

    try
    {
        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT a_id FROM pair UNION SELECT b_id FROM pair";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            set.Add(r.GetInt64(0));
        }
    }
    catch (SqliteException)
    {
    }

    return set;
}

static HashSet<long> ReadEaseSeedIds(string path)
{
    var set = new HashSet<long>();
    if (!File.Exists(path))
    {
        return set;
    }

    try
    {
        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT seed_id FROM weight";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            set.Add(reader.GetInt64(0));
        }
    }
    catch (SqliteException)
    {
    }

    return set;
}

static IReadOnlyList<RankedRecommendationPick> SpreadCompact(IReadOnlyList<RankedRecommendationPick> ranked)
{
    const int franchiseSpacing = 8;
    if (ranked.Count < 2)
    {
        return ranked;
    }

    var pending = new LinkedList<RankedRecommendationPick>(ranked);
    var ordered = new List<RankedRecommendationPick>(ranked.Count);
    var lastPosition = new Dictionary<int, int>();

    while (pending.Count > 0)
    {
        LinkedListNode<RankedRecommendationPick>? chosen = null;
        LinkedListNode<RankedRecommendationPick>? fallback = null;
        for (var node = pending.First; node is not null; node = node.Next)
        {
            if (node.Value.LaneFloor > ordered.Count)
            {
                continue;
            }

            fallback ??= node;
            if (node.Value.FranchiseId is not { } franchise
                || !lastPosition.TryGetValue(franchise, out var last)
                || ordered.Count - last >= franchiseSpacing)
            {
                chosen = node;
                break;
            }
        }

        chosen ??= fallback ?? pending.First!;
        pending.Remove(chosen);
        if (chosen.Value.FranchiseId is { } chosenFranchise)
        {
            lastPosition[chosenFranchise] = ordered.Count;
        }

        ordered.Add(chosen.Value);
    }

    return ordered;
}

/// <summary>
/// Why a page-share table cannot be graded on these readers, or null when it can. A .db names its
/// readers in <c>meta.trainingFold</c> (<c>all</c>, or <c>readers k/n</c> for pages from one fold);
/// either format can carry <c>&lt;table&gt;.provenance.json</c>, written by
/// <c>eval-overlap.py table</c> and <c>build-page-share.py</c>, with the AniList ids whose pages made
/// it (<c>readerIds</c>) or the fold they came from (<c>foldUsers</c>).
/// </summary>
static string? CommonTableLeak(
    string path, HashSet<int> graded, string? requiredReserve = null, HashSet<int>? excludedFolds = null, int foldCount = 0)
{
    if (!File.Exists(path))
    {
        return $"no page-share table at {path}.";
    }

    string? trainingFold = null;
    string? tableReserve = null;
    var header = new byte[16];
    using (var stream = File.OpenRead(path))
    {
        stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
    }

    if (Encoding.ASCII.GetString(header).StartsWith("SQLite format 3", StringComparison.Ordinal))
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('trainingFold', 'reserveSpec')";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.GetString(0) == "trainingFold") trainingFold = r.GetString(1);
                else tableReserve = r.GetString(1);
            }
        }
        catch (SqliteException)
        {
            trainingFold = null;
        }

        if (string.Equals(trainingFold, "all", StringComparison.OrdinalIgnoreCase))
        {
            return $"the page-share table at {path} has meta.trainingFold 'all': its pages came from every reader, the graded ones included.";
        }
    }

    var foldUsers = trainingFold is not null && trainingFold.StartsWith("readers ", StringComparison.Ordinal)
        ? trainingFold["readers ".Length..]
        : null;
    var sidecar = path + ".provenance.json";
    if (File.Exists(sidecar))
    {
        var about = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(sidecar));
        tableReserve ??= about?["reserveSpec"]?.GetValue<string>();
        if (requiredReserve is not null && !string.Equals(tableReserve ?? "none", requiredReserve, StringComparison.Ordinal))
        {
            return $"the page-share table at {path} declares reserveSpec '{tableReserve ?? "none"}', expected '{requiredReserve}'.";
        }

        if (requiredReserve is not null && about?["artifactReserves"] is System.Text.Json.Nodes.JsonObject artRes)
        {
            foreach (var kv in artRes)
            {
                var val = kv.Value?.GetValue<string>();
                if (val is not null && val is not ("off" or "absent")
                    && !string.Equals(val, requiredReserve, StringComparison.Ordinal))
                {
                    return $"the page-share table at {path} used {kv.Key} artifact with reserveSpec '{val}', expected '{requiredReserve}'.";
                }
            }
        }

        if (foldCount > 0 && about?["artifactFolds"] is System.Text.Json.Nodes.JsonObject artFolds)
        {
            foreach (var kv in artFolds)
            {
                var val = kv.Value?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(val) || val is "off" or "absent")
                {
                    continue;
                }

                if (val.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    return $"the page-share table at {path} used {kv.Key} artifact with trainingFold 'all' (includes held-out folds).";
                }

                var parsedFolds = new HashSet<int>();
                var allInts = true;
                foreach (var tok in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f))
                    {
                        parsedFolds.Add(f);
                    }
                    else
                    {
                        allInts = false;
                        break;
                    }
                }

                if (!allInts || excludedFolds is null || !HoldsOut(parsedFolds, excludedFolds, foldCount))
                {
                    return $"the page-share table at {path} used {kv.Key} artifact trained on folds '{val}', which does not match held-out folds {string.Join(',', (excludedFolds ?? []).Order())}/{foldCount}.";
                }
            }
        }

        if (about?["readerIds"] is System.Text.Json.Nodes.JsonArray ids)
        {
            var shared = ids.Count(id => id is not null && graded.Contains(id.GetValue<int>()));
            return shared == 0
                ? null
                : $"{shared} of the {graded.Count} graded readers made pages for the page-share table at {path} ({Path.GetFileName(sidecar)}).";
        }

        foldUsers = about?["foldUsers"]?.GetValue<string>() ?? foldUsers;
    }
    else if (requiredReserve is not null && !string.Equals(tableReserve ?? "none", requiredReserve, StringComparison.Ordinal))
    {
        return $"the page-share table at {path} declares reserveSpec '{tableReserve ?? "none"}', expected '{requiredReserve}'.";
    }

    if (foldUsers?.Split('/') is [var k, var n]
        && int.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fold)
        && int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
        && count >= 2)
    {
        var shared = graded.Count(user => UserFold.Of(user, count) == fold);
        return shared == 0
            ? null
            : $"the page-share table at {path} came from readers of fold {fold}/{count}, which holds {shared} of the {graded.Count} graded readers.";
    }

    return $"nothing says which readers made the page-share table at {path}: it needs {Path.GetFileName(sidecar)} "
        + "listing them (eval-overlap.py table and build-page-share.py write it) or a .db from one fold of readers.";
}

/// <summary>AniList id to MangaBaka id, the same query and the same collision rule the fetchers use.</summary>
static Dictionary<long, long> CrossReference(string dumpPath)
{
    var map = new Dictionary<long, long>(150_000);
    using var conn = new SqliteConnection($"Data Source={dumpPath};Mode=ReadOnly;Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText =
        """
        SELECT source_anilist_id, id
        FROM series
        WHERE state = 'active' AND type != 'novel' AND source_anilist_id IS NOT NULL
        ORDER BY COALESCE(popularity_global_current, 2147483647)
        """;
    cmd.CommandTimeout = 600;
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
        // Ordered by popularity, so the first row to claim an AniList id wins — the same collision
        // rule fetch-coread-graph.cs uses, for the same reason.
        map.TryAdd(reader.GetInt64(0), reader.GetInt64(1));
    }

    return map;
}

/// <summary>
/// Which evaluation fold a reader belongs to. Deterministic across processes and machines, which
/// <c>HashCode.Combine</c> is not: .NET randomizes its seed per process, so using it here would put
/// the same reader in a different fold on every run and quietly destroy the held-out guarantee.
///
/// <para>
/// ANY TOOL THAT BUILDS A FOLD-LIMITED ARTIFACT MUST USE THIS EXACT FUNCTION. A builder that
/// partitions readers differently from the grader produces an artifact that trained on part of the
/// evaluation set while honestly reporting that it did not.
/// </para>
/// </summary>
file static class UserFold
{
    public static int Of(long userId, int folds)
    {
        // FNV-1a over the eight bytes of the id. Fixed constants, no framework randomization, and
        // well spread in the low bits, which is the half the modulo reads. AniList ids are dense
        // and sequential, so taking the id modulo the fold count directly would correlate a fold
        // with signup date.
        var hash = 2166136261u;
        var value = (ulong)userId;
        for (var i = 0; i < 8; i++)
        {
            hash = (hash ^ (byte)(value >> (i * 8))) * 16777619u;
        }

        return (int)(hash % (uint)folds);
    }
}

/// <summary>
/// Outer test-reader reserve partition. MUST stay byte-identical to <c>user_partition.py</c> and
/// the artifact builders.
/// </summary>
file static class UserReserve
{
    public const string DefaultSpec = "maki-reserve-v2:1500";

    public static bool TryParse(string? raw, out (string Salt, int Bps)? parsed, out string normalized)
    {
        parsed = null;
        normalized = "none";
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0 || s.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (s.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            s = DefaultSpec;
        }

        var colon = s.IndexOf(':');
        if (colon <= 0 || colon == s.Length - 1)
        {
            return false;
        }

        var salt = s[..colon];
        foreach (var ch in salt)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            {
                return false;
            }
        }

        if (!int.TryParse(s[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bps)
            || bps < 1 || bps > 9999)
        {
            return false;
        }

        parsed = (salt, bps);
        normalized = $"{salt}:{bps.ToString(CultureInfo.InvariantCulture)}";
        return true;
    }

    public static bool IsReserved(long userId, string salt, int bps)
    {
        var payload = Encoding.UTF8.GetBytes($"{salt}:{userId.ToString(CultureInfo.InvariantCulture)}");
        var hash = 2166136261u;
        foreach (var b in payload)
        {
            hash = (hash ^ b) * 16777619u;
        }

        return (hash % 10000u) < (uint)bps;
    }

    /// <summary>Opaque deterministic cluster key joining COMPLETED and CURRENT shelves for one reader without exposing raw user IDs.</summary>
    public static string ClusterToken(long userId)
    {
        var payload = Encoding.UTF8.GetBytes($"maki-cluster-v1:{userId.ToString(CultureInfo.InvariantCulture)}");
        var hash = 14695981039346656037UL;
        foreach (var b in payload)
        {
            hash = (hash ^ b) * 1099511628211UL;
        }

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }
}

/// <param name="Demographic">
/// Share of picks carrying a demographic that any seed also carries. Undefined (NaN) when no pick
/// has one at all, which is a coverage fact rather than a score of zero.
/// </param>
/// <param name="TagTree">
/// Mean taxonomy distance from a pick's tags to the seeds' tags: for every tag the pick carries,
/// the shortest path through the <c>name_path</c> tree to the nearest seed tag, averaged. LOWER is
/// closer. This is the one column here that sees "nearly the same kind of thing" when nothing
/// matches exactly, which is exactly what an exact-id tag cosine cannot.
/// </param>
/// <param name="Franchise">
/// Share of picks sitting in the same <c>relationships_v2</c> component as a seed. This one is a
/// DEFECT rate, not an agreement rate: recommending volume two of what you are reading is the
/// failure mode, so lower is better and it is the only column here read in that direction.
/// </param>
file readonly record struct FeelRow(
    double Demographic, double Format, double Publisher, double Era, double TagTree, double Franchise);

/// <summary>
/// The "does it FEEL like the seed" side of the measurement, which no relevance metric can see.
/// nDCG asks whether a crowd paired these two titles; these columns ask whether the pick is the same
/// KIND of thing - same demographic, same format, same house, same era, near in the tag taxonomy,
/// and not simply another volume of the seed.
///
/// <para>
/// Built from the dump rather than the vector index because none of it is indexed: there is no
/// demographic column, no format column and no magazine column in the schema at all. Demographic
/// lives only under the <c>Audience Demographics</c> tag root and format only under
/// <c>Work Info</c>, which is why this reads <c>tags_v2</c> directly.
/// </para>
///
/// <para>
/// Opt-in behind <c>--feel</c> because it costs a full dump scan, and a sweep runs the harness
/// dozens of times.
/// </para>
/// </summary>
file sealed class FeelIndex
{
    private const string DemographicRoot = "Audience Demographics";
    private const string MediumPrefix = "Work Info > Publication Medium";
    private const string LayoutPrefix = "Work Info > Page Layout";

    private readonly VectorIndex _index;
    private readonly Dictionary<int, int[]> _tagPath;
    private readonly HashSet<int> _demographicTags;
    private readonly HashSet<int> _formatTags;
    private readonly Dictionary<long, int[]> _publishers;
    private readonly Dictionary<long, int> _decade;


    private FeelIndex(
        VectorIndex index, Dictionary<int, int[]> tagPath, HashSet<int> demographicTags,
        HashSet<int> formatTags, Dictionary<long, int[]> publishers, Dictionary<long, int> decade)
    {
        _index = index;
        _tagPath = tagPath;
        _demographicTags = demographicTags;
        _formatTags = formatTags;
        _publishers = publishers;
        _decade = decade;
    }

    public static FeelIndex Build(string dumpPath, VectorIndex index)
    {
        var clock = Stopwatch.StartNew();
        var segments = new Dictionary<string, int>(StringComparer.Ordinal);
        var tagPath = new Dictionary<int, int[]>(2600);
        var demographicTags = new HashSet<int>();
        var formatTags = new HashSet<int>();
        var publisherIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var publishers = new Dictionary<long, int[]>(index.Count);
        var decade = new Dictionary<long, int>(index.Count);

        using var conn = new SqliteConnection($"Data Source={dumpPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT id, tags_v2, publishers, published_start_date, published_start_date_is_estimated,
                   year
            FROM series
            WHERE state = 'active' AND rating IS NOT NULL AND type != 'novel'
            """;
        cmd.CommandTimeout = 900;
        using var reader = cmd.ExecuteReader();

        var rows = 0;
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            rows++;
            if (rows % 20_000 == 0)
            {
                Console.Write($"\r  feel index: {rows:N0} rows   ");
            }

            // The taxonomy is global, so it is collected from every row even when the series itself
            // is not in the index: a rare tag might only ever appear on unindexed titles, and a
            // missing path silently reads as distance zero.
            if (!reader.IsDBNull(1))
            {
                CollectTags(reader.GetString(1), segments, tagPath, demographicTags, formatTags);
            }

            if (!index.TryGetRow(id, out _))
            {
                continue;
            }

            if (!reader.IsDBNull(2) && CollectPublishers(reader.GetString(2), publisherIds) is { Length: > 0 } houses)
            {
                publishers[id] = houses;
            }

            // A confirmed start date wins; 54% of them are flagged estimated, and for those `year`
            // is the same guess with less precision, so it is used rather than dropping the row.
            // Decade granularity absorbs most of the error either way.
            var estimated = !reader.IsDBNull(4) && reader.GetInt64(4) != 0;
            int? startYear = !estimated && !reader.IsDBNull(3)
                && int.TryParse(reader.GetString(3).AsSpan(0, Math.Min(4, reader.GetString(3).Length)),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : reader.IsDBNull(5) ? null : (int)reader.GetInt64(5);

            // 1021 and 2054 both appear in this column. A decade outside the medium's existence is
            // dirt, and averaging it in would move the median by decades.
            if (startYear is >= 1900 and <= 2030)
            {
                decade[id] = startYear.Value / 10;
            }
        }

        Console.Write("\r".PadRight(48) + "\r");

        Console.WriteLine(
            $"feel     : {tagPath.Count} tags ({demographicTags.Count} demographic, {formatTags.Count} format), " +
            $"{publishers.Count:N0} with a house, {decade.Count:N0} dated ({clock.Elapsed.TotalSeconds:F0}s)");

        return new FeelIndex(index, tagPath, demographicTags, formatTags, publishers, decade);
    }

    public FeelRow Measure(IReadOnlyList<long> seeds, IReadOnlyList<long> picks)
    {
        if (picks.Count == 0)
        {
            return new FeelRow(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
        }

        var seedDemographic = new HashSet<int>();
        var seedFormat = new HashSet<int>();
        var seedHouses = new HashSet<int>();
        var seedDecades = new List<int>();
        var seedTags = new List<int>();
        var seedFranchises = new HashSet<int>();

        foreach (var seed in seeds)
        {
            foreach (var tag in TagsOf(seed))
            {
                if (_demographicTags.Contains(tag))
                {
                    seedDemographic.Add(tag);
                }

                if (_formatTags.Contains(tag))
                {
                    seedFormat.Add(tag);
                }

                seedTags.Add(tag);
            }

            if (_publishers.TryGetValue(seed, out var houses))
            {
                seedHouses.UnionWith(houses);
            }

            if (_decade.TryGetValue(seed, out var d))
            {
                seedDecades.Add(d);
            }

            // FranchiseAt, not a second union-find here: the column the ranker collapses on IS the
            // definition this metric has to measure, or a fix could move one and not the other.
            if (_index.TryGetRow(seed, out var seedRow)
                && _index.FranchiseAt(seedRow) != VectorIndex.Unknown)
            {
                seedFranchises.Add(_index.FranchiseAt(seedRow));
            }
        }

        var demoHit = 0;
        var demoSeen = 0;
        var fmtHit = 0;
        var fmtSeen = 0;
        var pubHit = 0;
        var pubSeen = 0;
        var eraGaps = new List<double>();
        var treeSum = 0.0;
        var treeSeen = 0;
        var franchiseHit = 0;

        foreach (var pick in picks)
        {
            var pickTags = TagsOf(pick);
            var hasDemographic = false;
            var demoMatch = false;
            var hasFormat = false;
            var formatMatch = false;
            var distanceSum = 0.0;
            var distanceCount = 0;

            foreach (var tag in pickTags)
            {
                if (_demographicTags.Contains(tag))
                {
                    hasDemographic = true;
                    demoMatch |= seedDemographic.Contains(tag);
                }

                if (_formatTags.Contains(tag))
                {
                    hasFormat = true;
                    formatMatch |= seedFormat.Contains(tag);
                }

                if (seedTags.Count > 0 && _tagPath.TryGetValue(tag, out var path))
                {
                    var nearest = int.MaxValue;
                    foreach (var seedTag in seedTags)
                    {
                        if (_tagPath.TryGetValue(seedTag, out var seedPath))
                        {
                            nearest = Math.Min(nearest, Distance(path, seedPath));
                        }
                    }

                    if (nearest != int.MaxValue)
                    {
                        distanceSum += nearest;
                        distanceCount++;
                    }
                }
            }

            if (hasDemographic)
            {
                demoSeen++;
                if (demoMatch)
                {
                    demoHit++;
                }
            }

            if (hasFormat)
            {
                fmtSeen++;
                if (formatMatch)
                {
                    fmtHit++;
                }
            }

            if (_publishers.TryGetValue(pick, out var pickHouses) && seedHouses.Count > 0)
            {
                pubSeen++;
                if (pickHouses.Any(seedHouses.Contains))
                {
                    pubHit++;
                }
            }

            if (_decade.TryGetValue(pick, out var pickDecade) && seedDecades.Count > 0)
            {
                eraGaps.Add(seedDecades.Min(d => Math.Abs(d - pickDecade)));
            }

            if (distanceCount > 0)
            {
                treeSum += distanceSum / distanceCount;
                treeSeen++;
            }

            if (_index.TryGetRow(pick, out var pickRow)
                && _index.FranchiseAt(pickRow) is var pickFranchise and not VectorIndex.Unknown
                && seedFranchises.Contains(pickFranchise))
            {
                franchiseHit++;
            }
        }

        return new FeelRow(
            demoSeen == 0 ? double.NaN : (double)demoHit / demoSeen,
            fmtSeen == 0 ? double.NaN : (double)fmtHit / fmtSeen,
            pubSeen == 0 ? double.NaN : (double)pubHit / pubSeen,
            eraGaps.Count == 0 ? double.NaN : eraGaps.Average(),
            treeSeen == 0 ? double.NaN : treeSum / treeSeen,
            (double)franchiseHit / picks.Count);
    }

    private List<int> TagsOf(long id)
    {
        var tags = new List<int>();
        if (_index.TryGetRow(id, out var row))
        {
            foreach (var (tagId, _) in TagMath.Unpack(_index.TagsAt(row)))
            {
                tags.Add(tagId);
            }
        }

        return tags;
    }

    /// <summary>
    /// Shortest path through the taxonomy: down from each node to their lowest common ancestor and
    /// back up. Two siblings are 2 apart, a parent and child 1, the same node 0, and two tags under
    /// different roots are the sum of their depths.
    /// </summary>
    private static int Distance(int[] a, int[] b)
    {
        var common = 0;
        while (common < a.Length && common < b.Length && a[common] == b[common])
        {
            common++;
        }

        return a.Length + b.Length - (2 * common);
    }

    private static void CollectTags(
        string json, Dictionary<string, int> segments, Dictionary<int, int[]> tagPath,
        HashSet<int> demographicTags, HashSet<int> formatTags)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var tag in doc.RootElement.EnumerateArray())
            {
                if (tag.ValueKind != JsonValueKind.Object
                    || !tag.TryGetProperty("id", out var idElement)
                    || !idElement.TryGetInt32(out var tagId)
                    || tagPath.ContainsKey(tagId)
                    || !tag.TryGetProperty("name_path", out var pathElement)
                    || pathElement.GetString() is not { Length: > 0 } path)
                {
                    continue;
                }

                var parts = path.Split(" > ", StringSplitOptions.TrimEntries);
                var encoded = new int[parts.Length];
                for (var i = 0; i < parts.Length; i++)
                {
                    // Interned by PREFIX, not by segment name, so "Themes > Sports" and
                    // "Activities > Sports" do not collapse into one node.
                    var prefix = string.Join(" > ", parts, 0, i + 1);
                    if (!segments.TryGetValue(prefix, out var code))
                    {
                        segments[prefix] = code = segments.Count;
                    }

                    encoded[i] = code;
                }

                tagPath[tagId] = encoded;

                if (path.StartsWith(DemographicRoot, StringComparison.Ordinal))
                {
                    demographicTags.Add(tagId);
                }
                else if (path.StartsWith(MediumPrefix, StringComparison.Ordinal)
                    || path.StartsWith(LayoutPrefix, StringComparison.Ordinal))
                {
                    formatTags.Add(tagId);
                }
            }
        }
    }

    /// <summary>
    /// Original-language houses only. The English column is a licensing fact about a market, not
    /// about the work: Yen Press publishing two titles says nothing about whether they feel alike,
    /// whereas both running in Afternoon says quite a lot.
    /// </summary>
    private static int[] CollectPublishers(string json, Dictionary<string, int> ids)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var found = new List<int>();
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("type", out var type)
                    || !string.Equals(type.GetString(), "Original", StringComparison.OrdinalIgnoreCase)
                    || !entry.TryGetProperty("name", out var name)
                    || name.GetString() is not { Length: > 0 } house)
                {
                    continue;
                }

                if (!ids.TryGetValue(house, out var code))
                {
                    ids[house] = code = ids.Count;
                }

                found.Add(code);
            }

            return found.Distinct().ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <param name="Scores">
/// Seed weights derived from the reader's own AniList scores, or null when they scored nothing. Only
/// a variant carrying <c>seedweights=score</c> uses them, which is what makes the weighting itself
/// measurable rather than assumed.
/// </param>
/// <param name="Avoid">
/// Titles from this reader's SEED slice that they scored well under their own mean, at the same
/// strength the app derives from a low rating. Null unless --negatives.
/// </param>
/// <param name="Negatives">
/// Titles from this reader's HELD-OUT slice that they scored the same way: what a working avoid
/// channel should push out of the top 40. Empty unless --negatives.
/// </param>
/// <summary>
/// A fingerprint of the ordered request set a result was scored on: each request's reader and key,
/// in order, plus the label set, shelf kind, split, fold and holdout. eval-next-gates.py pairs two
/// result files only when these match.
/// </summary>
file sealed record RequestDigest(
    string Digest, int Count, string Mode, string Labels, string Shelf, string Split, string Fold, double Holdout,
    string Reserve = "none", bool AppParity = false, int Limit = 40, int PageSize = 20)
{
    public static RequestDigest Of(
        IReadOnlyList<Request> requests, string mode, string labels, string shelf, string split, string fold,
        double holdout, string? panel, string reserve = "none", bool appParity = false, int limit = 40, int pageSize = 20)
    {
        var context = panel is not null ? $"panel={Path.GetFileName(panel)}" : $"mode={mode};labels={labels}";
        var text = new StringBuilder(context)
            .Append(";shelf=").Append(shelf).Append(";split=").Append(split).Append(";fold=").Append(fold)
            .Append(";reserve=").Append(reserve).Append(";parity=").Append(appParity ? '1' : '0')
            .Append(";limit=").Append(limit).Append(";page=").Append(pageSize)
            .Append(";holdout=").Append(holdout.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        var keys = RequestKeys.Of(requests);
        for (var i = 0; i < requests.Count; i++)
        {
            text.Append(requests[i].User).Append(':').Append(keys[i]).Append(':');
            var first = true;
            foreach (var pid in requests[i].Positives.Keys.Order())
            {
                if (!first) text.Append(',');
                text.Append(pid);
                first = false;
            }

            if (requests[i].MaxPublishDate is { } maxPub)
            {
                text.Append("|pub=").Append(maxPub.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }

            if (requests[i].ExplicitExclude is { } expExc)
            {
                text.Append("|exc=");
                var firstExc = true;
                foreach (var eid in expExc.Order())
                {
                    if (!firstExc) text.Append(',');
                    text.Append(eid);
                    firstExc = false;
                }
            }

            if (requests[i].Candidates is { } candidates)
            {
                text.Append("|only=").AppendJoin(',', candidates.Order());
            }

            var isTemporal = requests[i].MaxPublishDate is not null || requests[i].ExplicitExclude is not null;
            if (isTemporal && requests[i].Scores is { Count: > 0 } reqScores)
            {
                text.Append("|sc=");
                var firstSc = true;
                foreach (var kv in reqScores.OrderBy(k => k.Key))
                {
                    if (!firstSc) text.Append(',');
                    text.Append(kv.Key).Append(':').Append(kv.Value.ToString("R", CultureInfo.InvariantCulture));
                    firstSc = false;
                }
            }

            if (requests[i].SeedDates is { } dates)
            {
                text.Append("|cut=").Append(requests[i].Cutoff!.Value.DayNumber).Append("|dates=")
                    .AppendJoin(',', dates.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value.DayNumber}"));
                foreach (var (name, ids) in new[] { ("tracker", requests[i].Tracker), ("undated", requests[i].Undated) })
                {
                    if (ids.Count > 0) text.Append('|').Append(name).Append('=').AppendJoin(',', ids.Order());
                }
            }

            if (requests[i] is { FilterTypes: not null } or { FilterStatuses: not null } or { FilterYearMin: not null })
            {
                text.Append("|filter=").AppendJoin(',', requests[i].FilterTypes ?? []).Append(':')
                    .AppendJoin(',', requests[i].FilterStatuses ?? []).Append(':').Append(requests[i].FilterYearMin);
            }

            if (requests[i].FilterGenres is { } genres)
            {
                text.Append("|genres=").AppendJoin(',', genres);
            }

            if (requests[i] is { Seeded: true } or { FilterTag: not null } or { PoolDepth: not null })
            {
                text.Append("|row=").Append(requests[i].FilterTag).Append(':').Append(requests[i].PoolDepth)
                    .Append(requests[i].Seeded ? "" : ":unseeded");
            }

            text.Append('\n');
        }

        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return new RequestDigest(
            Convert.ToHexString(hash).ToLowerInvariant(), requests.Count, mode, labels, shelf, split, fold, holdout,
            reserve, appParity, limit, pageSize);
    }

    public string Json(string? runId = null)
    {
        var obj = new System.Text.Json.Nodes.JsonObject
        {
            ["digest"] = Digest,
            ["requests"] = Count,
            ["mode"] = Mode,
            ["labels"] = Labels,
            ["shelfStatus"] = Shelf,
            ["split"] = Split,
            ["fold"] = Fold,
            ["reserveSpec"] = Reserve,
            ["appParity"] = AppParity,
            ["limit"] = Limit,
            ["pageSize"] = PageSize,
            ["holdout"] = Holdout,
        };
        if (!string.IsNullOrWhiteSpace(runId))
        {
            obj["runId"] = runId;
        }

        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

file static class RequestKeys
{
    /// <summary>
    /// One stable number per request: the seed id for a single seed, an FNV-1a hash of the seed
    /// list otherwise. A repeat inside one run takes the next free number, so every row keeps a
    /// distinct key and the same request list always produces the same keys.
    /// </summary>
    public static long[] Of(IReadOnlyList<Request> requests)
    {
        var taken = new HashSet<long>();
        var keys = new long[requests.Count];
        for (var i = 0; i < requests.Count; i++)
        {
            var seeds = requests[i].Seeds;
            var key = seeds.Count == 1 ? seeds[0] : Hash(seeds);
            while (!taken.Add(key))
            {
                key++;
            }

            keys[i] = key;
        }

        return keys;
    }

    private static long Hash(IReadOnlyList<long> seeds)
    {
        var hash = 14695981039346656037UL;
        foreach (var seed in seeds.Order())
        {
            for (var shift = 0; shift < 64; shift += 8)
            {
                hash = (hash ^ (byte)(seed >> shift)) * 1099511628211UL;
            }
        }

        return (long)(hash >> 1);
    }
}

/// <summary>
/// Writes <c>--dump-pool</c>: one float32 record per scored candidate (the fields of <see cref="Columns"/>
/// in order), a text sidecar naming each request's seeds/labels/picks, a per-request shelf-context CSV,
/// and a metadata JSON recording vocabularies and artifact lineage.
/// </summary>
file sealed class PoolDump : IDisposable
{
    public const string Columns =
        "request,id,label,route,poprank,score,semantic,genre,tag,author,quality,graph,coread,taste,distinct,avoid,ease,avoidtag,pct," +
        "has_feel,has_taste,has_ease,has_coread,has_graph,year,chapters,type_id,status_id,pageshare_term,demote_term";

    private readonly BinaryWriter _rows;
    private readonly StreamWriter _requests;
    private readonly StreamWriter _context;
    private readonly VectorIndex _index;
    private readonly HashSet<long>? _easeSeeds;
    private readonly HashSet<long>? _coReadNodes;
    private readonly HashSet<long>? _graphNodes;
    private readonly byte _mangaType;
    private readonly byte _manhwaType;
    private readonly byte _manhuaType;
    private readonly bool _hasMangaType;
    private readonly bool _hasManhwaType;
    private readonly bool _hasManhuaType;

    public PoolDump(
        string path,
        VectorIndex index,
        HashSet<long>? easeSeeds = null,
        HashSet<long>? coReadNodes = null,
        HashSet<long>? graphNodes = null,
        System.Text.Json.Nodes.JsonObject? meta = null)
    {
        _index = index;
        _easeSeeds = easeSeeds;
        _coReadNodes = coReadNodes;
        _graphNodes = graphNodes;
        _hasMangaType = index.TryGetTypeId("manga", out _mangaType);
        _hasManhwaType = index.TryGetTypeId("manhwa", out _manhwaType);
        _hasManhuaType = index.TryGetTypeId("manhua", out _manhuaType);
        _rows = new BinaryWriter(new BufferedStream(File.Create(path), 1 << 20));
        _requests = new StreamWriter(path + ".requests.csv");
        _requests.WriteLine("request,kind,position,id,poprank,weight,reason");
        _context = new StreamWriter(path + ".context.csv");
        _context.WriteLine(
            "request,user,shelf_size,seed_feel_cov,seed_taste_cov,seed_ease_cov,seed_coread_cov,seed_graph_cov," +
            "seed_manga_share,seed_manhwa_share,seed_manhua_share,seed_median_year,n_positives");
        File.WriteAllText(path + ".columns", Columns);
        if (meta is not null)
        {
            File.WriteAllText(
                path + ".meta.json",
                meta.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private void WriteRowsAndContext(int request, Request source, IReadOnlyDictionary<long, double>? seedWeights, List<EmbeddingMath.CandidateFeatures> features)
    {
        foreach (var f in features)
        {
            var av = f.AvailabilityFlags;
            ReadOnlySpan<float> row =
            [
                request, f.Id, source.Positives.ContainsKey(f.Id) ? 1 : 0, f.Route, f.PopularityRank,
                (float)f.Score, (float)f.Semantic, (float)f.Genre, (float)f.Tag, (float)f.Author,
                (float)f.Quality, (float)f.Graph, (float)f.CoRead, (float)f.Taste, (float)f.Distinct,
                (float)f.Avoid, (float)f.Ease, (float)f.AvoidTag, (float)f.Percentile,
                (av & EmbeddingMath.AvailFeel) != 0 ? 1f : 0f,
                (av & EmbeddingMath.AvailTaste) != 0 ? 1f : 0f,
                (av & EmbeddingMath.AvailEase) != 0 ? 1f : 0f,
                (av & EmbeddingMath.AvailCoRead) != 0 ? 1f : 0f,
                (av & EmbeddingMath.AvailGraph) != 0 ? 1f : 0f,
                f.Year, f.Chapters, f.TypeId, f.StatusId, (float)f.PageShareTerm, (float)f.DemoteTerm,
            ];
            _rows.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(row));
        }

        double totalW = 0, feelW = 0, tasteW = 0, easeW = 0, coReadW = 0, graphW = 0;
        double mangaW = 0, manhwaW = 0, manhuaW = 0;
        var years = new List<int>(source.Seeds.Count);
        foreach (var sid in source.Seeds)
        {
            var w = seedWeights?.GetValueOrDefault(sid, 1.0) ?? 1.0;
            if (w <= 0) continue;
            totalW += w;
            if (_easeSeeds is not null && _easeSeeds.Contains(sid)) easeW += w;
            if (_coReadNodes is not null && _coReadNodes.Contains(sid)) coReadW += w;
            if (_graphNodes is not null && _graphNodes.Contains(sid)) graphW += w;
            if (_index.TryGetRow(sid, out var row))
            {
                if (_index.HasFeelAt(row)) feelW += w;
                if (_index.HasTasteAt(row)) tasteW += w;
                var ty = _index.TypeAt(row);
                if (_hasMangaType && ty == _mangaType) mangaW += w;
                if (_hasManhwaType && ty == _manhwaType) manhwaW += w;
                if (_hasManhuaType && ty == _manhuaType) manhuaW += w;
                var y = _index.YearAt(row);
                if (y > 0) years.Add(y);
            }
        }

        double denom = totalW > 0 ? totalW : 1.0;
        int medYear = 0;
        if (years.Count > 0)
        {
            years.Sort();
            medYear = years[years.Count / 2];
        }

        _context.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{request},{source.User},{source.Seeds.Count},{feelW / denom:F4},{tasteW / denom:F4},{easeW / denom:F4}," +
            $"{coReadW / denom:F4},{graphW / denom:F4},{mangaW / denom:F4},{manhwaW / denom:F4},{manhuaW / denom:F4}," +
            $"{medYear},{source.Positives.Count}"));
    }

    public void Write(
        int request, Request source, IReadOnlyDictionary<long, double>? seedWeights,
        List<EmbeddingMath.CandidateFeatures> features,
        IReadOnlyList<MangaBakaRecommendation> picks, Func<long, long> rankOf)
    {
        WriteRowsAndContext(request, source, seedWeights, features);

        void Line(string kind, int position, long id, double weight, string reason)
        {
            var rank = rankOf(id);
            _requests.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{request},{kind},{position},{id},{(rank == long.MaxValue ? 0 : rank)},{weight:R},{reason}"));
        }

        for (var s = 0; s < source.Seeds.Count; s++)
        {
            Line("seed", s, source.Seeds[s], seedWeights?.GetValueOrDefault(source.Seeds[s], 1.0) ?? 1.0, string.Empty);
        }

        var l = 0;
        foreach (var (id, gain) in source.Positives)
        {
            Line("label", l++, id, gain, string.Empty);
        }

        for (var p = 0; p < picks.Count; p++)
        {
            var pick = picks[p];
            var reason = pick.BecauseOfTitle is not null ? "feels"
                : pick.AuthorMatch ? "author"
                : pick.CoRead && pick.CoReadWithTitle is not null ? "fans"
                : pick.CoRead ? "readers"
                : pick.CoRecommended ? "votes"
                : pick.TasteMatch ? "taste"
                : "similar";
            Line("pick", p, long.Parse(pick.ProviderId, CultureInfo.InvariantCulture), 0, reason);
        }
    }

    public void WriteCompact(
        int request, Request source, IReadOnlyDictionary<long, double>? seedWeights,
        List<EmbeddingMath.CandidateFeatures> features,
        IReadOnlyList<RankedRecommendationPick> picks, Func<long, long> rankOf)
    {
        WriteRowsAndContext(request, source, seedWeights, features);

        void Line(string kind, int position, long id, double weight, string reason)
        {
            var rank = rankOf(id);
            _requests.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{request},{kind},{position},{id},{(rank == long.MaxValue ? 0 : rank)},{weight:R},{reason}"));
        }

        for (var s = 0; s < source.Seeds.Count; s++)
        {
            Line("seed", s, source.Seeds[s], seedWeights?.GetValueOrDefault(source.Seeds[s], 1.0) ?? 1.0, string.Empty);
        }

        var l = 0;
        foreach (var (id, gain) in source.Positives)
        {
            Line("label", l++, id, gain, string.Empty);
        }

        for (var p = 0; p < picks.Count; p++)
        {
            var pick = picks[p];
            var reason = pick.PrimaryFeelSeedId is not null ? "feels"
                : pick.AuthorMatch ? "author"
                : pick.CoRead && pick.PrimaryCoReadSeedId is not null ? "fans"
                : pick.CoRead ? "readers"
                : pick.CoRecommended ? "votes"
                : pick.TasteMatch ? "taste"
                : "similar";
            Line("pick", p, pick.SeriesId, 0, reason);
        }
    }

    public void Dispose()
    {
        _rows.Dispose();
        _requests.Dispose();
        _context.Dispose();
    }
}

file record Request(
    IReadOnlyList<long> Seeds,
    IReadOnlyDictionary<long, double>? Scores,
    Dictionary<long, double> Positives,
    IReadOnlyDictionary<long, double>? Avoid = null,
    IReadOnlyList<long>? Negatives = null,
    int User = -1)
{
    /// <summary>Titles on the reader's list in another status: C reading, F finished, P planned, D dropped, H paused.</summary>
    public Dictionary<long, char>? Listed { get; set; }

    /// <summary>Every in-index title of the reader's shelf: seeds, held-out titles and any past --max-library.</summary>
    public IReadOnlyList<long>? Shelf { get; set; }

    /// <summary>Explicit owned/undated exclusion set for temporal requests (never includes future catalog titles).</summary>
    public IReadOnlyCollection<long>? ExplicitExclude { get; set; }

    /// <summary>The only series the page may hold, on requests that carry a <c>candidates</c> list.</summary>
    public HashSet<long>? Candidates { get; set; }

    /// <summary>Optional inclusive publish-date ceiling for temporal candidate censoring.</summary>
    public DateOnly? MaxPublishDate { get; set; }

    /// <summary>Last dated read of each seed before <see cref="Cutoff"/>, on temporal requests only.</summary>
    public IReadOnlyDictionary<long, DateOnly>? SeedDates { get; set; }

    /// <summary>Seeds that stand for library titles nobody has opened. `dateshelf` leaves them at neutral weight unless `apprule` is on.</summary>
    public IReadOnlySet<long> Unread { get; set; } = new HashSet<long>();

    /// <summary>The day each unread seed was added, for `apprule`.</summary>
    public IReadOnlyDictionary<long, DateTime> UnreadAdded { get; set; } = new Dictionary<long, DateTime>();

    /// <summary>Scores of 1 to 100 the seeds had by <see cref="Cutoff"/>, for `apprule`.</summary>
    public IReadOnlyDictionary<long, double> Ratings { get; set; } = new Dictionary<long, double>();

    /// <summary>Dated seeds that stand for titles only a tracker list has. `datecap` caps what they add.</summary>
    public IReadOnlySet<long> Tracker { get; set; } = new HashSet<long>();

    /// <summary>Dated seeds whose date `dateshelf` must not see, as on a list without read dates.</summary>
    public IReadOnlySet<long> Undated { get; set; } = new HashSet<long>();

    /// <summary>Unscored titles the reader had dropped by <see cref="Cutoff"/> within five chapters. `dropavoid` avoids them.</summary>
    public IReadOnlySet<long> EarlyDrops { get; set; } = new HashSet<long>();

    /// <summary>Every unscored title dropped by <see cref="Cutoff"/>, for `dropevery`.</summary>
    public IReadOnlySet<long> Drops { get; set; } = new HashSet<long>();

    /// <summary>Dropped titles with a score of 1 to 40 of 100. Avoided in every variant, as in the app.</summary>
    public IReadOnlyDictionary<long, double> LowScores { get; set; } = new Dictionary<long, double>();

    /// <summary>Seeds read more than once by <see cref="Cutoff"/>. `rereadboost` multiplies their weight.</summary>
    public IReadOnlySet<long> Rereads { get; set; } = new HashSet<long>();

    /// <summary>The day a temporal request stands on.</summary>
    public DateOnly? Cutoff { get; set; }

    /// <summary>The one tag every pick must carry, as a side interest row filters its picks.</summary>
    public string? FilterTag { get; set; }

    /// <summary>The filters of a page the reader narrowed: any of these types, all of these genres, any of these release statuses, from this year on.</summary>
    public IReadOnlyList<string>? FilterTypes { get; set; }
    public IReadOnlyList<string>? FilterGenres { get; set; }
    public IReadOnlyList<string>? FilterStatuses { get; set; }
    public int? FilterYearMin { get; set; }

    /// <summary>The pool size the app asks for on this surface, when it is not the whole-shelf 1,000.</summary>
    public int? PoolDepth { get; set; }

    /// <summary>A row built from chosen seeds: the app gives those no side-taste lanes.</summary>
    public bool Seeded { get; set; }
}

/// <summary>
/// The rest of one graded reader's list, by status, as in-index catalogue ids. A title listed twice
/// (two AniList entries on one series) keeps its strongest status: finished, then reading, then
/// planning, then paused, then dropped.
/// </summary>
file sealed record ReaderLists(
    HashSet<long> Finished, HashSet<long> Reading, HashSet<long> Planned, HashSet<long> Paused, HashSet<long> Dropped)
{
    public const int Completed = 0;

    public static ReaderLists From(List<(long Id, int Status)> entries)
    {
        var sets = new HashSet<long>[5];
        for (var s = 0; s < sets.Length; s++)
        {
            sets[s] = [];
        }

        var best = new Dictionary<long, int>();
        foreach (var (id, status) in entries)
        {
            if (status < sets.Length && (!best.TryGetValue(id, out var held) || status < held))
            {
                best[id] = status;
            }
        }

        foreach (var (id, status) in best)
        {
            sets[status].Add(id);
        }

        return new ReaderLists(sets[0], sets[1], sets[2], sets[3], sets[4]);
    }

    /// <summary>On the list in any status, so the reader has met it.</summary>
    public bool Met(long id) => OnShelf(id) || Planned.Contains(id) || Dropped.Contains(id);

    /// <summary>Started or finished: it would be on their shelf, not on a page of suggestions.</summary>
    public bool OnShelf(long id) => Finished.Contains(id) || Reading.Contains(id) || Paused.Contains(id);
}

/// <param name="Awareness">
/// Share of reference readers with the title on their list in any status. Absent means none.
/// </param>
/// <param name="HouseholdShare">
/// A title this share of reference readers list is one a reader of this kind has met. The default,
/// one in ten, is roughly the 500 most listed titles.
/// </param>
file sealed record NextData(
    Dictionary<long, double> Awareness, int ReferenceReaders, Dictionary<int, ReaderLists> Lists,
    HashSet<long> Anime, double HouseholdShare)
{
    public double AwarenessOf(long id) => Awareness.GetValueOrDefault(id);

    public bool Household(long id) => AwarenessOf(id) >= HouseholdShare;

    /// <summary>
    /// The rarity gain: 0 for a title every reference reader lists, 1 for one at most one of them
    /// does, on a log scale. A title listed by 43% is worth 0.08 and one listed by 1% is worth 0.44.
    /// </summary>
    public double Novelty(long id) =>
        Math.Log(1.0 / Math.Max(AwarenessOf(id), 1.0 / ReferenceReaders)) / Math.Log(ReferenceReaders);
}

/// <summary>
/// Per-request columns of the next-read grader for one variant. Label columns ask whether the page
/// finds what the reader went on to choose, with fame discounted; page columns describe the top
/// picks as the reader would meet them, whatever the labels say. Every column but <c>onshelf</c> is
/// taken on the list with the reader's shelf removed, as the app would show it.
/// </summary>
file sealed class NextScorer
{
    public static readonly string[] Metrics =
    [
        "tndcg", "nicher", "mainr", "want", "wantn", "wantt", "plan", "plann",
        "known", "house", "passed", "above", "anime", "dropped", "top1k", "overlap", "onshelf",
        "readn", "readn10", "readn20", "wantn50", "readn_new", "wantn_new", "aff_hit", "passed_exp", "shortage",
    ];

    private readonly NextData _data;
    private readonly VectorIndex _index;
    private readonly IReadOnlyList<Request> _requests;
    private readonly int _limit;
    private readonly int _page;
    private readonly List<long>[] _pages;
    private int _householdPicks;
    private int _householdChosen;

    public NextScorer(NextData data, VectorIndex index, IReadOnlyList<Request> requests, int limit, int page)
    {
        _data = data;
        _index = index;
        _requests = requests;
        _limit = limit;
        _page = page;
        _pages = new List<long>[requests.Count];
        Columns = Metrics.ToDictionary(m => m, _ => new double[requests.Count]);
    }

    public Dictionary<string, double[]> Columns { get; }

    /// <summary>Of every household pick on every page, the share its reader chose. Pooled, not per request.</summary>
    public double HouseholdPrecision =>
        _householdPicks == 0 ? double.NaN : (double)_householdChosen / _householdPicks;

    public void Measure(int i, Request request, List<long> ids)
    {
        var lists = _data.Lists[request.User];
        var median = MedianSeedAwareness(_data, request);

        // The list as the app would show it. A reader's shelf there is everything they started or
        // finished, so only the held-out slice stands for "not read yet"; the rest of the shelf
        // (reading, paused, finished titles past --max-library) cannot take a slot on the page and
        // is neither a hit nor a miss.
        bool OnShelf(long id) => !request.Positives.ContainsKey(id) && lists.OnShelf(id);
        var shown = ids.Where(id => !OnShelf(id)).ToList();
        var raw = ids.Take(_page).ToList();
        Columns["onshelf"][i] = raw.Count == 0 ? 0 : (double)raw.Count(OnShelf) / raw.Count;

        var heldOut = request.Positives.Keys.ToDictionary(id => id, _data.Novelty);
        Columns["tndcg"][i] = Ndcg(shown, heldOut, _limit);
        Columns["readn"][i] = Columns["tndcg"][i];
        Columns["readn20"][i] = Ndcg(shown, heldOut, Math.Min(20, _limit));
        Columns["readn10"][i] = Ndcg(shown, heldOut, Math.Min(10, _limit));
        Columns["shortage"][i] = shown.Count < _limit ? 1.0 : 0.0;

        var niche = request.Positives.Keys.Where(id => _data.AwarenessOf(id) < median).ToHashSet();
        var main = request.Positives.Keys.Where(id => !niche.Contains(id)).ToHashSet();
        Columns["nicher"][i] = Recall(shown, niche, _limit);
        Columns["mainr"][i] = Recall(shown, main, _limit);

        // What the reader went on to choose: the held-out finished titles and the plan-to-read list.
        var chosen = new HashSet<long>(request.Positives.Keys);
        chosen.UnionWith(lists.Planned);
        Columns["want"][i] = Ndcg(shown, chosen.ToDictionary(id => id, _ => 1.0), _limit);
        Columns["wantn"][i] = Ndcg(shown, chosen.ToDictionary(id => id, _data.Novelty), _limit);
        var want50Gains = new Dictionary<long, double>(chosen.Count);
        foreach (var id in lists.Planned)
        {
            want50Gains[id] = 0.5 * _data.Novelty(id);
        }

        foreach (var id in request.Positives.Keys)
        {
            want50Gains[id] = _data.Novelty(id);
        }

        Columns["wantn50"][i] = Ndcg(shown, want50Gains, _limit);

        // Discovery-only (excluding same-franchise or same-creator targets relative to visible seeds)
        // and affinity share of top-limit hits.
        var seedFranchises = new HashSet<int>();
        var seedCreators = new HashSet<int>();
        var seedTypeCounts = new Dictionary<byte, int>();
        foreach (var sid in request.Seeds)
        {
            if (!_index.TryGetRow(sid, out var srow)) continue;
            var fr = _index.FranchiseAt(srow);
            if (fr != VectorIndex.Unknown) seedFranchises.Add(fr);
            foreach (var a in _index.AuthorsAt(srow)) seedCreators.Add(a);
            foreach (var a in _index.ArtistsAt(srow)) seedCreators.Add(a);
            var stype = _index.TypeAt(srow);
            seedTypeCounts[stype] = seedTypeCounts.GetValueOrDefault(stype) + 1;
        }

        bool IsAffinity(long id)
        {
            if (!_index.TryGetRow(id, out var row)) return false;
            var fr = _index.FranchiseAt(row);
            if (fr != VectorIndex.Unknown && seedFranchises.Contains(fr)) return true;
            foreach (var a in _index.AuthorsAt(row))
            {
                if (seedCreators.Contains(a)) return true;
            }

            foreach (var a in _index.ArtistsAt(row))
            {
                if (seedCreators.Contains(a)) return true;
            }

            return false;
        }

        var readNewGains = heldOut.Where(kv => !IsAffinity(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        Columns["readn_new"][i] = readNewGains.Count == 0 ? double.NaN : Ndcg(shown, readNewGains, _limit);
        var wantNewGains = chosen.Where(id => !IsAffinity(id)).ToDictionary(id => id, _data.Novelty);
        Columns["wantn_new"][i] = wantNewGains.Count == 0 ? double.NaN : Ndcg(shown, wantNewGains, _limit);

        var shownHits = shown.Take(_limit).Where(chosen.Contains).ToList();
        Columns["aff_hit"][i] = shownHits.Count == 0
            ? double.NaN
            : (double)shownHits.Count(IsAffinity) / shownHits.Count;

        var tail = chosen.Where(id => !_data.Household(id)).ToDictionary(id => id, _ => 1.0);
        Columns["wantt"][i] = tail.Count == 0 ? double.NaN : Ndcg(shown, tail, _limit);

        if (lists.Planned.Count == 0)
        {
            Columns["plan"][i] = Columns["plann"][i] = double.NaN;
        }
        else
        {
            var unread = shown.Where(id => !request.Positives.ContainsKey(id)).Take(_page).ToList();
            Columns["plan"][i] = Ndcg(unread, lists.Planned.ToDictionary(id => id, _ => 1.0), _page);
            Columns["plann"][i] = Ndcg(unread, lists.Planned.ToDictionary(id => id, _data.Novelty), _page);
        }

        var page = shown.Take(_page).ToList();
        _pages[i] = page;
        if (page.Count == 0)
        {
            foreach (var metric in (string[])["known", "house", "passed", "passed_exp", "above", "anime", "dropped", "top1k"])
            {
                Columns[metric][i] = 0;
            }

            return;
        }

        var household = page.Where(_data.Household).ToList();
        _householdPicks += household.Count;
        _householdChosen += household.Count(chosen.Contains);
        Columns["known"][i] = page.Average(_data.AwarenessOf);
        Columns["house"][i] = (double)household.Count / page.Count;
        Columns["passed"][i] = (double)household.Count(id => !chosen.Contains(id) && !lists.Met(id)) / page.Count;
        var minTypeSeeds = Math.Max(2, (int)Math.Ceiling(request.Seeds.Count * 0.10));
        var exposedTypes = seedTypeCounts.Where(kv => kv.Value >= minTypeSeeds).Select(kv => kv.Key).ToHashSet();
        Columns["passed_exp"][i] = (double)household.Count(id =>
            !chosen.Contains(id) && !lists.Met(id)
            && _index.TryGetRow(id, out var hrow)
            && exposedTypes.Contains(_index.TypeAt(hrow))) / page.Count;
        Columns["above"][i] = (double)page.Count(id => _data.AwarenessOf(id) > median) / page.Count;
        Columns["anime"][i] = (double)page.Count(_data.Anime.Contains) / page.Count;
        Columns["dropped"][i] = (double)page.Count(lists.Dropped.Contains) / page.Count;
        Columns["top1k"][i] = (double)page.Count(id => InTop1k(_index, id)) / page.Count;
    }

    /// <summary>Fills the overlap column, which needs every reader's page first.</summary>
    public void Finish()
    {
        var frequency = PageFrequency();
        var others = _pages.Length - 1;
        for (var i = 0; i < _pages.Length; i++)
        {
            var page = _pages[i];
            Columns["overlap"][i] = page is not { Count: > 0 } || others <= 0
                ? 0
                : page.Average(id => (double)(frequency[id] - 1) / others);
        }
    }

    /// <summary>How many graded readers' pages each title is on.</summary>
    public Dictionary<long, int> PageFrequency()
    {
        var frequency = new Dictionary<long, int>();
        foreach (var page in _pages)
        {
            foreach (var id in page ?? [])
            {
                frequency[id] = frequency.GetValueOrDefault(id) + 1;
            }
        }

        return frequency;
    }

    /// <summary>
    /// The page columns measured on the readers' own held-out titles, which is what a page with no
    /// lean toward fame would look like. Overlap is the expected share two readers' pages have in
    /// common when each page is a random <paramref name="page"/> titles of that reader's own finished
    /// list.
    /// </summary>
    public static (double Known, double House, double Above, double Anime, double Top1k, double Overlap) OwnLists(
        NextData data, VectorIndex index, IReadOnlyList<Request> requests, int page)
    {
        double known = 0, house = 0, above = 0, anime = 0, top1k = 0;
        var mass = new Dictionary<long, double>();
        var squares = new Dictionary<long, double>();
        foreach (var request in requests)
        {
            var own = request.Positives.Keys.ToList();
            var median = MedianSeedAwareness(data, request);
            known += own.Average(data.AwarenessOf);
            house += (double)own.Count(data.Household) / own.Count;
            above += (double)own.Count(id => data.AwarenessOf(id) > median) / own.Count;
            anime += (double)own.Count(data.Anime.Contains) / own.Count;
            top1k += (double)own.Count(id => InTop1k(index, id)) / own.Count;

            var finished = request.Seeds.Concat(own).Distinct().ToList();
            var chance = Math.Min(1.0, (double)page / finished.Count);
            foreach (var id in finished)
            {
                mass[id] = mass.GetValueOrDefault(id) + chance;
                squares[id] = squares.GetValueOrDefault(id) + (chance * chance);
            }
        }

        var n = requests.Count;
        var shared = mass.Sum(kv => (kv.Value * kv.Value) - squares[kv.Key]);
        var overlap = n < 2 ? 0 : shared / ((double)n * (n - 1)) / page;
        return (known / n, house / n, above / n, anime / n, top1k / n, overlap);
    }

    private static double MedianSeedAwareness(NextData data, Request request)
    {
        var shares = request.Seeds.Select(data.AwarenessOf).Order().ToList();
        return shares.Count == 0 ? 0 : shares[shares.Count / 2];
    }

    private static bool InTop1k(VectorIndex index, long id) =>
        index.TryGetRow(id, out var row) && index.PopularityAt(row) is > 0 and <= 1000;

    private static double Recall(List<long> ids, HashSet<long> labels, int k) =>
        labels.Count == 0 ? double.NaN : (double)ids.Take(k).Count(labels.Contains) / Math.Min(k, labels.Count);

    private static double Ndcg(List<long> ids, Dictionary<long, double> gains, int k)
    {
        var dcg = 0.0;
        for (var i = 0; i < Math.Min(k, ids.Count); i++)
        {
            if (gains.TryGetValue(ids[i], out var gain))
            {
                dcg += gain / Math.Log2(i + 2);
            }
        }

        var ideal = gains.Values
            .OrderByDescending(g => g)
            .Take(k)
            .Select((g, i) => g / Math.Log2(i + 2))
            .Sum();
        return ideal > 0 ? dcg / ideal : 0;
    }
}

/// <summary>
/// Aggregates where held-out relevant targets drop out across retrieval, scoring, windowing,
/// fame capping, lanes, edition filtering, and franchise spread.
/// </summary>
file sealed class LossFunnel(int cutoff, int pageCutoff)
{
    public long TotalTargets { get; private set; }
    public long NotRetrieved { get; private set; }
    public long FlooredOut { get; private set; }
    public long FranchiseCollapsed { get; private set; }
    public long OutsideWindow { get; private set; }
    public long OutsidePreFameCutoff { get; private set; }
    public long DeferredByCap { get; private set; }
    public long DisplacedByLanes { get; private set; }
    public long RemovedByEdition { get; private set; }
    public long PushedBySpread { get; private set; }
    public long ShownTopLimit { get; private set; }
    public long ShownTopPage { get; private set; }
    public long ShownTop10 { get; private set; }

    public void Record(
        IEnumerable<long> targets,
        RecommendationFunnelTrace trace,
        HashSet<long>? removedEditions,
        List<long>? preSpreadIds,
        List<long> finalIds)
    {
        var preFameCut = trace.PreFameTopIds.Take(cutoff).ToHashSet();
        var postFameCut = trace.PostFameTopIds.Take(cutoff).ToHashSet();
        var postLaneCut = trace.PostLaneTopIds.Take(cutoff).ToHashSet();
        var preSpreadCut = preSpreadIds is null ? postLaneCut : preSpreadIds.Take(cutoff).ToHashSet();
        var finalCut = finalIds.Take(cutoff).ToHashSet();
        var pageCut = finalIds.Take(pageCutoff).ToHashSet();
        var top10Cut = finalIds.Take(10).ToHashSet();

        foreach (var id in targets)
        {
            TotalTargets++;
            if (finalCut.Contains(id))
            {
                ShownTopLimit++;
                if (pageCut.Contains(id)) ShownTopPage++;
                if (top10Cut.Contains(id)) ShownTop10++;
                continue;
            }

            if (!trace.RetrievedIds.Contains(id)) NotRetrieved++;
            else if (!trace.ScoredIds.Contains(id)) FlooredOut++;
            else if (!trace.PostCollapseIds.Contains(id)) FranchiseCollapsed++;
            else if (!trace.WindowIds.Contains(id)) OutsideWindow++;
            else if (!preFameCut.Contains(id)) OutsidePreFameCutoff++;
            else if (!postFameCut.Contains(id)) DeferredByCap++;
            else if (!postLaneCut.Contains(id)) DisplacedByLanes++;
            else if (removedEditions is not null && removedEditions.Contains(id)) RemovedByEdition++;
            else if (preSpreadCut.Contains(id)) PushedBySpread++;
            else OutsidePreFameCutoff++;
        }
    }

    public void PrintSummary(string variantName)
    {
        if (TotalTargets == 0) return;
        string P(long n) => $"{n * 100.0 / TotalTargets:F1}%";
        Console.WriteLine(
            $"  loss     : {variantName} ({TotalTargets:N0} targets): " +
            $"shown@{cutoff} {P(ShownTopLimit)} (@{pageCutoff} {P(ShownTopPage)}, @10 {P(ShownTop10)}) | " +
            $"lost: not_retrieved {P(NotRetrieved)}, floored {P(FlooredOut)}, collapsed {P(FranchiseCollapsed)}, window {P(OutsideWindow)}, " +
            $"score {P(OutsidePreFameCutoff)}, cap {P(DeferredByCap)}, lanes {P(DisplacedByLanes)}, " +
            $"edition {P(RemovedByEdition)}, spread {P(PushedBySpread)}");
    }

    public string ToJson(string variantName) => new System.Text.Json.Nodes.JsonObject
    {
        ["variant"] = variantName,
        ["cutoff"] = cutoff,
        ["pageCutoff"] = pageCutoff,
        ["totalTargets"] = TotalTargets,
        ["shownTopLimit"] = ShownTopLimit,
        ["shownTopPage"] = ShownTopPage,
        ["shownTop10"] = ShownTop10,
        ["lost"] = new System.Text.Json.Nodes.JsonObject
        {
            ["notRetrieved"] = NotRetrieved,
            ["flooredOut"] = FlooredOut,
            ["franchiseCollapsed"] = FranchiseCollapsed,
            ["outsideWindow"] = OutsideWindow,
            ["outsidePreFameCutoff"] = OutsidePreFameCutoff,
            ["deferredByCap"] = DeferredByCap,
            ["displacedByLanes"] = DisplacedByLanes,
            ["removedByEdition"] = RemovedByEdition,
            ["pushedBySpread"] = PushedBySpread,
        },
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

/// <param name="MillisecondsPerRequest">
/// Mean wall time for one <c>GetSimilarAsync</c>. Reported because <c>maxseedqueries</c> is a pure
/// CPU-cost knob - every extra query is another dot product per catalogue row - and a relevance
/// table with no price on it makes "more is better" look free.
/// </param>
/// <param name="TargetRecall">
/// Recall of the labels in each popularity band of <c>TargetBounds</c>, per request; NaN where a
/// request has no label in the band.
/// </param>
/// <param name="Top1k">Mean share of picks inside the catalogue's 1,000 most popular series.</param>
file record ResultRow(
    string Name, double[] R10, double[] R20, double[] R40, double[] Ndcg, double[] Rr, double[] Named,
    double[] NegativeHit, double[][] TargetRecall, double Top1k,
    double Hit, double Popularity, double MillisecondsPerRequest, FeelRow? Feel, double[]? Fans = null,
    double Excess = double.NaN, double Overlap = double.NaN, NextScorer? Next = null);

/// <param name="Judged">Share of the top picks with a stored judgement, usable or not.</param>
/// <param name="Insufficient">Share the judge declined to score for lack of information.</param>
file record JudgedRow(
    string Name, double[] Enjoy, double[] Feel, double[] Good, double[] Poor, double[] Ndcg,
    double[] Judged, double[] Insufficient, double[] Top1k, double[] Franchise, double Popularity);

file readonly record struct Judgement(int Feel, int Enjoy, bool Insufficient);

/// <param name="Kinds">Share of top picks whose card shows each reason, in <c>engineWhy</c> order.</param>
/// <param name="Claims">Judged feel of each pick against the series its card names, by reason.</param>
/// <param name="FansNearer">For "Fans of" cards: feel against the nearest series minus feel against the named one.</param>
/// <param name="Want">
/// With <c>--next</c>: per shelf, the share of top picks the reader would plausibly want and has not
/// passed over. Null without it.
/// </param>
/// <param name="Verdicts">Share of top picks by verdict, in <see cref="VerdictNames"/> order.</param>
file record ShelfRow(
    string Name, double[] NearFeel, double[] NearGood, double[] NearPoor, double[] Judged, double Top1k,
    Dictionary<string, double> Kinds, Dictionary<string, IReadOnlyList<int>> Claims, List<int> FansNearer,
    List<int> BalancedFans, double MovedFans, double[]? Want = null, Dictionary<string, double>? Verdicts = null,
    Dictionary<string, IReadOnlyList<int>>? FeelByVerdict = null)
{
    public static readonly string[] VerdictNames =
        ["listed", "fits", "weak", "passed", "dropped", "unjudged", "onshelf"];

    /// <summary>Judged feel is reported for these groups; <c>unlisted</c> is fits and weak together.</summary>
    public static readonly string[] FeelGroups = ["listed", "onshelf", "unlisted", "passed", "dropped"];
}


/// <summary>
/// The judgement store written by <c>distribution/judge-pairs.py</c>: one row per (seed, candidate,
/// judge, rubric). Scores from two judges or two rubric versions are never mixed in one number.
/// </summary>
file static class Judgements
{
    public static Dictionary<(long Seed, long Candidate), Judgement> Load(string path, string rubric, ref string? judge)
    {
        var found = new Dictionary<(long, long), Judgement>();
        if (!File.Exists(path))
        {
            return found;
        }

        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        if (judge is null)
        {
            // The judge with the most rows at this rubric, so a bare run reads the main judge and a
            // second judge has to be asked for by name.
            using var pick = conn.CreateCommand();
            pick.CommandText =
                "SELECT judge FROM judgement WHERE rubric = $rubric GROUP BY judge ORDER BY COUNT(*) DESC LIMIT 1";
            pick.Parameters.AddWithValue("$rubric", rubric);
            judge = pick.ExecuteScalar() as string;
            if (judge is null)
            {
                return found;
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT seed_id, cand_id, feel, enjoy, insufficient FROM judgement WHERE judge = $judge AND rubric = $rubric";
        cmd.Parameters.AddWithValue("$judge", judge);
        cmd.Parameters.AddWithValue("$rubric", rubric);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            found[(reader.GetInt64(0), reader.GetInt64(1))] = new Judgement(
                reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                reader.GetInt32(4) != 0);
        }

        return found;
    }
}

/// <summary>
/// Variant syntax: <c>name:key=value,key=value</c>.
///
/// <para>
/// Prefixes, tested in this order because the namespaces would otherwise overlap: <c>coread*</c> is
/// <see cref="CoReadTuning"/>, <c>graph*</c> is <see cref="RecoGraphTuning"/>, <c>w*</c> is
/// <see cref="EmbeddingMath.Weights"/> (so <c>wcoread</c> is the channel's coefficient in the hybrid
/// score and <c>coreadweight</c> is the scorer's own — they are different numbers and both matter).
/// <c>diversity</c> and <c>seedweights</c> stand alone, as do the <see cref="RecommenderTuning"/>
/// keys: <c>cosinefloor</c>, <c>crowdbypassesfloor</c>, <c>genrerawsum</c>, <c>maxseedqueries</c>,
/// <c>avoidfloor</c>, <c>maxavoidqueries</c>, <c>avoidblend</c> (<c>semantic</c> / <c>tag</c> /
/// <c>product</c> / <c>gate</c>), <c>avoidtagminsupport</c>, <c>avoidtagmargin</c>,
/// <c>avoidtagfloor</c> (<c>gate</c> only), <c>avoidweight</c> (an alias for <c>wavoid</c>),
/// <c>avoidneutralize</c> (<c>none</c> / <c>relative</c> / <c>popresidual</c> /
/// <c>standardized</c>, what the semantic half measures), <c>avoidrelmargin</c>
/// (<c>relative</c> only), <c>avoidpopbuckets</c> and <c>avoidpopminbucket</c>
/// (<c>popresidual</c> only), <c>avoidzfloor</c> and <c>avoidzspan</c> (<c>standardized</c> only)
/// and <c>seedselection</c> (<c>farthest</c> / <c>weight</c> / <c>medoid</c> /
/// <c>weightedfarthest</c>). The last two only move anything in <c>library</c> mode: below
/// <c>maxseedqueries</c> seeds every seed is queried and the strategy cannot matter.
/// </para>
///
/// <para>
/// <c>queryattribution</c> (<c>rawcosine</c> / <c>standardized</c> / <c>standardizedlabelonly</c>)
/// is a partial exception to that: the centroid competes at every seed count above one, so it moves
/// <c>small</c> mode as well as <c>library</c>. It does <strong>not</strong> move <c>single</c>,
/// which is seed count one exactly - <c>BuildQueries</c> returns the centroid alone there, so there
/// is no seed query to attribute to and the two modes are identical by construction. Measured, to
/// save the next person the confusion: at one seed <c>rawcosine</c> and <c>standardized</c> agree on
/// every column over 800 requests and <c>named</c> is 0%; at three they diverge and <c>named</c> is
/// 29% against 13%. Sweep this in <c>small</c> or <c>library</c>, never in <c>single</c>.
/// </para>
///
/// <para>
/// Read <c>standardizedlabelonly</c> first - it is rank-identical to the baseline by construction,
/// so any metric that moves under it is the harness being noisy rather than the variant doing
/// something. Then read <c>standardized</c>. Sweeping <c>cosinefloor</c> underneath it confirms the
/// interaction, and shows the floor has no cost of its own: over 400 held-out libraries, raising it
/// to 0.65 under <c>rawcosine</c> is free (-0.0008 nDCG@40, 95% [-0.0042, +0.0025]) while the same
/// raise under <c>standardized</c> costs -0.0140 (95% [-0.0182, -0.0100]). Three-seed mode agrees.
/// So a floor swept under one attribution mode says nothing about the other, and the two must move
/// together.
/// </para>
///
/// <para>
/// All of which is moot at the shipped floor: 0.30 rejects nothing at all, in either attribution
/// mode and at every seed count, so <c>cosinefloor=-1</c> and <c>cosinefloor=0.30</c> come back
/// byte-identical. The floor only starts removing rows somewhere above 0.60.
/// </para>
///
/// <para>
/// <c>attributionscale</c> (<c>absolute</c> / <c>poolrelative</c>) decides what
/// <c>attributionmargin</c> means, and the two have completely different useful ranges - roughly
/// 0 to 3 raw units against roughly -1 to +2 standard deviations. A margin swept under one is
/// meaningless under the other. Note also that this harness cannot see the defect
/// <c>poolrelative</c> exists to fix: its held-out libraries are all 16 to 20 seeds, and the
/// absolute margin only falls apart once a library is several times that.
/// </para>
///
/// <para>
/// <c>attributionmargin</c> is the one to sweep against the <c>named</c> column, and the only knob
/// here whose target is a rate rather than a metric: pick the share of picks that should carry a
/// "feels like X" and find the margin that produces it, then check <c>nDCG</c> did not pay for it.
/// <c>wdistinct</c> is its ranking counterpart - it does not change who may be named, it changes how
/// many nameable rows reach the page. Sweep them in that order, because raising <c>wdistinct</c>
/// moves the <c>named</c> rate at a fixed margin and re-sweeping the margin afterwards is cheaper
/// than untangling the two.
/// </para>
///
/// <para>
/// <c>easepath</c> names an EASE table (<c>distribution/build-ease-table.py</c>) and <c>easeweight</c>
/// sets its coefficient; <c>easenegative</c>, <c>easeminseeds</c>, <c>easemaxinjected</c> and <c>easemininjected</c> are
/// the rest of <see cref="EaseTuning"/>, with <c>factorshare</c>, <c>factornorm</c>, <c>factorstandin</c> and <c>fullcoverage</c> for the factor
/// model in the same file. The channel ships at weight 1 on personal recommendations,
/// so every variant runs it from the installed table (or <c>--ease</c>) unless it says otherwise;
/// <c>noease</c> is the baseline it has to be read against, and the three <c>rail*</c> shorthands
/// never run it, because <c>SimilarSeriesService</c> passes it off.
/// </para>
///
/// <para>
/// Shorthand names: <c>default</c> is what ships; <c>nograph</c>, <c>nocoread</c> and <c>nocrowd</c>
/// switch one or both crowd channels off, which are the baselines those features have to be read
/// against; <c>noavoid</c> is the same for the avoid channel and <c>noease</c> for the EASE
/// channel; <c>rail</c> is the series-page rail as
/// <c>SimilarSeriesService</c> ships it: the vote graph at
/// <c>RecoGraphTuning.SingleSeedWeight</c>, no co-read, taste vectors on, diversity 0.15;
/// <c>railtaste</c> is that without the votes and <c>railcontent</c> without the taste vectors
/// either, which are the two rails that shipped before it. <c>textonly</c>, <c>popular</c> and
/// <c>random</c> are controls for a grader, not candidates: the description embedding alone, the
/// most popular titles the reader has not seeded, and a uniform draw from the index.
/// <c>obscurity</c> is the app's popularity dial (-1 mainstream to +1 hidden gems).
/// </para>
/// </summary>
file static class Variants
{
    /// <summary>Whether a shorthand runs the EASE channel before any override.</summary>
    public static bool RunsEase(string name) =>
        name.Split(':', 2)[0].ToLowerInvariant()
            is not ("noease" or "rail" or "railtaste" or "railcontent" or "textonly" or "popular" or "random" or "recency");

    /// <summary>What RecommendationService sends for seeds of its own rows, and for seeds the reader picked.</summary>
    private static EmbeddingMath.Weights? SeededRow(string name) => name switch
    {
        "recentrow" => EmbeddingMath.Weights.RecentRow,
        "siderow" => EmbeddingMath.Weights.PersonalShelfRow,
        "chosenseeds" => EmbeddingMath.Weights.ChosenSeeds,
        _ => null,
    };

    public static Variant Parse(string spec, bool isLibrary = false)
    {
        var (name, overrides) = spec.Split(':', 2) is [var n, var rest] ? (n, rest) : (spec, string.Empty);
        var lower = name.ToLowerInvariant();

        // `textonly` is the description embedding and nothing else: the control a grader has to
        // score low on what readers want and high on novelty. `popular`, `recency` and `random`
        // never call the recommender at all (see Score): the most popular titles, the newest
        // catalog releases, and a uniform draw from the index.
        var textOnly = lower == "textonly";
        var baseline = lower is "popular" or "random" or "recency" ? lower : null;
        var obscurity = 0.0;
        var lanes = 0.0;
        var noCrowd = lower == "nocrowd" || textOnly;
        var coGraph = !noCrowd && lower != "nograph";
        var coRead = !noCrowd && lower != "nocoread";
        var graph = RecoGraphTuning.Default;
        var coReadTuning = CoReadTuning.Default;
        // `textonly` stays on the description embedding now that the engine reads feel vectors.
        var recommender = textOnly
            ? RecommenderTuning.Default with { UseFeelVectors = false }
            : RecommenderTuning.Default;
        // `notaste` is the baseline the behavioural channel has to be read against, the same way
        // `nograph` and `nocoread` are for the crowd graphs.
        var taste = lower == "notaste" || textOnly
            ? TasteVectorTuning.Default with { Weight = 0 }
            : TasteVectorTuning.Default;
        // Whole-shelf library runs (including --app-parity and --build-pages) default to the
        // shipped Wave 2 PersonalShelf blend, matching RecommendationService. Pass `legacyblend`
        // (or explicit overrides) to compare against the pre-Wave-2 weights.
        var isRail = lower is "rail" or "railtaste" or "railcontent";
        var weights = textOnly
            ? new EmbeddingMath.Weights() with { Genre = 0, Tag = 0, Author = 0, Quality = 0, Avoid = 0 }
            : lower == "personalshelf"
                ? EmbeddingMath.Weights.PersonalShelf
                : lower == "legacyblend" || isRail
                    ? EmbeddingMath.Weights.SeriesRail
                    : SeededRow(lower) ?? (isLibrary && baseline is null
                        ? EmbeddingMath.Weights.PersonalShelf
                        : null);
        var diversity = 0.0;
        var scoreWeights = false;
        // What RecommendationService asks for. The path is filled in from the installed table once
        // the config dir is known; `noease` and the rail shorthands start with the channel off.
        var ease = RunsEase(lower) ? EaseTuning.Default : EaseTuning.Default with { Weight = 0 };
        string? easePath = null;
        string? commonPath = null;
        string? rankerPath = null;
        var rankerOnLanes = false;
        var rankerOptional = false;
        SeedDating? dateWeights = null;
        var airedWeight = 0.0;
        var airedMaxRank = 1000;
        var airedRate = 1.0;
        string? priorPath = null;
        var priorWeight = 0.0;

        // The baseline the avoid channel has to be read against, the same way `nocrowd` and
        // `notaste` are for the other channels. A bare `avoid` would be a variant NAME rather than
        // an override, which is the trap this file's header already records once.
        if (lower == "noavoid")
        {
            weights = (weights ?? new EmbeddingMath.Weights()) with { Avoid = 0 };
        }

        // What SimilarSeriesService asks for: the vote graph at its single-seed weight, co-read
        // off, the taste vectors on and a small MMR nudge. It used to stand for a reduced weight
        // vector that service dropped long ago, so the shipped rail went ungraded while a row
        // called `rail` sat in the table. `railtaste` and `railcontent` are the rail as it shipped
        // before: without the votes, and without the taste vectors either.
        if (lower is "rail" or "railtaste" or "railcontent")
        {
            coGraph = lower == "rail";
            coRead = false;
            diversity = 0.15;
            recommender = recommender with { UseFeelVectors = lower == "rail" };

            if (coGraph)
            {
                graph = graph with { Weight = RecoGraphTuning.SingleSeedWeight };
            }

            if (lower == "railcontent")
            {
                taste = TasteVectorTuning.Default with { Weight = 0 };
            }
        }

        foreach (var pair in overrides.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2)
            {
                throw new InvalidOperationException($"Malformed override '{pair}' (want key=value).");
            }

            var key = parts[0].Trim().ToLowerInvariant();
            var value = parts[1].Trim();

            if (key == "diversity")
            {
                diversity = double.Parse(value, CultureInfo.InvariantCulture);
            }
            // The app's popularity dial: -1 mainstream, +1 hidden gems, 0 off.
            else if (key == "obscurity")
            {
                obscurity = double.Parse(value, CultureInfo.InvariantCulture);
            }
            else if (key == "seedweights")
            {
                scoreWeights = value.Equals("score", StringComparison.OrdinalIgnoreCase);
                dateWeights = value.Equals("dates", StringComparison.OrdinalIgnoreCase) ? dateWeights ?? new SeedDating() : null;
                if (!scoreWeights && dateWeights is null && !value.Equals("equal", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"seedweights takes equal, score or dates, not '{value}'.");
                }
            }
            // Every key below implies seedweights=dates.
            else if (SeedDating.Apply(dateWeights, key, value) is { } dating)
            {
                dateWeights = dating;
            }
            else if (key == "famecap")
            {
                recommender = recommender with { FameCapRatio = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "coldcandidates")
            {
                recommender = recommender with { ColdCandidates = value is "1" or "true" };
            }
            else if (key == "calibration")
            {
                recommender = recommender with { ShelfCalibration = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "lanes")
            {
                lanes = double.Parse(value, CultureInfo.InvariantCulture);
            }
            else if (key == "lanes2")
            {
                recommender = recommender with { Lanes = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "lanes2min")
            {
                recommender = recommender with { LanesMinShare = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "lanes2from")
            {
                recommender = recommender with { LanesFrom = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "lanes2page")
            {
                recommender = recommender with { LanesPage = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "lanes2fame")
            {
                recommender = recommender with { LanesFame = value is "1" or "true" };
            }
            else if (key == "lanes2max")
            {
                recommender = recommender with { LanesMaxSides = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "lanes2held")
            {
                recommender = recommender with { LanesHeldOnly = value is "1" or "true" };
            }
            else if (key == "lanescluster")
            {
                recommender = recommender with { LanesCluster = value is "1" or "true" };
            }
            else if (key == "laneshybrid")
            {
                recommender = recommender with { LanesHybrid = value is "1" or "true" };
            }
            else if (key == "lanesclustermerge")
            {
                recommender = recommender with { LanesClusterMerge = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteclusterfoldin")
            {
                taste = taste with { ClusterUserSolve = value is "1" or "true" };
            }
            else if (key == "feelvectors")
            {
                recommender = recommender with { UseFeelVectors = value is "1" or "true" };
            }
            else if (key == "feelavoidfloor")
            {
                recommender = recommender with { FeelAvoidFloor = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "feelminshare")
            {
                recommender = recommender with { FeelMinSeedShare = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "calibrationjoint")
            {
                recommender = recommender with { ShelfCalibrationJoint = value is "1" or "true" };
            }
            else if (key == "famecappseudo")
            {
                recommender = recommender with { FameCapPseudoSeeds = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "reasonshare")
            {
                recommender = recommender with { MinReasonShare = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "cosinefloor")
            {
                recommender = recommender with { CosineFloor = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "crowdbypassesfloor")
            {
                recommender = recommender with { CrowdBypassesCosineFloor = bool.Parse(value) };
            }
            else if (key == "genrerawsum")
            {
                recommender = recommender with { GenreChannelIsRawSum = bool.Parse(value) };
            }
            else if (key == "maxseedqueries")
            {
                recommender = recommender with
                {
                    MaxSeedQueries = int.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "seedselection")
            {
                recommender = recommender with
                {
                    SeedSelection = Enum.Parse<SeedSelection>(value, ignoreCase: true),
                };
            }
            else if (key == "queryattribution")
            {
                recommender = recommender with
                {
                    QueryAttribution = Enum.Parse<QueryAttribution>(value, ignoreCase: true),
                };
            }
            else if (key == "attributionmargin")
            {
                recommender = recommender with
                {
                    AttributionMargin = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "tagconsensus")
            {
                recommender = recommender with
                {
                    TagConsensusPower = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "tagstoryboost")
            {
                recommender = recommender with
                {
                    TagStoryCategoryBoost = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "tagnormpower")
            {
                recommender = recommender with
                {
                    TagCandidateNormPower = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "tagsharpening")
            {
                recommender = recommender with
                {
                    TagProfileSharpening = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "tasteweight")
            {
                var tw = double.Parse(value, CultureInfo.InvariantCulture);
                taste = taste with { Weight = tw };
                if (weights is not null)
                {
                    weights = weights with { Taste = tw };
                }
            }
            else if (key == "tastemissing")
            {
                taste = taste with { MissingShare = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tastemininjected")
            {
                taste = taste with { MinInjectedScore = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tastemaxinjected")
            {
                taste = taste with { MaxInjected = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteusersolve")
            {
                taste = taste with { UserSolve = bool.Parse(value) };
            }
            else if (key == "tastesolvelambda")
            {
                taste = taste with { UserSolveLambda = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tastesolvealpha")
            {
                taste = taste with { UserSolveAlpha = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteseedqueries")
            {
                taste = taste with { MaxSeedQueries = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteclusters")
            {
                taste = taste with { ClusterCount = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteclustertemp")
            {
                taste = taste with { ClusterTemp = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteclustermin")
            {
                taste = taste with { MinClusterSeeds = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteclustershare")
            {
                taste = taste with { MinClusterShare = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "tasteclustermerge")
            {
                taste = taste with { ClusterMergeCosine = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "creditartists")
            {
                recommender = recommender with { CreditsIncludeArtists = bool.Parse(value) };
            }
            else if (key == "maxperfranchise")
            {
                recommender = recommender with
                {
                    MaxPerFranchise = int.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "excludeseedfranchise")
            {
                recommender = recommender with { ExcludeSeedFranchise = bool.Parse(value) };
            }
            else if (key == "tagformatboost")
            {
                recommender = recommender with
                {
                    TagFormatCategoryBoost = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "tagancestordecay")
            {
                recommender = recommender with
                {
                    TagAncestorDecay = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "tagancestorself")
            {
                recommender = recommender with
                {
                    TagAncestorIncludesSelf = bool.Parse(value),
                };
            }
            else if (key == "avoidfloor")
            {
                recommender = recommender with
                {
                    AvoidFloor = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "maxavoidqueries")
            {
                recommender = recommender with
                {
                    MaxAvoidQueries = int.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidblend")
            {
                recommender = recommender with
                {
                    AvoidBlend = Enum.Parse<AvoidBlend>(value, ignoreCase: true),
                };
            }
            else if (key == "avoidtagminsupport")
            {
                recommender = recommender with
                {
                    AvoidTagMinSupport = int.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidtagmargin")
            {
                recommender = recommender with
                {
                    AvoidTagMargin = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidtagfloor")
            {
                recommender = recommender with
                {
                    AvoidTagFloor = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidneutralize")
            {
                recommender = recommender with
                {
                    AvoidNeutralize = Enum.Parse<AvoidNeutralize>(value, ignoreCase: true),
                };
            }
            else if (key == "avoidrelmargin")
            {
                recommender = recommender with
                {
                    AvoidRelativeMargin = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidpopbuckets")
            {
                recommender = recommender with
                {
                    AvoidPopBuckets = int.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidpopminbucket")
            {
                recommender = recommender with
                {
                    AvoidPopMinBucket = int.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidzfloor")
            {
                recommender = recommender with
                {
                    AvoidZFloor = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            else if (key == "avoidzspan")
            {
                recommender = recommender with
                {
                    AvoidZSpan = double.Parse(value, CultureInfo.InvariantCulture),
                };
            }
            // Spelled out rather than left to the `w*` prefix, because every other key in this
            // family is `avoid*` and a sweep that reads `avoidblend=product,wavoid=6` invites the
            // reader to check which of the two is the coefficient. Same number as `wavoid`.
            else if (key == "avoidweight")
            {
                weights = ApplyWeight(weights ?? new EmbeddingMath.Weights(), "avoid", value);
            }
            else if (key == "attributionscale")
            {
                recommender = recommender with
                {
                    AttributionScale = Enum.Parse<AttributionScale>(value, ignoreCase: true),
                };
            }
            // The EASE channel: `easepath` names the table and `easeweight` switches it on.
            else if (key == "easepath")
            {
                easePath = value;
            }
            // The page-share penalty: commonweight switches it on, the table comes from
            // commonpath or the run's --common.
            else if (key == "commonweight")
            {
                recommender = recommender with { CommonWeight = double.Parse(value, CultureInfo.InvariantCulture) };
                weights = weights is null ? null : weights with { CommonWithFactors = 0 };
            }
            else if (key == "commonpower")
            {
                recommender = recommender with { CommonPower = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "commonpath")
            {
                commonPath = value;
            }
            else if (key == "ranker")
            {
                rankerPath = value;
            }
            else if (key == "rankerwithfactors")
            {
                // The app drops the ranker once a table's factors took part. This grades one that keeps it.
                recommender = recommender with { RankerWithFactors = bool.Parse(value) };
            }
            else if (key == "rankeroptional")
            {
                rankerOptional = bool.Parse(value);
            }
            else if (key == "rankerlanes")
            {
                rankerOnLanes = bool.Parse(value);
            }
            // A per-series prior from a file of `id<TAB>value` lines (build-mu-prior.py): score +=
            // priorweight x value, through the same demotion map as airedweight.
            else if (key == "priorpath")
            {
                priorPath = value;
            }
            else if (key == "priorweight")
            {
                priorWeight = double.Parse(value, CultureInfo.InvariantCulture);
            }
            else if (key == "airedweight")
            {
                airedWeight = double.Parse(value, CultureInfo.InvariantCulture);
            }
            else if (key == "airedmaxrank")
            {
                airedMaxRank = int.Parse(value, CultureInfo.InvariantCulture);
            }
            else if (key == "airedrate")
            {
                airedRate = double.Parse(value, CultureInfo.InvariantCulture);
            }
            else if (key == "easeweight")
            {
                ease = ease with { Weight = double.Parse(value, CultureInfo.InvariantCulture) };
                // The app's weights carry their own coefficients, which would win over the tuning's.
                weights = weights is null ? null : weights with { Ease = ease.Weight, EaseWithFactors = ease.Weight };
            }
            else if (key == "factorshare")
            {
                ease = ease with { FactorShare = double.Parse(value, CultureInfo.InvariantCulture) };
                weights = weights is null ? null : weights with { FactorShare = 0 };
            }
            else if (key == "factorstandin")
            {
                ease = ease with { FactorStandIn = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "fullcoverage")
            {
                ease = ease with { FullCoverage = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "factorfit")
            {
                ease = ease with { FactorFit = bool.Parse(value) };
            }
            else if (key == "factornorm")
            {
                ease = ease with { FactorNormTitles = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "easenegative")
            {
                ease = ease with { KeepNegative = bool.Parse(value) };
            }
            else if (key == "easemaxinjected")
            {
                ease = ease with { MaxInjected = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "easeminseeds")
            {
                ease = ease with { MinSeeds = int.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "easemininjected")
            {
                ease = ease with { MinInjectedScore = double.Parse(value, CultureInfo.InvariantCulture) };
            }
            else if (key == "normeligible")
            {
                var ne = bool.Parse(value);
                recommender = recommender with { NormalizeEligibleChannels = ne };
                if (weights is not null)
                {
                    weights = weights with { NormalizeEligible = ne };
                }
            }
            else if (key.StartsWith("coread", StringComparison.Ordinal) && key.Length > 6)
            {
                coReadTuning = ApplyCoRead(coReadTuning, key[6..], value);
            }
            else if (key.StartsWith("graph", StringComparison.Ordinal) && key.Length > 5)
            {
                graph = ApplyGraph(graph, key[5..], value);
            }
            else if (key.StartsWith('w') && key.Length > 1)
            {
                weights = ApplyWeight(weights ?? new EmbeddingMath.Weights(), key[1..], value);
            }
            else
            {
                throw new InvalidOperationException($"Unknown key '{key}'.");
            }
        }

        return new Variant(
            name, weights, diversity, graph, coGraph, coReadTuning, coRead, recommender, scoreWeights,
            taste, ease, easePath, obscurity, commonPath, airedWeight, airedMaxRank, airedRate, baseline,
            priorPath, priorWeight, lanes, rankerPath, rankerOnLanes, dateWeights, rankerOptional);
    }

    private static EmbeddingMath.Weights ApplyWeight(EmbeddingMath.Weights w, string key, string value)
    {
        var d = double.Parse(value, CultureInfo.InvariantCulture);
        return key switch
        {
            "semantic" => w with { Semantic = d },
            "genre" => w with { Genre = d },
            "tag" => w with { Tag = d },
            "author" => w with { Author = d },
            "quality" => w with { Quality = d },
            "obscurity" => w with { Obscurity = d },
            // Set only when its graph returned something, so overriding it here is a way to see what
            // the channel would be worth if it always fired — not a way to switch it on.
            "graph" => w with { Graph = d },
            "coread" => w with { CoRead = d },
            "taste" => w with { Taste = d },
            "distinct" => w with { Distinct = d },
            // The avoid channel's coefficient. Unlike graph and coread it is never set for you when
            // the channel has something to say: it ships at 0 and only a sweep turns it on.
            "avoid" => w with { Avoid = d },
            _ => throw new InvalidOperationException($"Unknown hybrid weight 'w{key}'."),
        };
    }

    private static CoReadTuning ApplyCoRead(CoReadTuning coRead, string key, string value) => key switch
    {
        "weight" => coRead with { Weight = double.Parse(value, CultureInfo.InvariantCulture) },
        "minstrength" => coRead with { MinStrength = double.Parse(value, CultureInfo.InvariantCulture) },
        "maxinjected" => coRead with { MaxInjected = int.Parse(value, CultureInfo.InvariantCulture) },
        "mininjectedscore" => coRead with { MinInjectedScore = double.Parse(value, CultureInfo.InvariantCulture) },
        _ => throw new InvalidOperationException($"Unknown co-read tuning key 'coread{key}'."),
    };

    private static RecoGraphTuning ApplyGraph(RecoGraphTuning graph, string key, string value) => key switch
    {
        "weight" => graph with { Weight = double.Parse(value, CultureInfo.InvariantCulture) },
        "degreepenalty" => graph with { DegreePenalty = double.Parse(value, CultureInfo.InvariantCulture) },
        "degreesmoothing" => graph with { DegreeSmoothing = double.Parse(value, CultureInfo.InvariantCulture) },
        "minvotes" => graph with { MinVotes = int.Parse(value, CultureInfo.InvariantCulture) },
        "maxinjected" => graph with { MaxInjected = int.Parse(value, CultureInfo.InvariantCulture) },
        "mininjectedscore" => graph with { MinInjectedScore = double.Parse(value, CultureInfo.InvariantCulture) },
        _ => throw new InvalidOperationException($"Unknown graph tuning key 'graph{key}'."),
    };
}

file sealed record Variant(
    string Name,
    EmbeddingMath.Weights? Weights,
    double Diversity,
    RecoGraphTuning Graph,
    bool CoGraph,
    CoReadTuning CoReadTuning,
    bool CoRead,
    RecommenderTuning Recommender,
    bool ScoreWeights,
    TasteVectorTuning Taste,
    EaseTuning Ease,
    string? EasePath,
    double Obscurity = 0,
    string? CommonPath = null,
    double AiredWeight = 0,
    int AiredMaxRank = 1000,
    double AiredRate = 1,
    string? Baseline = null,
    string? PriorPath = null,
    double PriorWeight = 0,
    double Lanes = 0,
    string? RankerPath = null,
    bool RankerOnLanes = false,
    SeedDating? DateWeights = null,
    bool RankerOptional = false);

/// <summary>
/// How a dated request weighs its seeds. The default is the app's own <see cref="TasteWeights"/> rule.
/// The lists hold no chapter counts from before the cutoff, so there every dated read counts as a
/// finished one and only its age moves the weight.
/// <para>
/// <c>datedecay</c> weighs a seed <c>floor + (1 - floor) * 2^(-age / half-life)</c> with nothing else on
/// top, so the weight can go far lower than the app's rule lets it. <c>daterank</c> does the same with
/// the number of titles read more recently in place of the age in days. <c>datefloor</c> is the floor of
/// whichever rule is in use. <c>dateshelf</c> runs the app's own <see cref="TasteWeights.ForShelf"/> at
/// that half-life, on top of its default rule, and <c>datecap</c> adds the cap a tracker list gets. <c>datemaxshare</c>
/// limits one title to that share of the read weight (never under two equal shares) and leaves the total alone.
/// </para>
/// <para>
/// <c>apprule=true</c> adds the rest of the app's rule to <c>dateshelf</c>, for requests that carry <c>unread_added</c> and
/// <c>ratings</c>: an unread seed starts at the weight of a personal add and then fades (<c>unreadhalf</c>, <c>unreadfloor</c>
/// replace the shipped half-life and floor), a rated one, read or not, gets its rating's weight, and a rating of 4 or less takes the title out of
/// the seeds and avoids it. Without it every unread seed weighs 1 and ratings are ignored. Not modelled either way: chapter
/// counts (every read counts as finished) and the add weight of a series added and read in the last weeks.
/// <c>unreadflat</c>, <c>unreadcap</c> (all unread seeds together, against the read ones), <c>ratingpower</c> and
/// <c>undatedscale</c> are rules the app does not have. <c>releaseage=true</c> lets the release year stand in where a date says
/// nothing: undated reads, and unread titles of a day with <c>importsize</c> or more adds. <c>releaseoffset</c> and
/// <c>releasepower</c> replace the shipped values.
/// </para>
/// <para>
/// On requests from <c>eval-temporal.py states</c>, <c>dropavoid</c> avoids the titles dropped early without a score at that
/// strength (every unscored drop with <c>dropevery=true</c>) and <c>rereadboost</c> multiplies the weight of reread seeds.
/// </para>
/// <para>
/// Real shelves hold many titles without a read date, so <c>undatedshare</c> (a fixed share of titles per reader) and
/// <c>undatedolder</c> (every read at least that many days before the cutoff) hide dates, and
/// <c>undatedweight</c> is what a hidden title gets. <c>keepshare</c> and <c>keepweight</c> give a share
/// of titles one weight whatever their age, which is what the app does with rated titles; real ratings
/// can postdate the cutoff. All weights are on the rule's own scale: a title read today is 1.8 under the
/// app's rule and 1 under the other two.
/// </para>
/// </summary>
file sealed record SeedDating
{
    private TasteTuning App { get; init; } = TasteTuning.Default;
    private double DecayDays { get; init; }
    private double RankTitles { get; init; }
    private double ShelfDays { get; init; }
    private double Floor { get; init; }
    private double UndatedShare { get; init; }
    private int UndatedOlder { get; init; }
    private double UndatedWeight { get; init; } = 1;
    private double KeepShare { get; init; }
    private double KeepWeight { get; init; } = 1;
    private bool Cap { get; init; }
    private double MaxShare { get; init; } = 1;
    public double DropAvoid { get; private init; }
    public bool EveryDrop { get; private init; }
    public bool AppRule { get; private init; }
    private double UnreadFlat { get; init; } = 1;
    private double UnreadCap { get; init; }
    private double RatingPower { get; init; }
    public bool ReleaseAge { get; private init; }
    public double RereadBoost { get; private init; } = 1;

    public static SeedDating? Apply(SeedDating? current, string key, string value)
    {
        var dating = current ?? new SeedDating();
        double Number() => double.Parse(value, CultureInfo.InvariantCulture);
        return key switch
        {
            "datehalflife" => dating with { App = dating.App with { RecencyHalfLifeDays = Number() } },
            "datefloor" => dating with { App = dating.App with { RecencyFloor = Number() }, Floor = Number() },
            "datedecay" => dating with { DecayDays = Number() },
            "daterank" => dating with { RankTitles = Number() },
            "dateshelf" => dating with { ShelfDays = Number() },
            "datecap" => dating with { Cap = bool.Parse(value) },
            "datemaxshare" => dating with { MaxShare = Number() },
            "apprule" => dating with { AppRule = bool.Parse(value) },
            "unreadhalf" => dating with { App = dating.App with { ShelfUnreadHalfLifeDays = Number() } },
            "unreadfloor" => dating with { App = dating.App with { ShelfUnreadFloor = Number() } },
            "undatedscale" => dating with { App = dating.App with { ShelfUndatedScale = Number() } },
            "unreadflat" => dating with { UnreadFlat = Number() },
            "unreadcap" => dating with { UnreadCap = Number() },
            "ratingpower" => dating with { RatingPower = Number() },
            "releaseage" => dating with { ReleaseAge = bool.Parse(value) },
            "releaseoffset" => dating with { App = dating.App with { ShelfReleaseOffsetYears = Number() } },
            "releasepower" => dating with { App = dating.App with { ShelfReleasePower = Number() } },
            "importsize" => dating with { App = dating.App with { ShelfImportSize = int.Parse(value, CultureInfo.InvariantCulture) } },
            "dropavoid" => dating with { DropAvoid = Number() },
            "dropevery" => dating with { EveryDrop = bool.Parse(value) },
            "rereadboost" => dating with { RereadBoost = Number() },
            "undatedshare" => dating with { UndatedShare = Number() },
            "undatedolder" => dating with { UndatedOlder = int.Parse(value, CultureInfo.InvariantCulture) },
            "undatedweight" => dating with { UndatedWeight = Number() },
            "keepshare" => dating with { KeepShare = Number() },
            "keepweight" => dating with { KeepWeight = Number() },
            _ => null,
        };
    }

    /// <summary>The rule as the pick sidecar records it. eval-dated-decision.py matches the app's literally.</summary>
    public string Label
    {
        get
        {
            var label = new StringBuilder(ShelfDays > 0
                ? string.Create(CultureInfo.InvariantCulture, $"shelf:halflife={ShelfDays},undated={App.ShelfUndatedScale}")
                : RankTitles > 0
                ? string.Create(CultureInfo.InvariantCulture, $"rank:titles={RankTitles},floor={Floor}")
                : DecayDays > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"decay:halflife={DecayDays},floor={Floor}")
                    : string.Create(CultureInfo.InvariantCulture, $"dates:halflife={App.RecencyHalfLifeDays},floor={App.RecencyFloor}"));
            if (ShelfDays > 0 && (App.RecencyHalfLifeDays, App.RecencyFloor) != (TasteTuning.Default.RecencyHalfLifeDays, TasteTuning.Default.RecencyFloor))
            {
                // The shelf rule keeps the total of the plain weights, so these still move it.
                label.Append(CultureInfo.InvariantCulture, $",plain:halflife={App.RecencyHalfLifeDays},floor={App.RecencyFloor}");
            }

            if (UndatedShare > 0 || UndatedOlder > 0)
            {
                label.Append(CultureInfo.InvariantCulture, $",undated:share={UndatedShare},older={UndatedOlder},weight={UndatedWeight}");
            }

            if (Cap)
            {
                label.Append(CultureInfo.InvariantCulture, $",cap={App.ShelfMinReadTotal}");
            }

            if (MaxShare < 1)
            {
                label.Append(CultureInfo.InvariantCulture, $",maxshare={MaxShare}");
            }

            if (AppRule)
            {
                label.Append(CultureInfo.InvariantCulture, $",apprule:unreadhalf={App.ShelfUnreadHalfLifeDays},floor={App.ShelfUnreadFloor}");
                label.Append(CultureInfo.InvariantCulture, $",flat={UnreadFlat},cap={UnreadCap},ratingpower={RatingPower}");
            }

            if (ReleaseAge)
            {
                label.Append(CultureInfo.InvariantCulture, $",releaseage:offset={App.ShelfReleaseOffsetYears},power={App.ShelfReleasePower}");
                label.Append(CultureInfo.InvariantCulture, $",import={App.ShelfImportSize}");
            }

            if (DropAvoid > 0)
            {
                label.Append(CultureInfo.InvariantCulture, $",dropavoid={DropAvoid}{(EveryDrop ? ":every" : string.Empty)}");
            }

            if (RereadBoost != 1)
            {
                label.Append(CultureInfo.InvariantCulture, $",reread={RereadBoost}");
            }

            if (KeepShare > 0)
            {
                label.Append(CultureInfo.InvariantCulture, $",keep:share={KeepShare},weight={KeepWeight}");
            }

            return label.ToString();
        }
    }

    public Dictionary<long, double> Weigh(
        int user, IReadOnlyDictionary<long, DateOnly> dates, DateOnly cutoff, IReadOnlySet<long> unread, IReadOnlySet<long> tracker,
        IReadOnlySet<long> undated, IReadOnlyDictionary<long, DateTime> unreadAdded, IReadOnlyDictionary<long, double> ratings,
        IReadOnlyDictionary<long, int>? released)
    {
        if (ReleaseAge && !AppRule)
        {
            throw new InvalidOperationException("releaseage needs apprule=true.");
        }

        if (!AppRule && (UnreadFlat != 1 || UnreadCap > 0 || RatingPower > 0 || App.ShelfUnreadHalfLifeDays != TasteTuning.Default.ShelfUnreadHalfLifeDays
            || App.ShelfUnreadFloor != TasteTuning.Default.ShelfUnreadFloor))
        {
            throw new InvalidOperationException("the unread and rating keys need apprule=true.");
        }

        if (AppRule && ShelfDays <= 0)
        {
            throw new InvalidOperationException("apprule needs dateshelf.");
        }

        if (AppRule && unread.Any(id => !unreadAdded.ContainsKey(id)))
        {
            throw new InvalidOperationException("apprule needs unread_added for every unread seed.");
        }

        if (EveryDrop && DropAvoid <= 0)
        {
            throw new InvalidOperationException("dropevery needs dropavoid.");
        }

        if (ShelfDays <= 0 && (DropAvoid > 0 || RereadBoost != 1))
        {
            throw new InvalidOperationException("dropavoid and rereadboost need dateshelf, or they would turn on another seed weighting.");
        }

        if (ShelfDays > 0)
        {
            if (KeepShare > 0)
            {
                throw new InvalidOperationException("dateshelf runs the app's rule, which has no keepshare.");
            }

            if (Cap && MaxShare < 1)
            {
                throw new InvalidOperationException("datecap sets its own share, so it cannot run with datemaxshare.");
            }

            // The app decides what an undated or rated title gets here, so these keys only hide dates.
            var signals = dates.Where(kv => !AppRule || !RatedLow(ratings, kv.Key)).ToDictionary(kv => kv.Key, kv =>
                Finished(undated.Contains(kv.Key) || Hidden(user, kv.Key, cutoff.DayNumber - kv.Value.DayNumber) ? null : kv.Value));
            var weights = signals.ToDictionary(kv => kv.Key, kv => TasteWeights.Weight(kv.Value, cutoff, App));
            HashSet<long>? rated = null;
            var waiting = unreadAdded;
            if (AppRule)
            {
                // SeedWeightService.Weigh, with the shipped blend that lets the rating win.
                rated = weights.Keys.Where(ratings.ContainsKey).ToHashSet();
                foreach (var id in rated)
                {
                    var rating = AppRating(ratings[id]);
                    weights[id] = RatingPower > 0
                        ? App.MaxWeight * Math.Pow(rating / 10, RatingPower)
                        : TasteWeights.Blend(rating / 5.0, weights[id], App);
                }

                foreach (var (id, added) in unreadAdded.Where(a => !RatedLow(ratings, a.Key)))
                {
                    weights[id] = ratings.TryGetValue(id, out var score)
                        ? AppRating(score) / 5.0
                        : UnreadFlat * RecommendationFeedbackPolicy.AddedWeight(added, cutoff.ToDateTime(TimeOnly.MinValue));
                }

                waiting = unreadAdded.Where(a => !ratings.ContainsKey(a.Key)).ToDictionary(a => a.Key, a => a.Value);
                weights = TasteWeights.FadeUnread(weights, waiting, signals.Values.Max(s => s.LastReadAt), cutoff, App, released);
            }

            double? total = Cap
                ? TasteWeights.ReadTotal(
                    weights.Where(w => signals.ContainsKey(w.Key) && !tracker.Contains(w.Key)).Sum(w => w.Value),
                    weights.Where(w => tracker.Contains(w.Key)).Sum(w => w.Value),
                    unread.Sum(id => weights.GetValueOrDefault(id, AppRule ? 0 : TasteWeights.Neutral)), App)
                : null;
            var shelf = TasteWeights.ForShelf(weights, signals, cutoff, App with { ShelfHalfLifeDays = ShelfDays },
                rated, total, Cap ? App.ShelfMaxShare : MaxShare, released);
            var reads = signals.Keys.Sum(id => shelf[id]);
            var unreadTotal = AppRule ? waiting.Keys.Sum(id => shelf[id]) : 0;
            if (UnreadCap > 0 && reads > 0 && unreadTotal > UnreadCap * reads)
            {
                foreach (var id in waiting.Keys)
                {
                    shelf[id] *= UnreadCap * reads / unreadTotal;
                }
            }

            return shelf;
        }

        if (MaxShare < 1)
        {
            throw new InvalidOperationException("datemaxshare is part of the app's shelf rule and needs dateshelf.");
        }

        // Sorted ascending, so a title's rank is the number of titles read on a later day.
        var days = dates.Values.Select(d => d.DayNumber).Order().ToArray();
        return dates.ToDictionary(kv => kv.Key, kv =>
        {
            if (Drawn("keep", user, kv.Key, KeepShare))
            {
                return KeepWeight;
            }

            var age = cutoff.DayNumber - kv.Value.DayNumber;
            if (Hidden(user, kv.Key, age))
            {
                return UndatedWeight;
            }

            if (RankTitles > 0)
            {
                return Decay(days.Length - UpperBound(days, kv.Value.DayNumber), RankTitles);
            }

            if (DecayDays > 0)
            {
                return Decay(age, DecayDays);
            }

            return TasteWeights.Weight(Finished(kv.Value), cutoff, App);
        });
    }

    /// <summary>A list score of 1 to 100 on the app's 1 to 10.</summary>
    public static double AppRating(double score) => Math.Max(1, score / 10.0);

    public static bool RatedLow(IReadOnlyDictionary<long, double> ratings, long id) =>
        ratings.TryGetValue(id, out var score) && RecommendationFeedbackPolicy.AvoidStrength(AppRating(score)) > 0;

    private SeriesReadSignal Finished(DateOnly? read)
    {
        var chapters = (int)Math.Ceiling(App.DepthSaturationChapters);
        return new SeriesReadSignal(chapters, chapters, 0, read?.ToDateTime(TimeOnly.MinValue), StatusCompleted: true);
    }

    private bool Hidden(int user, long seed, int age) =>
        (UndatedOlder > 0 && age >= UndatedOlder) || Drawn("undated", user, seed, UndatedShare);

    private double Decay(double age, double half) => Floor + ((1 - Floor) * Math.Pow(2, -age / half));

    private static int UpperBound(int[] sorted, int value)
    {
        var (lo, hi) = (0, sorted.Length);
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            (lo, hi) = sorted[mid] <= value ? (mid + 1, hi) : (lo, mid);
        }

        return lo;
    }

    // Per reader and title, so a title is hidden or kept the same way in every variant and cohort.
    private static bool Drawn(string salt, int user, long seed, double share)
    {
        if (share <= 0)
        {
            return false;
        }

        var hash = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{salt}:{user}:{seed}")));
        return BitConverter.ToUInt32(hash, 0) / (double)uint.MaxValue < share;
    }
}

/// <summary>Reads the one setting that decides which model's vectors are in the index.</summary>
file static class Settings
{
    public static string? ReadEmbeddingModel(string dbPath)
    {
        if (!File.Exists(dbPath))
        {
            return null;
        }

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM AppConfig WHERE Key = 'recommendations.embeddingmodel'";
            return cmd.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            return null;
        }
    }
}

file sealed class Quiet<T> : ILogger<T>
{
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => new Scope();

    public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;

    public void Log<TState>(
        LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(level))
        {
            Console.WriteLine($"  [{level}] {formatter(state, ex)}");
        }
    }

    private sealed class Scope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

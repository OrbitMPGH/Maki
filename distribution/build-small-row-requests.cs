#:sdk Microsoft.NET.Sdk.Web
#:project ../src/Maki.Api/Maki.Api.csproj
#:property AssemblyName=Maki.Api.Tests
#:property PublishAot=false

// Turns the dated readers of eval-temporal.py into the requests the app sends for its small rows:
// Recent activity, Side interests and the Discover Weekly focus, plus the Recommended page they are
// compared with (`whole`). Seeds, tags, exclusions and pool
// sizes come from the app's own code. eval-reco-labels.cs scores the output (`library
// --requests-jsonl`) and eval-small-rows.py grades it. The assembly borrows the test project's name to
// reach the internal selection rules.
//
//   MAKI_CONFIG_DIR=<config> MAKI_SHARED_DUMP_DIR=<dump dir> dotnet run distribution/build-small-row-requests.cs -- <cohort dir> <out dir> dev|confirm recent,side,weekly,whole
//
// Prepare the cohorts with --max-seeds 100000. The default keeps the 300 titles a reader started last, so a
// longer shelf is cut before the rows pick their seeds; eval-small-rows.py --uncapped grades such a cohort
// without those readers.
//
// The output holds readers' lists. It never leaves the machine.

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Taste;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

const int Weeks = 4;
const string DevSplit = "maki-dated-split-v1";
const int DevBps = 3333;

if (args is not [var cohortDir, var outDir, "dev" or "confirm", var rowList])
{
    Console.Error.WriteLine("usage: <cohort dir> <out dir> dev|confirm recent,side,weekly,whole");
    return 2;
}

var split = args[2];
var wanted = rowList.Split(',');
var configDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR") ?? throw new InvalidOperationException("MAKI_CONFIG_DIR is not set.");
var dumpDir = Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR") ?? configDir;
var cacheDir = Path.Combine(configDir, "cache");
var dump = new MangaBakaDumpOptions(Path.Combine(dumpDir, "mangabaka.db"), cacheDir);
var options = new EmbeddingOptions(
    Path.Combine(configDir, "models"), Path.Combine(configDir, "embeddings.db"), cacheDir, EmbeddingModelProfile.Resolve("base"))
{
    Enabled = true,
};
var catalogue = new MangaBakaLocalStore(dump, NullLogger<MangaBakaLocalStore>.Instance);
var index = await new VectorIndexCache(
        options, dump, NullLogger<VectorIndexCache>.Instance,
        new TasteVectorOptions(Path.Combine(configDir, "taste-vectors.db"), cacheDir),
        new FeelVectorOptions(Path.Combine(configDir, "feel-vectors.db"), cacheDir)).GetAsync()
    ?? throw new InvalidOperationException("The vector index is empty.");
var storyTags = SideInterestRailService.StoryTagNames(new EmbeddingStore(options).GetVocab());
var leadingRelations = typeof(RecentActivityRailService).GetMethod("LeadingRelations", BindingFlags.NonPublic | BindingFlags.Static)!;

var releaseDays = ReleaseDays(dump.DatabasePath);

var metadata = new Dictionary<long, SideInterestRailService.Seed>();
var plans = new Dictionary<string, FilterPlan>(StringComparer.OrdinalIgnoreCase);
var tuning = TasteTuning.Default;
var saturated = (int)Math.Ceiling(tuning.DepthSaturationChapters);

using var cohort = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(cohortDir, "cohort.json")));
var minTargets = cohort.RootElement.GetProperty("filters").GetProperty("min_targets").GetInt32();
var requests = File.ReadLines(Path.Combine(cohortDir, "requests.jsonl")).Select(l => JsonDocument.Parse(l)).ToList();
var writers = wanted.ToDictionary(w => w, w =>
{
    Directory.CreateDirectory(Path.Combine(outDir, w));
    return new StreamWriter(Path.Combine(outDir, w, "requests.jsonl"));
});
int readers = 0, rowsWritten = 0;

foreach (var (reader, position) in cohort.RootElement.GetProperty("readers").EnumerateArray().Select((r, i) => (r, i)))
{
    var request = requests[position].RootElement;
    var user = reader.GetProperty("user_id").GetInt32();
    if (request.GetProperty("user").GetInt32() != user)
    {
        throw new InvalidOperationException($"row {position}: cohort and requests name different readers");
    }

    var starts = Ids(reader, "outcome_a");
    if (IsDev(user) != (split == "dev") || starts.Count < minTargets || reader.GetProperty("single_day_share").GetDouble() >= 0.5)
    {
        continue;
    }

    readers++;
    var cutoffText = request.GetProperty("cutoff").GetString()!;
    var cutoff = DateOnly.ParseExact(cutoffText, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    var releasedText = request.GetProperty("max_publish_date").GetString()!;
    var released = DateOnly.ParseExact(releasedText, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber;
    var dates = request.GetProperty("seed_dates").EnumerateObject().ToDictionary(
        p => long.Parse(p.Name, CultureInfo.InvariantCulture),
        p => DateOnly.ParseExact(p.Value.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture));
    var known = Ids(request, "exclude");

    void Write(string row, IReadOnlyList<long> seeds, IReadOnlyList<long> positives, IEnumerable<long> exclude,
        object about, string? tag = null, int? depth = null)
    {
        var chosen = seeds.Distinct().Take(RecommendationService.MaxSeeds).Order().ToList();
        writers[row].WriteLine(JsonSerializer.Serialize(new
        {
            user,
            seeds = chosen,
            seed_dates = chosen.ToDictionary(
                id => id.ToString(CultureInfo.InvariantCulture), id => dates[id].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            cutoff = cutoffText,
            exclude = exclude.Distinct().Order(),
            positives,
            max_publish_date = releasedText,
            seeded = true,
            filter_tag = tag,
            pool_depth = depth ?? RecommendationService.PoolSize,
            reader_row = position,
            about,
        }));
        rowsWritten++;
    }

    if (wanted.Contains("recent"))
    {
        var seeds = dates.OrderByDescending(d => d.Value).ThenBy(d => d.Key)
            .Take(RecentActivityRailService.SeedCount).Select(d => d.Key).ToList();
        var related = (await catalogue.GetRelatedAsync(seeds, known.ToHashSet(), ContentRating.All))
            .Select(r => index.TryGetRow(long.Parse(r.ProviderId, CultureInfo.InvariantCulture), out var row)
                ? r with { FranchiseId = index.FranchiseAt(row) is >= 0 and var f ? f : null }
                : r)
            .Where(r => !releaseDays.TryGetValue(CatalogueId(r), out var day) || day <= released)
            .ToList();
        var lead = (List<MangaBakaRecommendation>)leadingRelations.Invoke(null, [related])!;
        Write("recent", seeds, starts, known.Concat(related.Select(CatalogueId)), new { lead = lead.Select(CatalogueId) });
    }

    if (wanted.Contains("whole"))
    {
        // The app takes the relations of the whole shelf out of the page before it ranks.
        var page = JsonNode.Parse(request.GetRawText())!.AsObject();
        var related = await catalogue.GetRelatedAsync(Ids(request, "seeds"), known.ToHashSet(), ContentRating.All);
        page["exclude"] = new JsonArray([.. known.Concat(related.Select(CatalogueId)).Distinct().Order().Select(id => (JsonNode)id)]);
        page["reader_row"] = position;
        writers["whole"].WriteLine(page.ToJsonString());
        rowsWritten++;
    }

    if (wanted.Contains("side"))
    {
        var library = new List<SideInterestRailService.Seed>();
        foreach (var id in dates.Keys.Order())
        {
            library.Add(await SeedAsync(id));
        }

        var order = 0;
        foreach (var interest in SideInterestRailService.SelectInterests(library))
        {
            var plan = PlanOf(interest.Name);
            if (!plan.Impossible)
            {
                Write("side", interest.Seeds.Select(s => s.Id).ToList(),
                    starts.Where(id => index.TryGetRow(id, out var row) && index.Matches(row, plan)).ToList(),
                    known, new { interest = interest.Name, order = order++ }, interest.Name, depth: 80);
            }
        }
    }

    if (wanted.Contains("weekly"))
    {
        var shelf = dates.Keys.Order().Select(id => new WeeklyFocusSeed(
            id,
            TasteWeights.Weight(
                new SeriesReadSignal(saturated, saturated, 0, dates[id].ToDateTime(TimeOnly.MinValue), StatusCompleted: true), cutoff, tuning),
            CoreTags(id))).ToList();
        var monday = cutoff.AddDays((8 - (int)cutoff.DayOfWeek) % 7);
        var history = new List<WeeklyFocusHistory>();
        for (var week = 0; week < Weeks; week++, monday = monday.AddDays(7))
        {
            if (DiscoverWeeklyFocus.Plan(user, monday, shelf, history) is not [var focus, ..])
            {
                break;
            }

            history.Add(new WeeklyFocusHistory(monday, focus.Term, focus.Seeds));
            Write("weekly", focus.Seeds, starts, known, new { focus = focus.Term, week }, depth: DiscoverWeeklySelector.Depth);
        }
    }
}

foreach (var writer in writers.Values)
{
    writer.Dispose();
}

Console.WriteLine($"{split}: {readers} readers, {rowsWritten} rows in {outDir}");
return 0;

FilterPlan PlanOf(string tag) =>
    plans.TryGetValue(tag, out var plan) ? plan : plans[tag] = index.Plan(new RecommendationFilters(Tags: [tag]));

IReadOnlyList<string> CoreTags(long id) =>
    index.TryGetRow(id, out var row) ? SideInterestRailService.CoreStoryTags(index.TagsAt(row), storyTags) : [];

async Task<SideInterestRailService.Seed> SeedAsync(long id)
{
    if (!metadata.TryGetValue(id, out var seed))
    {
        var title = await catalogue.GetAsync(id.ToString(CultureInfo.InvariantCulture));
        var core = CoreTags(id);
        metadata[id] = seed = new SideInterestRailService.Seed(
            id, title?.Title ?? string.Empty, title?.Genres ?? [], title is null ? core : [.. title.Tags, .. core], core);
    }

    return seed;
}

// Every title in the dump: a relation the index does not hold can still be a later release.
static Dictionary<long, int> ReleaseDays(string path)
{
    var days = new Dictionary<long, int>();
    using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, published_start_date FROM series WHERE published_start_date IS NOT NULL";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        if (reader.GetString(1) is { Length: >= 10 } text &&
            DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            days[reader.GetInt64(0)] = day.DayNumber;
        }
    }

    return days;
}

static long CatalogueId(MangaBakaRecommendation pick) => long.Parse(pick.ProviderId, CultureInfo.InvariantCulture);

static List<long> Ids(JsonElement parent, string name) => parent.GetProperty(name).EnumerateArray().Select(e => e.GetInt64()).ToList();

// user_partition.dated_split
static bool IsDev(int user)
{
    var hash = 2166136261u;
    foreach (var b in System.Text.Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{DevSplit}:{user}")))
    {
        hash = (hash ^ b) * 16777619u;
    }

    return hash % 10000 < DevBps;
}

using Maki.Core.Recommendations;
namespace Maki.Api.Startup.Tests;
public sealed class RegressionPackFactAttribute : FactAttribute {
    public RegressionPackFactAttribute() {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REGRESSION_PACK_CONFIG_DIR"))) { Skip = "Set REGRESSION_PACK_CONFIG_DIR to run the live public shelf pack against a populated config dir."; }
    }
}
[Collection(ConfigDirCollection.Name)]
public sealed class RecommendationServiceRegressionPackTests {
    private sealed class PublicReader(int id) : ICurrentUser {
        public bool IsAuthenticated => true;
        public int UserId => id;
        public string UserName => "regression-reader";
        public MakiPermission Permissions => MakiPermission.Admin;
        public bool AllRootFolders => true;
        public IReadOnlySet<int> RootFolderIds => new HashSet<int>();
        public string MaxContentRating => "pornographic";
    }
    private sealed class OfflineHandler : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline in regression pack test")); }
    private sealed record ShelfPack(int Version, List<RegressionShelf> Shelves);
    private sealed record RegressionShelf(string Id, string Description, List<long> Seeds, List<long>? Disliked, ShelfInvariants Invariants);
    private sealed record ShelfInvariants(int MinPicks, int MinFranchiseSpacing, int MaxSeedReasonPer20, string? RequireSideType, int MinSideTypeTop40);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, };
    private static string RepoRoot() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Combine(dir.FullName, "AGENTS.md"))) { dir = dir.Parent; }
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }
    [Fact] public void PublicRegressionPacks_HaveValidStructureAndNoDuplicateIds() {
        var root = RepoRoot();
        var shelvesPath = Combine(root, "distribution", "regression-shelves.json");
        var seedsPath = Combine(root, "distribution", "regression-seeds.json");
        True(File.Exists(shelvesPath), $"missing {shelvesPath}");
        True(File.Exists(seedsPath), $"missing {seedsPath}");
        var pack = JsonSerializer.Deserialize<ShelfPack>(File.ReadAllText(shelvesPath), JsonOpts);
        NotNull(pack);
        True(pack!.Shelves.Count >= 5);
        var seenShelfIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shelf in pack.Shelves) {
            True(seenShelfIds.Add(shelf.Id), $"duplicate shelf id '{shelf.Id}'");
            True(shelf.Seeds.Count >= 5, $"shelf '{shelf.Id}' has too few seeds");
            Equal(shelf.Seeds.Count, shelf.Seeds.Distinct().Count());
            True(shelf.Invariants.MinPicks >= 20);
        }
        using var seedDoc = JsonDocument.Parse(File.ReadAllText(seedsPath));
        var seedsArr = seedDoc.RootElement.GetProperty("seeds");
        True(seedsArr.GetArrayLength() >= 25);
        var seenSeedIds = new HashSet<long>();
        foreach (var el in seedsArr.EnumerateArray()) {
            var id = el.GetProperty("id").GetInt64();
            True(seenSeedIds.Add(id), $"duplicate regression seed id {id}");
        }
    }
    [Fact] public void Spread_EnforcesFranchiseSpacingAndNeverPullsLaneInsertAboveLaneFloor() {
        var picks = new List<RankedRecommendationPick>();
        for (var i = 0; i < 15; i++) { int? franchise = i is 0 or 1 ? 42 : null; var laneFloor = i == 12 ? 10 : 0; picks.Add(new RankedRecommendationPick(SeriesId: 1000 + i, FallbackRating: 80, MatchedGenres: [], CandidateTags: [], AuthorMatch: false, CoRecommended: false, CoRead: false, TasteMatch: false, FranchiseId: franchise, LaneFloor: laneFloor)); }
        var spread = RecommendationService.Spread(picks);
        var fPos = spread.Select((p, idx) => (p, idx)).Where(x => x.p.FranchiseId == 42).Select(x => x.idx).ToList();
        Equal(2, fPos.Count);
        True(fPos[1] - fPos[0] >= 8, $"franchise spacing violated: {fPos[0]} and {fPos[1]}");
        var lanePos = spread.ToList().FindIndex(p => p.SeriesId == 1012);
        True(lanePos >= 10, $"lane insert pulled above LaneFloor 10 to rank {lanePos}");
    }
    [RegressionPackFact]
    public async Task PublicRegressionShelves_HoldServiceInvariantsEndToEnd() {
        var sourceConfig = Environment.GetEnvironmentVariable("REGRESSION_PACK_CONFIG_DIR")!;
        var dumpDir = Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR") ?? sourceConfig;
        var root = RepoRoot();
        var pack = JsonSerializer.Deserialize<ShelfPack>(await File.ReadAllTextAsync(Combine(root, "distribution", "regression-shelves.json")), JsonOpts)!;
        var tempDir = Combine(GetTempPath(), $"maki-regpack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var previousConfig = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        var previousShared = Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR");
        try {
            foreach (var file in new[] { "embeddings.db", "embeddings.vecindex", "reco-edges.db", "coread-edges.db", "taste-vectors.db", "feel-vectors.db", "ease-table.db", "page-share.db", "page-share-feel.db", "reader-cohorts.db", }) {
                var src = Combine(sourceConfig, file);
                if (File.Exists(src)) { File.Copy(src, Combine(tempDir, file), overwrite: true); }
            }
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", tempDir);
            Environment.SetEnvironmentVariable("MAKI_SHARED_DUMP_DIR", dumpDir);
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => { builder.ConfigureTestServices(services => { services.RemoveAll<IHostedService>(); services.AddSingleton<ICurrentUser>(new PublicReader(1)); services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => new OfflineHandler())); }); });
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var svc = scope.ServiceProvider.GetRequiredService<RecommendationService>();
            var reader = new PublicReader(1);
            db.Scope.SetUser(reader.UserId, true);
            var rootFolder = await db.RootFolders.FirstOrDefaultAsync();
            if (rootFolder is null) {
                rootFolder = new RootFolder { Path = Combine(tempDir, "library") };
                db.RootFolders.Add(rootFolder);
                await db.SaveChangesAsync();
            }
            var shelfIdx = 0;
            foreach (var shelf in pack.Shelves) {
                shelfIdx++;
                await db.UserSeriesStates.IgnoreQueryFilters().ExecuteDeleteAsync();
                await db.Series.IgnoreQueryFilters().ExecuteDeleteAsync();
                await db.RecommendationFeedback.IgnoreQueryFilters().ExecuteDeleteAsync();
                var now = DateTime.UtcNow;
                for (var s = 0; s < shelf.Seeds.Count; s++) {
                    var sid = shelf.Seeds[s];
                    db.Series.Add(new Series { Id = (shelfIdx * 1000) + s, Title = $"Seed {sid}", SortTitle = $"Seed {sid}", FolderName = $"seed-{sid}", RootFolderId = rootFolder.Id, MangaBakaId = (int)sid, Status = SeriesStatus.Completed, Added = now, });
                }
                var disliked = new HashSet<long>(shelf.Disliked ?? []);
                foreach (var did in disliked) {
                    db.RecommendationFeedback.Add(new RecommendationFeedback { UserId = reader.UserId, Provider = "mangabaka", ProviderId = did, Sentiment = RecommendationSentiment.Disliked, UpdatedAtUtc = now, });
                }
                await db.SaveChangesAsync();
                var similar = new List<MangaBakaRecommendation>();
                for (var page = 0; similar.Count < shelf.Invariants.MinPicks; page++) {
                    var result = await svc.GetAsync(new RecommendationRequest(Filters: RecommendationFilters.None, Page: page, Obscurity: 0), reader, default);
                    similar.AddRange(result.Similar);
                    if (!result.HasMore) { break; }
                }
                True(similar.Count >= shelf.Invariants.MinPicks, $"shelf '{shelf.Id}' returned {similar.Count} picks, expected >= {shelf.Invariants.MinPicks}");
                var seedSet = shelf.Seeds.ToHashSet();
                var returnedIds = similar.Select(p => long.Parse(p.ProviderId)).ToList();
                DoesNotContain(returnedIds, id => seedSet.Contains(id));
                DoesNotContain(returnedIds, id => disliked.Contains(id));
                for (var idx = 0; idx < similar.Count; idx++) {
                    True(similar[idx].LaneFloor <= idx, $"shelf '{shelf.Id}' placed lane pick {similar[idx].ProviderId} at rank {idx} above LaneFloor {similar[idx].LaneFloor}");
                }
                if (shelf.Invariants.MinFranchiseSpacing > 1) {
                    var lastFranchisePos = new Dictionary<int, int>();
                    var pageSlice = similar.Take(40).ToList();
                    for (var idx = 0; idx < pageSlice.Count; idx++) {
                        if (pageSlice[idx].FranchiseId is { } fid) {
                            if (lastFranchisePos.TryGetValue(fid, out var prev)) {
                                True(idx - prev >= shelf.Invariants.MinFranchiseSpacing, $"shelf '{shelf.Id}' repeated franchise {fid} at ranks {prev} and {idx} (< {shelf.Invariants.MinFranchiseSpacing})");
                            }
                            lastFranchisePos[fid] = idx;
                        }
                    }
                }
                if (shelf.Invariants.MaxSeedReasonPer20 > 0) {
                    var pageSlice = similar.Take(40).ToList();
                    for (var start = 0; start + 20 <= pageSlice.Count; start++) {
                        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                        for (var idx = start; idx < start + 20; idx++) {
                            var pick = pageSlice[idx];
                            if (pick.RelationKind is not null && pick.RelatedToTitle is not null) { continue; }
                            var hasBackup = (pick.BecauseOfTitle is not null && pick.FeelSeeds is { Count: > 1 }) || (!pick.AuthorMatch && pick.CoRead && pick.CoReadWithTitle is not null && pick.CoReadSeeds is { Count: > 1 });
                            var key = pick.BecauseOfTitle is not null ? (pick.BecauseOfId ?? $"t:{pick.BecauseOfTitle}") : (!pick.AuthorMatch && pick.CoRead && pick.CoReadWithTitle is not null ? (pick.CoReadWithId ?? $"t:{pick.CoReadWithTitle}") : null);
                            if (key is null || !hasBackup) { continue; }
                            counts[key] = counts.GetValueOrDefault(key) + 1;
                            True(counts[key] <= shelf.Invariants.MaxSeedReasonPer20, $"shelf '{shelf.Id}' named seed {key} {counts[key]} times in window [{start}..{start + 19}] despite backup seeds");
                        }
                    }
                }
                if (!string.IsNullOrEmpty(shelf.Invariants.RequireSideType)) {
                    var dumpPath = Combine(dumpDir, "mangabaka.db");
                    using var dconn = new SqliteConnection($"Data Source={dumpPath};Mode=ReadOnly;Pooling=False");
                    dconn.Open();
                    using var dcmd = dconn.CreateCommand();
                    dcmd.CommandText = $"SELECT COUNT(*) FROM series WHERE id IN ({string.Join(',', returnedIds.Take(40))}) AND LOWER(type) = LOWER($t)";
                    dcmd.Parameters.AddWithValue("$t", shelf.Invariants.RequireSideType);
                    var sideCount = Convert.ToInt32(dcmd.ExecuteScalar());
                    True(sideCount >= shelf.Invariants.MinSideTypeTop40, $"shelf '{shelf.Id}' has {sideCount} '{shelf.Invariants.RequireSideType}' picks in top 40, expected >= {shelf.Invariants.MinSideTypeTop40}");
                }
            }
        } finally {
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", previousConfig);
            Environment.SetEnvironmentVariable("MAKI_SHARED_DUMP_DIR", previousShared);
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
    [Fact] public void Spread_FranchiseCollisionPrefersLaneEligibleFallbackOverPromotingLaneInsert() {
        var laneInsert = new RankedRecommendationPick(SeriesId: 9001, FallbackRating: 0.9, MatchedGenres: [], CandidateTags: [], AuthorMatch: false, CoRecommended: false, CoRead: false, TasteMatch: false, FranchiseId: 202, LaneFloor: 4);
        var franchiseA1 = new RankedRecommendationPick(SeriesId: 1001, FallbackRating: 0.95, MatchedGenres: [], CandidateTags: [], AuthorMatch: false, CoRecommended: false, CoRead: false, TasteMatch: false, FranchiseId: 101, LaneFloor: 0);
        var franchiseA2 = new RankedRecommendationPick(SeriesId: 1002, FallbackRating: 0.85, MatchedGenres: [], CandidateTags: [], AuthorMatch: false, CoRecommended: false, CoRead: false, TasteMatch: false, FranchiseId: 101, LaneFloor: 0);
        var spread = RecommendationService.Spread([franchiseA1, laneInsert, franchiseA2]);
        Equal([1001L, 1002L, 9001L], spread.Select(p => p.SeriesId).ToArray());
    }
}

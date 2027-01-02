using System.Security.Cryptography;
using System.Text;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

/// <summary>
/// Pins what the snapshots that outlive an update contain for a fixed dump. When a hash here has to
/// change, raise that snapshot's number in <see cref="SnapshotFormats"/> in the same commit, or servers
/// keep reading files the old code wrote. The vector index has the same guard in
/// <see cref="VectorIndexBuildParityTests"/>.
/// </summary>
public sealed class SnapshotFormatTests : IDisposable
{
    private readonly DumpDbBuilder _db = new();
    private readonly string _copy = Path.Combine(Path.GetTempPath(), $"maki-format-{Guid.NewGuid():N}.bin");

    public void Dispose()
    {
        File.Delete(_copy);
        _db.Dispose();
    }

    private MangaBakaDumpOptions Options => new(_db.Path, Path.GetTempPath());

    private void Seed()
    {
        string[] titles =
        [
            "Berserk", "Pokémon Adventures", "20th Century Boys", "進撃の巨人", "ガンダム", "Re:Zero - Starting Life",
            "나 혼자만 레벨업", "Ōoku: The Inner Chambers", "D.Gray-man", "JoJo's Bizarre Adventure", "全职高手", "Ｆｕｌｌ Ｗｉｄｔｈ",
        ];
        string[] people =
        [
            "Kentaro Miura", "Itō Junji", "Junji Ito", "CLAMP", "井上雄彦", "Naoki URASAWA", "O'Malley, Bryan", "Anthology",
            "박용제", "Moebius (Jean Giraud)", "ゆうき まさみ", "Various",
        ];
        string[] types = ["manga", "manhwa", "manhua", "novel", "oel"];
        for (var i = 1; i <= 240; i++)
        {
            _db.AddSeries(
                i, $"{titles[i % titles.Length]}{(i % 4 == 0 ? string.Empty : $" {i}")}",
                state: i % 23 == 0 ? "merged" : "active",
                nativeTitle: i % 3 == 0 ? titles[(i + 3) % titles.Length] : null,
                romanizedTitle: i % 5 == 0 ? "Shingeki no Kyojin" : null,
                type: types[i % types.Length],
                authorsJson: i % 19 == 0 ? "not json" : $"""["{people[i % people.Length]}","{people[i * 7 % people.Length]}"]""",
                artistsJson: i % 7 == 0 ? null : $"""["{people[i * 5 % people.Length]}"]""",
                publishersJson: i % 6 == 0 ? """["Shogakukan"]""" : """[{"name": "Kodansha", "type": "Original"}]""",
                rating: i % 11 == 0 ? null : 40 + (i * 7 % 60) + 0.25,
                popularity: i % 9 == 0 ? null : i * 37 % 5000,
                popularityType: i % 9 == 0 ? null : i * 37 % 500);
        }

        _db.BuildSearchIndex();
    }

    /// <summary>The file from its first value on: the key in front of it carries the dump's write time and length.</summary>
    private static string Body(string snapshot)
    {
        using var stream = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        reader.ReadUInt64();
        reader.ReadString();
        return Convert.ToHexString(SHA256.HashData(reader.ReadBytes((int)(stream.Length - stream.Position))));
    }

    [Fact]
    public async Task The_catalogue_snapshot_matches_the_recorded_bytes()
    {
        Seed();
        var cache = new CatalogueIndexCache(Options, NullLogger<CatalogueIndexCache>.Instance);
        var built = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        // Array padding follows the header's length, so the body is written again under a fixed key.
        SnapshotFile.Save(_copy, CatalogueIndexCache.SnapshotMagic, "format", writer =>
        {
            built.Credits.WriteTo(writer);
            built.Terms.WriteTo(writer);
        });

        Assert.Equal(("catalogue-1", "9A41EF6857AFFA7D4E2B090AE37E6CD3771A18F466F3B19AA15BEE2CE754DBAE"), (SnapshotFormats.Catalogue, Body(_copy)));
    }

    [Fact]
    public async Task The_standings_snapshot_matches_the_recorded_bytes()
    {
        Seed();
        var standings = new ScoreStandings(Options, 5);
        await standings.WarmAsync();

        Assert.Equal(("standings-1", "221C7123E9D86C09CC0C28FE0B1337797FA1EA39BF81976F2F8773CC62F02921"), (SnapshotFormats.Standings, Body(standings.SnapshotPath)));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task The_browse_rails_snapshot_matches_the_recorded_bytes()
    {
        SeedBrowseRails();
        var store = new MangaBakaLocalStore(Options, NullLogger<MangaBakaLocalStore>.Instance);
        var safeFilters = new RecommendationFilters(ContentRatings: ContentRating.Allowed(ContentRating.Safe));
        var suggestiveFilters = new RecommendationFilters(ContentRatings: ContentRating.Allowed(ContentRating.Suggestive));

        (BrowseFeed Feed, string Key, string Title)[] feeds =
        [
            (BrowseFeed.Trending, "trending", "discover.rail.trending"),
            (BrowseFeed.Popular, "popular", "discover.rail.popular"),
            (BrowseFeed.New, "new", "discover.rail.new"),
            (BrowseFeed.TopRated, "top-rated", "discover.rail.topRated"),
            (BrowseFeed.PopularManhwa, "popular-manhwa", "discover.rail.popularManhwa"),
            (BrowseFeed.PopularManhua, "popular-manhua", "discover.rail.popularManhua"),
        ];
        string[] genres = ["Action", "Fantasy", "Romance"];

        var rails = new List<SavedBrowseRail>();
        foreach (var (feed, key, title) in feeds)
        {
            var safeItems = await store.GetBrowseAsync(feed, 10, filters: safeFilters);
            Assert.NotEmpty(safeItems);
            // Seed rows with id % 4 != 0 are above Safe and must stay out of Safe rails.
            Assert.All(safeItems, item => Assert.Equal(0, long.Parse(item.ProviderId) % 4));
            var slimSafe = safeItems.Select(i => i.SlimForWire(keepDescription: key == "trending")).ToList();
            rails.Add(new SavedBrowseRail($"{key}-safe", title, feed.ToString(), null, slimSafe));
        }

        // Exercise a looser content-rating ceiling on the same dump so rows on both sides of the gate are pinned.
        var suggestivePopular = await store.GetBrowseAsync(BrowseFeed.Popular, 10, filters: suggestiveFilters);
        Assert.NotEmpty(suggestivePopular);
        Assert.Contains(suggestivePopular, item => long.Parse(item.ProviderId) % 4 == 1);
        Assert.DoesNotContain(suggestivePopular, item => long.Parse(item.ProviderId) % 4 is 2 or 3);
        rails.Add(new SavedBrowseRail(
            "popular-suggestive", "discover.rail.popular", BrowseFeed.Popular.ToString(), null,
            suggestivePopular.Select(i => i.SlimForWire(keepDescription: false)).ToList()));

        var byGenre = await store.GetGenreBrowseBatchAsync(genres, 10, safeFilters);
        foreach (var genre in genres)
        {
            Assert.True(byGenre.TryGetValue(genre, out var items) && items.Count > 0, $"Missing genre rail {genre}");
            Assert.All(items, item => Assert.Equal(0, long.Parse(item.ProviderId) % 4));
            rails.Add(new SavedBrowseRail(
                $"genre-{genre.ToLowerInvariant()}", "discover.rail.popularInGenre",
                BrowseFeed.GenreSpotlight.ToString(), genre,
                items.Select(i => i.SlimForWire(keepDescription: true)).ToList()));
        }

        var file = new BrowseRailFile(Options)
        {
            Time = new FixedTime(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero)),
        };
        var stamp = file.CurrentStamp("format")!;
        Assert.True(file.Save("format", stamp, rails));
        try
        {
            Assert.Equal(("rails-1", "C484A98E69658B1D0345FCED0682FB5517DC382D990515ED93AD9711BD322E76"), (SnapshotFormats.Rails, Body(file.PathFor("format"))));
        }
        finally
        {
            File.Delete(file.PathFor("format"));
        }
    }

    private void SeedBrowseRails()
    {
        string[] types = ["manga", "manhwa", "manhua"];
        string[] ratings = ["safe", "suggestive", "erotica", "pornographic"];
        string[] genreSets =
        [
            """["Action","Fantasy"]""",
            """["Fantasy","Romance"]""",
            """["Romance","Action"]""",
        ];

        using var batch = _db.BeginBatch();
        for (var i = 1; i <= 120; i++)
        {
            var pop = i * 5;
            var day = new DateOnly(2025, 1, 1).AddDays(i);
            _db.AddSeries(
                i,
                $"Browse Title {i}",
                state: "active",
                description: $"Synopsis {i}",
                year: 2020 + (i % 6),
                status: i % 2 == 0 ? "completed" : "releasing",
                type: types[i % types.Length],
                contentRating: ratings[i % ratings.Length],
                totalChapters: (i * 4).ToString(),
                rating: 60 + (i % 35) + 0.5,
                genresJson: genreSets[i % genreSets.Length],
                coverUrl: $"https://cdn.example.test/cover-{i}.jpg",
                popularity: pop,
                popularityHistory1W: pop + 120 + (i % 7) * 30,
                popularityHistory1Mo: pop + 200,
                popularityHistory3Mo: i % 4 == 0 ? null : pop + 300,
                publishedStartDate: i % 15 == 0 ? "2099-01-01" : day.ToString("yyyy-MM-dd"),
                popularityType: i);
        }
    }
}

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
        Seed();
        var store = new MangaBakaLocalStore(Options, NullLogger<MangaBakaLocalStore>.Instance);
        var items = await store.GetBrowseAsync(BrowseFeed.Popular, 10);
        var file = new BrowseRailFile(Options)
        {
            Time = new FixedTime(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero)),
        };
        var stamp = file.CurrentStamp("format")!;
        Assert.True(file.Save("format", stamp, [new SavedBrowseRail("popular", "discover.rail.popular", "Popular", null, items)]));
        try
        {
            Assert.Equal(("rails-1", "0520E70D9807C84A14356445BAA8BF447D0E1E5237B399953474A47454AD3BB1"), (SnapshotFormats.Rails, Body(file.PathFor("format"))));
        }
        finally
        {
            File.Delete(file.PathFor("format"));
        }
    }
}

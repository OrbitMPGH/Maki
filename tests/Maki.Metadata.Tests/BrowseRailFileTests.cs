using Maki.Core.Entities;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public sealed class BrowseRailFileTests : IDisposable
{
    private readonly DumpDbBuilder _db = new();
    private readonly BrowseRailFile _file;

    public BrowseRailFileTests() => _file = new BrowseRailFile(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()));

    public void Dispose()
    {
        File.Delete(_file.PathFor("test"));
        _db.Dispose();
    }

    private static MangaBakaRecommendation Card(string id) => new(
        id, $"Title {id}", null, null, null, SeriesStatus.Unknown, null, null, [], [], false, null, null);

    /// <summary>
    /// A field added to what a browse card is read with has to be added to the file too, or no rail is
    /// ever saved again.
    /// </summary>
    [Fact]
    public async Task What_the_store_reads_for_a_rail_is_kept_whole()
    {
        for (var i = 1; i <= 5; i++)
        {
            _db.AddSeries(i, $"Manga {i}", type: "manga", rating: 80 - i, popularityType: i);
        }

        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db.Path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE series SET cover_raw_url = 'https://cdn/' || id, cover_x250_x1 = 'x1/' || id, cover_x250_x2 = 'x2/' || id,
                    description = 'About ' || id, year = 2000 + id, total_chapters = id * 10,
                    popularity_global_current = id * 10, popularity_global_history_1w = id * 20,
                    popularity_global_history_1mo = id * 30
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance);
        var cards = await store.GetBrowseAsync(BrowseFeed.Trending, 5);
        Assert.Equal(5, cards.Count);
        Assert.NotNull(cards[0].Climb);

        var stamp = _file.CurrentStamp("build")!;
        Assert.True(_file.Save("test", stamp, [new SavedBrowseRail("trending", "title", "Trending", null, cards)]));

        var rail = Assert.Single(_file.TryRead("test", stamp.Source)!.Value.Rails);
        Assert.Equal(("trending", "title", "Trending", null), (rail.Key, rail.Title, rail.Feed, rail.Genre));
        Assert.Equal(cards, rail.Items);
    }

    [Fact]
    public void A_card_with_a_field_the_file_does_not_keep_is_refused()
    {
        var stamp = _file.CurrentStamp("build")!;

        Assert.False(_file.Save("test", stamp, [new SavedBrowseRail("k", "t", "f", "g", [Card("1") with { MatchedTags = ["Isekai"] }])]));
        Assert.False(_file.Save("test", stamp, [new SavedBrowseRail("k", "t", "f", "g", [Card("1") with { FranchiseId = 3 }])]));
        Assert.Null(_file.TryRead("test", stamp.Source));
    }

    [Fact]
    public void Another_build_name_or_a_cut_off_file_reads_as_nothing()
    {
        var stamp = _file.CurrentStamp("build")!;
        Assert.True(_file.Save("test", stamp, [new SavedBrowseRail("k", "t", "f", "g", [Card("1"), Card("2")])]));

        Assert.Equal([Card("1"), Card("2")], _file.TryRead("test", stamp.Source)!.Value.Rails[0].Items);
        Assert.Null(_file.TryRead("test", _file.CurrentStamp("other")!.Source));

        var bytes = File.ReadAllBytes(_file.PathFor("test"));
        File.WriteAllBytes(_file.PathFor("test"), bytes[..^12]);
        Assert.Null(_file.TryRead("test", stamp.Source));

        // A string whose length cannot be read, first in the key and then in a card.
        foreach (var at in new[] { 8, bytes.AsSpan().IndexOf("\u0007Title 1"u8) })
        {
            var damaged = bytes.ToArray();
            damaged.AsSpan(at, 6).Fill(0xFF);
            File.WriteAllBytes(_file.PathFor("test"), damaged);
            Assert.Null(_file.TryRead("test", stamp.Source));
        }
    }

    [Fact]
    public void Without_a_dump_there_is_no_stamp()
    {
        Assert.Null(new BrowseRailFile(new MangaBakaDumpOptions("", "")).CurrentStamp("build"));
        Assert.Null(new BrowseRailFile(new MangaBakaDumpOptions(_db.Path + ".none", "")).CurrentStamp("build"));
    }
}

using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>What the AltTitles column reads as, whatever wrote it.</summary>
public class StoredTitlesTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("""[{"Title":"Berserk","Language":"en"},{"Title":"\u30d9\u30eb","Language":null}]""", "Berserk|en;ベル|")]
    [InlineData("""[{"Language":"\uD800"}]""", "")]
    [InlineData("""[{"language":"ja","TITLE":"ベルセルク 🗡"}]""", "ベルセルク 🗡|ja")]
    [InlineData("""["Old \"form\"", "", "Another"]""", "Old \"form\"|;Another|")]
    [InlineData("""[{"Extra":{"Title":"no"},"Title":"Yes","More":[1,[2]],"Language":"es"}, 5, [["x"]], null, "Last"]""", "Yes|es;Last|")]
    [InlineData("""[{"Title":"First","Title":"Second"},{"Title":7,"title":"Late"},{"Language":"en"},{"Title":" "},{"Title":"Num","Language":3}]""", "First|;Num|")]
    [InlineData("""[{"Title":"Cut off"}""", "")]
    [InlineData("""[{"Title":"Trailing"}] x""", "")]
    [InlineData("""{"Title":"Not a list"}""", "")]
    [InlineData("null", "")]
    [InlineData("nonsense", "")]
    [InlineData("  ", "")]
    [InlineData("[]", "")]
    public void Alternative_titles_read_whatever_wrote_them(string stored, string expected)
    {
        var id = _db.SeedSeries("Titles");
        using var db = _db.NewContext();
        db.Database.ExecuteSql($"UPDATE Series SET AltTitles = {stored} WHERE Id = {id}");

        var titles = db.Series.AsNoTracking().Where(s => s.Id == id).Select(s => s.AltTitles).Single();

        Assert.Equal(expected, string.Join(';', titles.Select(t => $"{t.Title}|{t.Language}")));
    }
}

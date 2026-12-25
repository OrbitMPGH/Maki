using System.Globalization;
using Maki.Sources.Common;

namespace Maki.Sources.Tests;

public class UtcDateTests
{
    [Theory]
    [InlineData("2026-03-04T05:06:07Z")]
    [InlineData("2026-03-04T05:06:07")]
    [InlineData("2026-03-04T07:06:07+02:00")]
    public void Parse_returns_utc_whatever_zone_the_text_names(string text)
    {
        var date = UtcDate.Parse(text);

        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7), date);
        Assert.Equal(DateTimeKind.Utc, date!.Value.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("3 days ago")]
    public void Unreadable_text_is_null(string? text)
    {
        Assert.Null(UtcDate.Parse(text));
        Assert.Null(UtcDate.ParseExact(text, "yyyy-MM-dd"));
    }

    [Fact]
    public void ParseExact_uses_the_culture_and_rejects_another_format()
    {
        Assert.Equal(
            new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc),
            UtcDate.ParseExact("04 marzo 2026", "dd MMMM yyyy", CultureInfo.GetCultureInfo("it-IT")));
        Assert.Null(UtcDate.ParseExact("04 marzo 2026", "dd MMMM yyyy"));
        Assert.Null(UtcDate.ParseExact("2026/03/04", "yyyy-MM-dd"));
    }
}

using System.Text.Json;
using Maki.Core.Entities;
using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Tests;

public class MangaBakaRecommendationWireTests
{
    [Fact]
    public void SlimForWireDropsDescriptionAndDerivableCoverUrls()
    {
        var rec = new MangaBakaRecommendation(
            ProviderId: "123",
            Title: "Example",
            CoverUrl: "https://images.mangabaka.dev/raw.png",
            Year: 2024,
            Description: "A long synopsis that rail cards never render.",
            Status: SeriesStatus.Ongoing,
            Rating: 8.5,
            TotalChapters: 42,
            MatchedGenres: ["Action"],
            MatchedTags: [],
            AuthorMatch: false,
            RelationKind: null,
            RelatedToTitle: null,
            ThumbUrl: "https://cdn.mangabaka.dev/imgproxy/plain/x250@1/abc123",
            ThumbUrlHiDpi: "https://cdn.mangabaka.dev/imgproxy/plain/x250@2/abc123",
            FranchiseId: 7,
            ThumbHash: "GRYOPQgHiH+GVpgXeGR4Z3iAmGQJ");

        var slim = rec.SlimForWire();

        Assert.Null(slim.Description);
        Assert.Null(slim.CoverUrl);
        Assert.Null(slim.ThumbUrlHiDpi);
        Assert.Equal(rec.ThumbUrl, slim.ThumbUrl);
        Assert.Equal(rec.ThumbHash, slim.ThumbHash);

        var json = JsonSerializer.Serialize(slim, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.DoesNotContain("\"description\"", json);
        Assert.DoesNotContain("\"coverUrl\"", json);
        Assert.DoesNotContain("\"thumbUrlHiDpi\"", json);
        Assert.DoesNotContain("\"franchiseId\"", json);
        Assert.DoesNotContain("\"authorMatch\"", json);
        Assert.Equal(rec.ThumbHash, JsonDocument.Parse(json).RootElement.GetProperty("thumbHash").GetString());
    }

    [Fact]
    public void SlimForWireKeepsDescriptionWhenRequestedAndKeepsCoverUrlWithoutThumb()
    {
        var rec = new MangaBakaRecommendation(
            ProviderId: "456",
            Title: "Hero",
            CoverUrl: "https://images.mangabaka.dev/hero.png",
            Year: null,
            Description: "Hero blurb",
            Status: SeriesStatus.Ongoing,
            Rating: null,
            TotalChapters: null,
            MatchedGenres: [],
            MatchedTags: [],
            AuthorMatch: false,
            RelationKind: null,
            RelatedToTitle: null,
            ThumbUrl: null,
            ThumbUrlHiDpi: null);

        var slim = rec.SlimForWire(keepDescription: true);

        Assert.Equal("Hero blurb", slim.Description);
        Assert.Equal("https://images.mangabaka.dev/hero.png", slim.CoverUrl);
    }
}

using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Quality;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Tests;

public sealed partial class PageConversionPreviewTests
{
    private static PageConversionController.ScopeRequest PlanWithAggregatorRule(string action = "convert") =>
        new("webp", "balanced", false,
            [new PageConversionController.RuleDto(null, "Scraped", new PageConversionConditions(Tiers: ["aggregator"]), action,
                action == "convert" ? "high" : null)]);

    private async Task<IReadOnlyList<PageConversionSample>> RowSamples(PageConversionController.ScopeRequest plan, int row,
        string kind)
    {
        var result = Assert.IsType<OkObjectResult>(
            await Controller().RowSamples(new PageConversionController.RowSamplesRequest(plan, row, kind), CancellationToken.None));
        return Assert.IsType<PageConversionController.SamplesDto>(result.Value).Samples;
    }

    [Fact]
    public async Task Row_samples_come_from_the_files_that_row_converts_and_are_of_the_kind_asked_for()
    {
        var manga = AddFile(_world.SeriesId, "Series", 1, QualityTier.Scanlator, Grey);
        var manhwaId = AddSeries("Strip", SeriesTypes.Manhwa);
        var scraped = AddFile(manhwaId, "Strip", 1, QualityTier.Aggregator, Colour);
        AddFile(AddSeries("Scraped manga", SeriesTypes.Manga), "Scraped manga", 1, QualityTier.Aggregator, Grey);
        var plan = PlanWithAggregatorRule();

        var ruleColour = await RowSamples(plan, 0, "colour");
        var ruleGrey = await RowSamples(plan, 0, "greyscale");
        var restGrey = await RowSamples(plan, -1, "greyscale");
        var restColour = await RowSamples(plan, -1, "colour");

        Assert.Equal(scraped.FileId, Assert.Single(ruleColour).FileId);
        Assert.Equal("colour", ruleColour[0].Reason);
        Assert.Equal("Scraped manga", Assert.Single(ruleGrey).SeriesTitle);
        Assert.Equal(manga.FileId, Assert.Single(restGrey).FileId);
        Assert.Equal("greyscale", restGrey[0].Reason);
        Assert.Empty(restColour);
    }

    // White with a strip of noise at the top: large enough to be looked at, with next to nothing on it.
    private static byte[] NearlyBlank(int seed)
    {
        const int w = 800, h = 1200;
        var image = new Raster(w, h, bands: 3);
        var random = new Random(seed);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var tone = y < 40 ? (byte)random.Next(256) : (byte)255;
            image[x, y] = new Rgba(tone, tone, tone);
        }

        return image.EncodeJpeg(95);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(5)] // The High stop keeps this one, and still it shows more than a blank page does.
    public async Task A_nearly_blank_page_gives_way_to_a_fuller_one(int quality)
    {
        Assert.True(NearlyBlank(3).Length > PageConversion.MinPageBytes);
        Assert.True(PageConversion.Convert(NearlyBlank(3), ".jpg", High).Converted);
        Assert.Equal(quality == 90, PageConversion.Convert(Noise(500, 750, 4, quality), ".jpg", High).Converted);
        AddFile(_world.SeriesId, "Series", 1, QualityTier.Scanlator, i => i == 4 ? Noise(500, 750, i, quality) : NearlyBlank(i), pages: 9);

        var sample = Assert.Single(await RowSamples(PlanWithAggregatorRule(), -1, "greyscale"));

        Assert.Equal(4, sample.Page);
    }

    [Fact]
    public async Task A_skip_rule_has_no_row_samples_and_bad_requests_are_refused()
    {
        AddFile(AddSeries("Strip", SeriesTypes.Manhwa), "Strip", 1, QualityTier.Aggregator, Colour);

        Assert.Empty(await RowSamples(PlanWithAggregatorRule("skip"), 0, "colour"));

        Assert.IsType<BadRequestObjectResult>(await Controller().RowSamples(
            new PageConversionController.RowSamplesRequest(PlanWithAggregatorRule(), 0, "sepia"), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().RowSamples(
            new PageConversionController.RowSamplesRequest(PlanWithAggregatorRule(), 1, "colour"), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().RowSamples(
            new PageConversionController.RowSamplesRequest(null, -1, "colour"), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().RowSamples(
            new PageConversionController.RowSamplesRequest(PlanWithAggregatorRule() with { Stop = "best" }, -1, "colour"),
            CancellationToken.None));
    }
}

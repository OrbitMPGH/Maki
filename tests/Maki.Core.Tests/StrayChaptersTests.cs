using Maki.Core.Sources;

namespace Maki.Core.Tests;

public class StrayChaptersTests
{
    private static decimal[] Find(int? total, int limit, params decimal[] numbers) =>
        [.. StrayChapters.Find(numbers.Select(n => (decimal?)n), total, limit).Order()];

    private static decimal[] Run(int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(n => (decimal)n)];

    [Fact]
    public void A_number_far_past_the_total_is_stray() =>
        Assert.Equal([9000m], Find(52, 20, [.. Run(1, 52), 9000m]));

    [Fact]
    public void Chapters_that_run_on_past_a_stale_total_are_kept() =>
        Assert.Equal([5000m], Find(13, 20, [.. Run(1, 115), 5000m]));

    [Fact]
    public void A_few_numbers_together_past_a_jump_are_stray() =>
        Assert.Equal([100m, 100.5m, 108m], Find(72, 20, [.. Run(1, 73), 100m, 100.5m, 108m]));

    [Theory]
    [InlineData(204, true)]
    [InlineData(205, false)]
    public void A_run_past_a_jump_is_the_sources_own_numbering(int last, bool stray) =>
        Assert.Equal(stray, Find(50, 20, [.. Run(1, 50), .. Run(201, last)]).Length > 0);

    [Theory]
    [InlineData(72, false)]
    [InlineData(73, true)]
    public void The_limit_itself_is_allowed(int number, bool stray) =>
        Assert.Equal(stray, Find(52, 20, 52m, number).Length > 0);

    [Fact]
    public void Nothing_is_stray_without_a_total_or_with_the_limit_off()
    {
        Assert.Empty(Find(null, 20, 1m, 9000m));
        Assert.Empty(Find(0, 20, 1m, 9000m));
        Assert.Empty(Find(52, 0, 1m, 9000m));
    }
}

namespace Maki.Core.Tests;

public class UnixTimeTests
{
    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    [InlineData(253402300800)]
    public void A_time_no_date_can_hold_is_null(long seconds) => Assert.Null(UnixTime.FromSeconds(seconds));

    [Fact]
    public void Times_in_range_convert()
    {
        Assert.Equal(new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero), UnixTime.FromSeconds(1_700_000_000));
        Assert.Equal(UnixTime.FromSeconds(1_700_000_000), UnixTime.FromMilliseconds(1_700_000_000_000));
        Assert.Equal(9999, UnixTime.FromSeconds(253402300799)!.Value.Year);
        Assert.Null(UnixTime.FromMilliseconds(long.MaxValue));
        Assert.Null(UnixTime.FromMilliseconds(long.MinValue));
    }
}

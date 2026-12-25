using Maki.Core.Reading;

namespace Maki.Core.Tests;

public class ReadRangeTests
{
    private const long Directory = 1000 * Mb;
    private const long Mb = 1024 * 1024;

    [Fact]
    public void The_first_entry_is_dropped_too_although_the_file_stood_at_its_directory()
    {
        var read = new ReadRange(8 * Mb);

        Assert.Null(read.Next(Directory, 100 * Mb, true));
        Assert.Equal((0, 100 * Mb), read.Next(100 * Mb, Mb, true));
        Assert.Null(read.Next(101 * Mb, Mb, true));
    }

    [Fact]
    public void Small_entries_are_dropped_together_once_they_fill_the_window()
    {
        var read = new ReadRange(8 * Mb);

        Assert.Null(read.Next(Directory, 5 * Mb, true));
        Assert.Null(read.Next(5 * Mb, 5 * Mb, true));
        Assert.Equal((0, 10 * Mb), read.Next(10 * Mb, 5 * Mb, true));
        Assert.Null(read.Next(15 * Mb, 5 * Mb, true));
        Assert.Equal((10 * Mb, 10 * Mb), read.Next(20 * Mb, 5 * Mb, true));
    }

    [Fact]
    public void What_is_needed_again_stays_until_it_is_not()
    {
        var read = new ReadRange(8 * Mb);

        Assert.Null(read.Next(Directory, 20 * Mb, true));
        Assert.Null(read.Next(20 * Mb, 20 * Mb, false));
        Assert.Equal((0, 40 * Mb), read.Next(40 * Mb, Mb, true));
    }

    [Fact]
    public void Entries_out_of_file_order_never_drop_what_was_skipped()
    {
        var read = new ReadRange(8 * Mb);

        // The first entry lies at 300 MB, the second at 100, the third at 200.
        Assert.Null(read.Next(Directory, 10 * Mb, true));
        Assert.Null(read.Next(310 * Mb, 10 * Mb, true));
        Assert.Null(read.Next(110 * Mb, 10 * Mb, true));
        Assert.Null(read.Next(210 * Mb, 10 * Mb, true));
        Assert.Equal((210 * Mb, 10 * Mb), read.Next(220 * Mb, 10 * Mb, true));
    }
}

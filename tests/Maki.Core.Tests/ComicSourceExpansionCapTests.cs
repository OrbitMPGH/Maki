using Maki.Core.Import;
using Maki.Core.Reading;
using Xunit;

namespace Maki.Core.Tests;

/// <summary>
/// The import repack copies untrusted archives into the library. Without a cap a few MB of crafted
/// archive expanded until the library volume was full; page conversion caps the same input.
/// </summary>
public class ComicSourceExpansionCapTests
{
    [Fact]
    public void An_entry_past_its_cap_is_refused_as_unreadable()
    {
        long expanded = 0;
        using var to = new MemoryStream();

        Assert.Throws<InvalidDataException>(() =>
            ComicSourceConverter.CopyCapped(new MemoryStream(new byte[11]), to, entryCap: 10, ref expanded));
    }

    [Fact]
    public void An_archive_past_the_expanded_total_is_refused_even_when_each_entry_fits()
    {
        long expanded = ArchiveHealthAnalyzer.MaxExpandedBytes - 5;
        using var to = new MemoryStream();

        Assert.Throws<InvalidDataException>(() =>
            ComicSourceConverter.CopyCapped(new MemoryStream(new byte[6]), to, entryCap: 100, ref expanded));
    }

    [Fact]
    public void An_entry_within_both_caps_is_copied_whole()
    {
        long expanded = 0;
        using var to = new MemoryStream();

        ComicSourceConverter.CopyCapped(new MemoryStream(new byte[10]), to, entryCap: 10, ref expanded);

        Assert.Equal((10L, 10L), (to.Length, expanded));
    }
}

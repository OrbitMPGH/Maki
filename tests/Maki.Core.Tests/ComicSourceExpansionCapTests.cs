using System.IO.Compression;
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
    public void A_comic_inside_a_zip_unpacks_in_a_folder_of_its_own_and_leaves_nothing()
    {
        var dir = Directory.CreateTempSubdirectory("maki-nested-").FullName;
        try
        {
            using var inner = new MemoryStream();
            using (var comic = new ZipArchive(inner, ZipArchiveMode.Create, leaveOpen: true))
            using (var page = comic.CreateEntry("001.jpg").Open())
            {
                page.Write([0xFF, 0xD8, 0xFF, 0xE0]);
            }

            var pack = Path.Combine(dir, "pack.zip");
            using (var outer = ZipFile.Open(pack, ZipArchiveMode.Create))
            using (var entry = outer.CreateEntry("Series c001.cbz").Open())
            {
                entry.Write(inner.ToArray());
            }

            var reservedBefore = SevenZipStaging.ReservedBytes;
            string workspace;
            using (var staged = ComicSourceConverter.ExtractEntry(pack, "Series c001.cbz", Path.Combine(dir, "out.cbz")))
            {
                Assert.Equal(inner.ToArray(), File.ReadAllBytes(staged.ExtractedFilePath));
                Assert.StartsWith(SevenZipStaging.WorkspacePrefix, Path.GetFileName(staged.WorkspaceDir));
                Assert.True(SevenZipStaging.ReservedBytes >= inner.Length);
                workspace = staged.WorkspaceDir;
            }

            Assert.False(Directory.Exists(workspace));
            Assert.True(SevenZipStaging.ReservedBytes <= reservedBefore + inner.Length);
            Assert.False(File.Exists(Path.Combine(dir, "out.cbz")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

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

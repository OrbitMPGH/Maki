using Maki.Api.Jobs;
using Maki.Api.Services;

namespace Maki.Api.Tests;

public sealed class ReaderCachePruneTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-reader-prune-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Touch(params string[] names)
    {
        foreach (var name in names)
        {
            File.WriteAllBytes(Path.Combine(_dir, name), [1]);
        }
    }

    private string[] Left() => Directory.GetFiles(_dir).Select(Path.GetFileName).Order().ToArray()!;

    [Fact]
    public void Keeps_only_the_newest_stamp_of_the_current_size()
    {
        Touch("500-100-0.jpg", "500-100-1.full.jpg", "500-200-0.jpg", "500-200-0.full.jpg");

        HousekeepingJob.PruneReaderCacheDir(_dir, "500");

        Assert.Equal(["500-200-0.full.jpg", "500-200-0.jpg"], Left());
    }

    [Fact]
    public void Trims_what_was_served_longest_ago_once_over_the_limit()
    {
        for (var i = 0; i < 10; i++)
        {
            var path = Path.Combine(_dir, $"500-200-{i}.full.jpg");
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-20 + i));
        }

        // Asked for again today.
        Assert.True(ReaderPageCache.Hit(Path.Combine(_dir, "500-200-0.full.jpg")));

        ReaderPageCache.Trim(_dir, 1000);
        Assert.Equal(10, Left().Length);

        // A render being written, and one sent a moment ago, are never the ones to go.
        File.WriteAllBytes(Path.Combine(_dir, "500-200-10.full.jpg.tmp"), new byte[900]);
        ReaderPageCache.Trim(_dir, 1);
        Assert.Equal(["500-200-0.full.jpg", "500-200-10.full.jpg.tmp"], Left());
    }

    [Fact]
    public void Trims_down_to_a_tenth_under_the_limit()
    {
        for (var i = 0; i < 10; i++)
        {
            var path = Path.Combine(_dir, $"500-200-{i}.full.jpg");
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-20 + i));
        }

        Assert.True(ReaderPageCache.Hit(Path.Combine(_dir, "500-200-0.full.jpg")));
        ReaderPageCache.Trim(_dir, 500);
        Assert.Equal(["500-200-0.full.jpg", "500-200-7.full.jpg", "500-200-8.full.jpg", "500-200-9.full.jpg"], Left());
    }

    [Fact]
    public void Drops_other_sizes_and_the_old_unstamped_names()
    {
        Touch("400-300-0.jpg", "500-0.jpg", "500-7.full.jpg", "500-200-3.jpg");

        HousekeepingJob.PruneReaderCacheDir(_dir, "500");

        Assert.Equal(["500-200-3.jpg"], Left());
    }

    [Fact]
    public void Prunes_superseded_webp_thumbnails_alongside_jpegs()
    {
        Touch("500-100-0.jpg", "500-100-0.webp", "400-300-0.webp", "500-200-0.jpg", "500-200-0.webp");

        HousekeepingJob.PruneReaderCacheDir(_dir, "500");

        Assert.Equal(["500-200-0.jpg", "500-200-0.webp"], Left());
    }

    [Fact]
    public void Webp_thumbnails_count_towards_the_limit()
    {
        for (var i = 0; i < 10; i++)
        {
            var path = Path.Combine(_dir, $"500-200-{i}.{(i % 2 == 0 ? "webp" : "jpg")}");
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-20 + i));
        }

        ReaderPageCache.Trim(_dir, 500);

        Assert.Equal(["500-200-6.webp", "500-200-7.jpg", "500-200-8.webp", "500-200-9.jpg"], Left());
    }

    [Fact]
    public void Prune_keeps_the_pictures_of_a_file_with_several_folders()
    {
        Touch($"500-200{ReaderPageOrder.Mark}-0.jpg", $"500-200{ReaderPageOrder.Mark}-0.webp", $"500-100{ReaderPageOrder.Mark}-0.webp");

        HousekeepingJob.PruneReaderCacheDir(_dir, "500");

        Assert.Equal([$"500-200{ReaderPageOrder.Mark}-0.jpg", $"500-200{ReaderPageOrder.Mark}-0.webp"], Left());
    }
}

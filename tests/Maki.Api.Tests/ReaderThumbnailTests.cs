using System.IO.Compression;
using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Images;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class ReaderThumbnailTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_page_becomes_a_200px_jpeg_with_its_own_shape(bool jpeg)
    {
        var page = new Raster(2000, 3000, new Rgba(120, 60, 200), bands: 3);

        var thumbnail = ImageCodec.Identify(ReaderThumbnailCache.Render(jpeg ? page.EncodeJpeg(75) : page.EncodePng()));

        Assert.Equal(new ImageHeader(200, 300, ImageFormat.Jpeg), thumbnail);
    }

    [Fact]
    public void A_narrower_page_is_scaled_up_so_the_strip_stays_even()
    {
        var thumbnail = ImageCodec.Identify(ReaderThumbnailCache.Render(new Raster(150, 300).EncodePng()));

        Assert.Equal(200, thumbnail.Width);
        Assert.Equal(400, thumbnail.Height);
    }

    [Fact]
    public void Transparency_lands_on_white_not_black()
    {
        var page = new Raster(400, 600, new Rgba(0, 0, 0, 0));

        var thumbnail = Raster.Decode(ReaderThumbnailCache.Render(page.EncodePng()), bands: 3);

        var pixel = thumbnail[100, 150];
        Assert.True(pixel.R > 245 && pixel.G > 245 && pixel.B > 245, $"expected white, got {pixel}");
    }

    [Fact]
    public void The_strip_webp_is_a_200px_webp()
    {
        var page = new Raster(1000, 1500, new Rgba(30, 140, 90), bands: 3).EncodeJpeg(85);

        Assert.Equal(new ImageHeader(200, 300, ImageFormat.Webp), ImageCodec.Identify(ReaderThumbnailCache.RenderWebp(page)));
    }

    [Fact]
    public async Task Requests_for_one_uncached_thumbnail_share_one_render()
    {
        var root = Directory.CreateTempSubdirectory("maki-thumb-flight-").FullName;
        try
        {
            var path = Path.Combine(root, "ch.cbz");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                foreach (var i in Enumerable.Range(1, 3))
                {
                    using var stream = zip.CreateEntry($"{i:000}.jpg", CompressionLevel.NoCompression).Open();
                    stream.Write(new Raster(800, 1200, new Rgba((byte)(i * 60), 90, 30), bands: 3).EncodeJpeg(80));
                }
            }

            var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
            var info = await archives.GetAsync(1, new FileInfo(path).Length, 0, path);
            var reader = new ReaderService(null!, archives, null!, null!, null!, NullLogger<ReaderService>.Instance);
            var slice = new ReaderService.PageSlice(1, 1, path, new FileInfo(path).Length, info.Pages, 0, info.Pages.Count, 1);
            var thumbnails = new ReaderThumbnailCache(new AppPaths(Path.Combine(root, "config")), reader,
                NullLogger<ReaderThumbnailCache>.Instance);

            var results = await Task.WhenAll(Enumerable.Range(0, 24)
                .Select(_ => Task.Run(() => thumbnails.GetOrRenderAsync(slice, 1, CancellationToken.None))));

            Assert.All(results, r => Assert.Equal(results[0], r));
            Assert.True(File.Exists(results[0]));
            Assert.Equal(1, archives.Handles.StoredReads);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The order of folders in an archive changed after v0.42.0, and what was cached by page number is another page's picture.</summary>
    [Fact]
    public async Task A_file_with_several_folders_does_not_get_the_pictures_of_the_old_page_order()
    {
        var root = Directory.CreateTempSubdirectory("maki-thumb-order-").FullName;
        try
        {
            var path = Path.Combine(root, "v1.cbz");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                foreach (var folder in new[] { "Ch 1 extra", "Ch 1" })
                {
                    using var stream = zip.CreateEntry($"{folder}/001.jpg", CompressionLevel.NoCompression).Open();
                    stream.Write(new Raster(400, 600, new Rgba(30, 90, 30), bands: 3).EncodeJpeg(80));
                }
            }

            var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
            var size = new FileInfo(path).Length;
            var info = await archives.GetAsync(1, size, 0, path);
            Assert.Equal("Ch 1/001.jpg", info.Pages[0]);
            var slice = new ReaderService.PageSlice(1, 1, path, size, info.Pages, 0, info.Pages.Count, 1);
            var paths = new AppPaths(Path.Combine(root, "config"));
            var old = Path.Combine(paths.ReaderCacheDir, "1", $"{slice.ArchiveVersion}-0.webp");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            await File.WriteAllBytesAsync(old, [1]);
            var thumbnails = new ReaderThumbnailCache(
                paths, new ReaderService(null!, archives, null!, null!, null!, NullLogger<ReaderService>.Instance), NullLogger<ReaderThumbnailCache>.Instance);

            var served = await thumbnails.GetOrRenderAsync(slice, 0, CancellationToken.None, webp: true);

            Assert.NotEqual(old, served);
            Assert.Equal(200, ImageCodec.Identify(await File.ReadAllBytesAsync(served!)).Width);

            // The upscaled pages go by the same rule, and their cache knows the new names.
            var key = Maki.Api.Services.Upscaling.UpscaleWorkKey.Of(slice, 0, "span-s", "-w1f");
            Assert.Equal(slice.ArchiveVersion + ReaderPageOrder.Mark, key.ArchiveVersion);
            var match = Maki.Api.Services.Upscaling.UpscaleCache.FileName().Match(
                $"{key.ArchiveVersion}{key.Marks}-{key.AbsIndex}.{key.Model}.{Maki.Api.Services.Upscaling.UpscaleCache.Generation}.webp");
            Assert.Equal([size.ToString(), "1", "0", "span-s"], match.Groups.Values.Skip(1).Take(4).Select(g => g.Value));

            // One folder, or none, keeps its name and with it what is cached.
            Assert.Equal("", ReaderPageOrder.Tag(["Ch 1/001.jpg", "Ch 1/002.jpg"]));
            Assert.Equal("", ReaderPageOrder.Tag(["001.jpg", "002.jpg"]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task One_render_runs_per_key_and_the_rest_wait_for_it()
    {
        var key = "flight-" + Guid.NewGuid().ToString("N");
        var renders = 0;
        var release = new TaskCompletionSource();

        var callers = Enumerable.Range(0, 16).Select(_ => ReaderPageCache.SingleFlightAsync(key, async _ =>
        {
            Interlocked.Increment(ref renders);
            await release.Task;
            return "done";
        }, CancellationToken.None)).ToList();
        release.SetResult();

        Assert.All(await Task.WhenAll(callers), r => Assert.Equal("done", r));
        Assert.Equal(1, renders);
    }

    [Fact]
    public async Task A_waiter_takes_over_a_render_whose_caller_gave_up()
    {
        var key = "flight-" + Guid.NewGuid().ToString("N");
        var renders = 0;
        using var gaveUp = new CancellationTokenSource();
        var first = ReaderPageCache.SingleFlightAsync(key, async token =>
        {
            Interlocked.Increment(ref renders);
            await Task.Delay(Timeout.Infinite, token);
            return "never";
        }, gaveUp.Token);
        var second = ReaderPageCache.SingleFlightAsync(key, _ =>
        {
            Interlocked.Increment(ref renders);
            return Task.FromResult<string?>("second");
        }, CancellationToken.None);

        await gaveUp.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal("second", await second);
        Assert.Equal(2, renders);
    }

    [Fact]
    public async Task A_failed_render_reaches_its_waiters_and_the_next_request_tries_again()
    {
        var key = "flight-" + Guid.NewGuid().ToString("N");
        var release = new TaskCompletionSource();
        var failing = ReaderPageCache.SingleFlightAsync(key, async _ =>
        {
            await release.Task;
            throw new IOException("share went away");
        }, CancellationToken.None);
        var waiter = ReaderPageCache.SingleFlightAsync(key, _ => Task.FromResult<string?>("unused"), CancellationToken.None);
        release.SetResult();

        await Assert.ThrowsAsync<IOException>(() => failing);
        await Assert.ThrowsAsync<IOException>(() => waiter);
        Assert.Equal("again", await ReaderPageCache.SingleFlightAsync(key, _ => Task.FromResult<string?>("again"), CancellationToken.None));
    }
}

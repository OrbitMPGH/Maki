using System.IO.Compression;
using Maki.Core.Images;
using Maki.Core.Reading;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests;

public class PageSizeReaderTests
{
    private static (int Width, int Height)? ReadOne(string name, byte[] bytes, CompressionLevel level = CompressionLevel.NoCompression)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry(name, level).Open();
            entry.Write(bytes);
        }

        memory.Position = 0;
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        return PageSizeReader.Read(archive, name, new byte[PageSizeReader.MaxBytes]);
    }

    /// <summary>A JPEG with a COM segment of <paramref name="padding"/> bytes ahead of its frame header.</summary>
    private static byte[] JpegWithPadding(int width, int height, int padding)
    {
        var jpeg = new Raster(width, height, bands: 3).EncodeJpeg(75);
        using var output = new MemoryStream();
        output.Write(jpeg, 0, 2);
        while (padding > 0)
        {
            var chunk = Math.Min(padding, 65533);
            output.Write([0xFF, 0xFE, (byte)((chunk + 2) >> 8), (byte)((chunk + 2) & 0xFF)]);
            output.Write(new byte[chunk]);
            padding -= chunk;
        }

        output.Write(jpeg, 2, jpeg.Length - 2);
        return output.ToArray();
    }

    [Theory]
    [InlineData("001.png")]
    [InlineData("001.jpg")]
    [InlineData("001.webp")]
    [InlineData("001.gif")]
    public void Reads_each_format_from_a_stored_or_deflated_entry(string name)
    {
        var raster = new Raster(120, 340, bands: 3);
        var bytes = Path.GetExtension(name) switch
        {
            ".png" => raster.EncodePng(),
            ".jpg" => raster.EncodeJpeg(75),
            ".webp" => raster.EncodeWebp(75),
            _ => raster.EncodeGif(),
        };

        Assert.Equal((120, 340), ReadOne(name, bytes));
        Assert.Equal((120, 340), ReadOne(name, bytes, CompressionLevel.Optimal));
    }

    [Fact]
    public void A_jpeg_turned_by_exif_reports_the_size_it_is_shown_at()
    {
        var raster = new Raster(120, 180, bands: 3);
        byte[] jpeg;
        using (var raw = VipsImage.NewFromMemory(raster.Pixels, raster.Width, raster.Height, 3, Enums.BandFormat.Uchar))
        using (var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb))
        using (var oriented = srgb.Mutate(m => m.Set(GValue.GIntType, "orientation", 6)))
        {
            jpeg = oriented.JpegsaveBuffer(q: 90);
        }

        Assert.Equal((180, 120), ReadOne("001.jpg", jpeg));
    }

    [Fact]
    public void Follows_a_jpeg_past_large_metadata_up_to_the_limit()
    {
        Assert.Equal((200, 300), ReadOne("001.jpg", JpegWithPadding(200, 300, 100 * 1024)));
        Assert.Null(ReadOne("002.jpg", JpegWithPadding(200, 300, PageSizeReader.MaxBytes)));
    }

    [Fact]
    public void A_page_that_is_not_an_image_or_is_missing_has_no_size()
    {
        Assert.Null(ReadOne("001.png", [0x89, 0x50, 0x4E, 0x47]));
        Assert.Null(ReadOne("001.jpg", new byte[64 * 1024]));

        using var memory = new MemoryStream();
        using (new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
        }

        memory.Position = 0;
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        Assert.Null(PageSizeReader.Read(archive, "missing.png", new byte[PageSizeReader.MaxBytes]));
    }
}

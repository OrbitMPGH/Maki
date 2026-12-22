using System.Buffers.Binary;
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

    /// <summary>Minimal ISOBMFF AVIF header with a primary item's <c>ispe</c> and optional <c>irot</c>/<c>clap</c>.</summary>
    private static byte[] SyntheticAvif(int width, int height, byte? irotAngle = null, bool withClap = false)
    {
        static byte[] Box(ReadOnlySpan<byte> type, byte[] body)
        {
            var buf = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
            type.CopyTo(buf.AsSpan(4, 4));
            body.CopyTo(buf, 8);
            return buf;
        }

        static byte[] FullBox(ReadOnlySpan<byte> type, byte version, uint flags, byte[] body)
        {
            var buf = new byte[12 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
            type.CopyTo(buf.AsSpan(4, 4));
            buf[8] = version;
            buf[9] = (byte)((flags >> 16) & 0xFF);
            buf[10] = (byte)((flags >> 8) & 0xFF);
            buf[11] = (byte)(flags & 0xFF);
            body.CopyTo(buf, 12);
            return buf;
        }

        static byte[] Concat(params byte[][] parts)
        {
            var result = new byte[parts.Sum(p => p.Length)];
            var offset = 0;
            foreach (var part in parts)
            {
                part.CopyTo(result, offset);
                offset += part.Length;
            }

            return result;
        }

        var ftyp = Box("ftyp"u8, [.."avif"u8, 0, 0, 0, 0, .."avif"u8, .."mif1"u8]);
        var pitm = FullBox("pitm"u8, 0, 0, [0, 1]);

        var ispeBody = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(ispeBody.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ispeBody.AsSpan(4, 4), (uint)height);
        var props = new List<byte[]> { FullBox("ispe"u8, 0, 0, ispeBody) };
        if (irotAngle is { } angle) props.Add(Box("irot"u8, [angle]));
        if (withClap) props.Add(Box("clap"u8, new byte[32]));

        var ipmaBody = new List<byte> { 0, 0, 0, 1, 0, 1, (byte)props.Count };
        for (var i = 1; i <= props.Count; i++) ipmaBody.Add((byte)(0x80 | i));
        var iprp = Box("iprp"u8, Concat(Box("ipco"u8, Concat([.. props])), FullBox("ipma"u8, 0, 0, [.. ipmaBody])));
        var meta = FullBox("meta"u8, 0, 0, Concat(pitm, iprp));
        return Concat(ftyp, meta);
    }

    [Fact]
    public void An_avif_turned_by_irot_reports_its_displayed_size_and_a_cropped_one_stays_unknown()
    {
        Assert.Equal((120, 180), ReadOne("001.avif", SyntheticAvif(120, 180)));
        Assert.Equal((180, 120), ReadOne("002.avif", SyntheticAvif(120, 180, irotAngle: 1)));
        Assert.Equal((120, 180), ReadOne("003.avif", SyntheticAvif(120, 180, irotAngle: 2)));
        Assert.Equal((180, 120), ReadOne("004.avif", SyntheticAvif(120, 180, irotAngle: 3)));
        Assert.Null(ReadOne("005.avif", SyntheticAvif(120, 180, withClap: true)));

        // Also check a real libheif-encoded rotated AVIF.
        var raster = new Raster(120, 180, bands: 3);
        byte[] avif;
        using (var raw = VipsImage.NewFromMemory(raster.Pixels, raster.Width, raster.Height, 3, Enums.BandFormat.Uchar))
        using (var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb))
        using (var oriented = srgb.Mutate(m => m.Set(GValue.GIntType, "orientation", 6)))
        {
            avif = oriented.HeifsaveBuffer(q: 60, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1);
        }

        using var decoded = VipsImage.NewFromBuffer(avif);
        Assert.Equal((decoded.Width, decoded.Height), ReadOne("006.avif", avif));
    }

    [Fact]
    public void Formats_that_cannot_benefit_from_more_bytes_stop_after_the_first_read()
    {
        // WebP VP8X with the EXIF flag (bit 3 = 0x08) set cannot be resolved from a prefix of any size.
        var webpExif = new byte[PageSizeReader.FirstBytes * 2];
        "RIFF"u8.CopyTo(webpExif.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webpExif.AsSpan(4, 4), (uint)(webpExif.Length - 8));
        "WEBP"u8.CopyTo(webpExif.AsSpan(8, 4));
        "VP8X"u8.CopyTo(webpExif.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webpExif.AsSpan(16, 4), 10);
        webpExif[20] = 0x08;

        using var webpStream = new MemoryStream(webpExif, writable: false);
        Assert.Null(PageSizeReader.Read(webpStream, new byte[PageSizeReader.MaxBytes]));
        Assert.Equal(PageSizeReader.FirstBytes, webpStream.Position);

        // Corrupt PNG (invalid IHDR) also stops after FirstBytes.
        var badPng = new byte[PageSizeReader.FirstBytes * 2];
        badPng[0] = 0x89; badPng[1] = (byte)'P'; badPng[2] = (byte)'N'; badPng[3] = (byte)'G';
        using var pngStream = new MemoryStream(badPng, writable: false);
        Assert.Null(PageSizeReader.Read(pngStream, new byte[PageSizeReader.MaxBytes]));
        Assert.Equal(PageSizeReader.FirstBytes, pngStream.Position);
    }
}

using Maki.Core.Images;

namespace Maki.Core.Tests;

public class ImageCodecTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-image-codec-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static Raster Gradient(int width, int height)
    {
        var image = new Raster(width, height, bands: 3);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            image[x, y] = new Rgba((byte)(x * 255 / width), (byte)(y * 255 / height), (byte)((x + y) % 256));
        return image;
    }

    /// <summary>A PNG whose header says how large it is; nothing after it matters, since it must not be decoded.</summary>
    private static byte[] Declaring(int width, int height)
    {
        var png = Gradient(8, 8).EncodePng();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), height);
        var crc = uint.MaxValue;
        foreach (var b in png.AsSpan(12, 17))
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), ~crc);
        return png;
    }

    [Fact]
    public void A_page_declaring_hundreds_of_megapixels_is_refused_and_a_long_strip_is_not()
    {
        var bomb = Declaring(10_000, 18_000);
        var refused = Assert.Throws<NetVips.VipsException>(() => ImageCodec.JpegThumbnail(new MemoryStream(bomb), 200, 80, enlarge: true));
        Assert.Contains("too large", refused.Message);
        Assert.Contains("too large", Assert.Throws<NetVips.VipsException>(() => ImageCodec.JpegThumbnail(bomb, 200, 80, enlarge: true)).Message);
        Assert.Contains("too large", Assert.Throws<NetVips.VipsException>(() => ImageCodec.Transcode(new MemoryStream(bomb), TranscodeFormat.Jpeg)).Message);

        var strip = new Raster(1000, 45_000, bands: 3).EncodeJpeg(80);
        Assert.NotEmpty(ImageCodec.JpegThumbnail(new MemoryStream(strip), 200, 80, enlarge: true));
    }

    [Fact]
    public void A_cover_cut_off_on_the_way_is_refused_and_a_cut_off_page_keeps_its_thumbnail()
    {
        var whole = Gradient(800, 1200).EncodeJpeg(90);
        var cut = whole[..(whole.Length / 2)];

        ImageCodec.PosterSet Posters(byte[] source) => ImageCodec.RenderPosters(new MemoryStream(source), 600, 90, 82, 300, 85, 80);
        Assert.NotEmpty(Posters(whole).Jpeg);
        Assert.Throws<NetVips.VipsException>(() => Posters(cut));
        Assert.NotEmpty(ImageCodec.JpegThumbnail(new MemoryStream(cut), 200, 80, enlarge: true));
    }

    [Fact]
    public void Detects_every_format_maki_serves_from_its_signature()
    {
        var image = Gradient(40, 30);

        Assert.Equal(ImageFormat.Jpeg, ImageCodec.DetectFormat(image.EncodeJpeg(80)));
        Assert.Equal(ImageFormat.Png, ImageCodec.DetectFormat(image.EncodePng()));
        Assert.Equal(ImageFormat.Webp, ImageCodec.DetectFormat(image.EncodeWebp(80)));
        Assert.Equal(ImageFormat.Webp, ImageCodec.DetectFormat(image.EncodeWebpLossless()));
        Assert.Equal(ImageFormat.Gif, ImageCodec.DetectFormat(image.EncodeGif()));
        Assert.Null(ImageCodec.DetectFormat("<!doctype html>"u8));
    }

    [Fact]
    public void A_colour_page_reads_as_colour_and_grey_stored_as_rgb_does_not()
    {
        Assert.True(ImageCodec.IsColour(Gradient(400, 600).EncodeJpeg(90)));
        Assert.False(ImageCodec.IsColour(ArchivePageConverterTests.Scan(400, 600, 1).EncodeJpeg(90)));
        Assert.False(ImageCodec.IsColour(ArchivePageConverterTests.LineArt(400, 600, 2).EncodePng()));
        Assert.Null(ImageCodec.IsColour("<!doctype html>"u8.ToArray()));
    }

    [Fact]
    public void Muted_colour_webtoon_pages_read_as_colour_even_with_large_white_or_black_gutters()
    {
        // Mostly white strip (~88% white gutter) with muted peach, lavender and blue-grey panels.
        var whiteGutter = new Raster(600, 1600, bands: 3);
        for (var y = 0; y < whiteGutter.Height; y++)
        for (var x = 0; x < whiteGutter.Width; x++)
        {
            whiteGutter[x, y] = new Rgba(255, 255, 255);
        }

        for (var y = 250; y < 430; y++)
        for (var x = 140; x < 460; x++)
        {
            whiteGutter[x, y] = x < 300 ? new Rgba(242, 214, 198) : new Rgba(130, 138, 155);
        }

        for (var y = 1050; y < 1210; y++)
        for (var x = 180; x < 420; x++)
        {
            whiteGutter[x, y] = y < 1130 ? new Rgba(196, 182, 214) : new Rgba(60, 60, 65);
        }

        Assert.True(ImageCodec.IsColour(whiteGutter.EncodeJpeg(85)));

        // Mostly pure black gutter (~80% black) with a muted lavender/peach panel.
        var blackGutter = new Raster(600, 1200, bands: 3);
        for (var y = 300; y < 580; y++)
        for (var x = 140; x < 460; x++)
        {
            blackGutter[x, y] = x < 300 ? new Rgba(240, 212, 198) : new Rgba(188, 178, 206);
        }

        Assert.True(ImageCodec.IsColour(blackGutter.EncodeJpeg(85)));

        // Single-hue pastel/vivid art on white paper (e.g. cyan sky or pink dress).
        var singleHue = new Raster(400, 600, bands: 3);
        for (var y = 0; y < singleHue.Height; y++)
        for (var x = 0; x < singleHue.Width; x++)
        {
            singleHue[x, y] = y > 380 ? new Rgba(65, 175, 235) : new Rgba(255, 255, 255);
        }

        Assert.True(ImageCodec.IsColour(singleHue.EncodeJpeg(90)));

        // Warm beige pastel panel with neutral grey shadows on white paper (must not look like sepia).
        var warmPastel = new Raster(400, 800, bands: 3);
        for (var y = 0; y < warmPastel.Height; y++)
        for (var x = 0; x < warmPastel.Width; x++)
        {
            warmPastel[x, y] = y < 480 ? new Rgba(255, 255, 255)
                : x < 240 ? new Rgba(238, 224, 195) : new Rgba(110, 110, 112);
        }

        Assert.True(ImageCodec.IsColour(warmPastel.EncodeJpeg(85)));

        // Warm brown background with blue and green accents (multi-hue residual rejects sepia fit).
        var warmMultiHue = new Raster(400, 600, bands: 3);
        for (var y = 0; y < warmMultiHue.Height; y++)
        for (var x = 0; x < warmMultiHue.Width; x++)
        {
            warmMultiHue[x, y] = y < 180 ? new Rgba(255, 255, 255)
                : y < 460 ? new Rgba(145, 120, 92)
                : x < 200 ? new Rgba(75, 115, 155) : new Rgba(115, 165, 100);
        }

        Assert.True(ImageCodec.IsColour(warmMultiHue.EncodeJpeg(85)));
    }

    [Fact]
    public void Yellowed_sepia_noisy_screentone_and_corner_logo_manga_stay_grey()
    {
        var scan = ArchivePageConverterTests.Scan(600, 900, 3);

        // Heavily yellowed paper (paper chroma ~22).
        var yellowed = new Raster(scan.Width, scan.Height, bands: 3);
        for (var y = 0; y < scan.Height; y++)
        for (var x = 0; x < scan.Width; x++)
        {
            var g = scan[x, y].R;
            yellowed[x, y] = new Rgba((byte)(g * 0.93), (byte)(g * 0.85), (byte)(g * 0.68));
        }

        Assert.False(ImageCodec.IsColour(yellowed.EncodeJpeg(85)));

        // Cool blue-tinted scan (paper chroma ~13).
        var coolCast = new Raster(scan.Width, scan.Height, bands: 3);
        for (var y = 0; y < scan.Height; y++)
        for (var x = 0; x < scan.Width; x++)
        {
            var g = scan[x, y].R;
            coolCast[x, y] = new Rgba((byte)(g * 0.84), (byte)(g * 0.90), (byte)(g * 0.98));
        }

        Assert.False(ImageCodec.IsColour(coolCast.EncodeJpeg(85)));

        // Curved sepia tone (medium and heavy: white highlights, warm brown midtones).
        foreach (var (gR, gG, gB) in new[] { (0.82, 1.02, 1.35), (0.72, 1.03, 1.65) })
        {
            var sepia = new Raster(scan.Width, scan.Height, bands: 3);
            for (var y = 0; y < scan.Height; y++)
            for (var x = 0; x < scan.Width; x++)
            {
                var t = scan[x, y].R / 255.0;
                sepia[x, y] = new Rgba(
                    (byte)Math.Clamp(Math.Round(Math.Pow(t, gR) * 255.0), 0, 255),
                    (byte)Math.Clamp(Math.Round(Math.Pow(t, gG) * 255.0), 0, 255),
                    (byte)Math.Clamp(Math.Round(Math.Pow(t, gB) * 255.0), 0, 255));
            }

            Assert.False(ImageCodec.IsColour(sepia.EncodeJpeg(85)));
        }

        // RGB chroma noise compressed heavily with JPEG 4:2:0.
        var rng = new Random(7);
        var noisy = new Raster(scan.Width, scan.Height, bands: 3);
        for (var y = 0; y < scan.Height; y++)
        for (var x = 0; x < scan.Width; x++)
        {
            var g = scan[x, y].R;
            noisy[x, y] = new Rgba(
                (byte)Math.Clamp(g + rng.Next(-12, 13), 0, 255),
                (byte)Math.Clamp(g + rng.Next(-12, 13), 0, 255),
                (byte)Math.Clamp(g + rng.Next(-12, 13), 0, 255));
        }

        Assert.False(ImageCodec.IsColour(noisy.EncodeJpeg(50)));

        // Grey screentone stored as 3-band RGB.
        var tone = new Raster(600, 900, bands: 3);
        for (var y = 0; y < tone.Height; y++)
        for (var x = 0; x < tone.Width; x++)
        {
            var v = (byte)(((x + y) % 2 == 0) ? 25 : 230);
            tone[x, y] = new Rgba(v, v, v);
        }

        Assert.False(ImageCodec.IsColour(tone.EncodeJpeg(65)));

        // Small vivid red scanlator logo (~1% of page area) on a B&W page.
        var logo = new Raster(scan.Width, scan.Height, bands: 3);
        for (var y = 0; y < scan.Height; y++)
        for (var x = 0; x < scan.Width; x++)
        {
            logo[x, y] = scan[x, y];
        }

        for (var y = scan.Height - 50; y < scan.Height - 10; y++)
        for (var x = scan.Width - 140; x < scan.Width - 10; x++)
        {
            logo[x, y] = new Rgba(220, 35, 45);
        }

        Assert.False(ImageCodec.IsColour(logo.EncodeJpeg(85)));
    }

    [Fact]
    public void Lossy_webp_skips_sharp_yuv_and_IsColour_still_distinguishes_colour_pages()
    {
        static bool Colour(byte[] bytes)
        {
            using var image = NetVips.Image.NewFromBuffer(bytes);
            return ImageCodec.IsColour(image);
        }

        using var oneBand = NetVips.Image.Black(400, 600) + 128;
        Assert.False(Colour(ArchivePageConverterTests.Scan(400, 600, 1).EncodeJpeg(90)));
        Assert.False(Colour(ArchivePageConverterTests.LineArt(400, 600, 2).EncodePng()));
        Assert.False(Colour(oneBand.Cast(NetVips.Enums.BandFormat.Uchar).PngsaveBuffer()));
        Assert.True(Colour(Gradient(400, 600).EncodeJpeg(90)));

        var colour = Gradient(400, 600).EncodeJpeg(95);
        using var decoded = NetVips.Image.NewFromBuffer(colour);
        var expected = decoded.WebpsaveBuffer(q: 80, effort: 4, smartSubsample: false, keep: NetVips.Enums.ForeignKeep.Icc);
        Assert.Equal(expected, ImageCodec.EncodePage(colour, PageEncoding.Webp, 80, out _));
    }

    [Fact]
    public void Identify_handles_large_images_over_64kb_across_formats()
    {
        var large = new Raster(512, 512, bands: 3);
        var rng = new Random(123);
        for (var y = 0; y < large.Height; y++)
        for (var x = 0; x < large.Width; x++)
        {
            large[x, y] = new Rgba((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
        }

        var jpeg = large.EncodeJpeg(95);
        var png = large.EncodePng(1);
        var webp = large.EncodeWebp(95);
        var gif = large.EncodeGif();

        Assert.True(jpeg.Length > 64 * 1024);
        Assert.True(png.Length > 64 * 1024);
        Assert.True(webp.Length > 64 * 1024);

        Assert.Equal(new ImageHeader(512, 512, ImageFormat.Jpeg), ImageCodec.Identify(jpeg));
        Assert.Equal(new ImageHeader(512, 512, ImageFormat.Png), ImageCodec.Identify(png));
        Assert.Equal(new ImageHeader(512, 512, ImageFormat.Webp), ImageCodec.Identify(webp));
        Assert.Equal(new ImageHeader(512, 512, ImageFormat.Gif), ImageCodec.Identify(gif));
    }

    [Fact]
    public void Identify_falls_back_to_full_buffer_when_header_metadata_exceeds_64kb()
    {
        var jpeg = Gradient(64, 48).EncodeJpeg(85);
        var paddedJpeg = InsertJpegCommentSegments(jpeg, 70 * 1024);
        Assert.True(paddedJpeg.Length > 64 * 1024);
        Assert.Throws<NetVips.VipsException>(() => NetVips.Image.NewFromBuffer(paddedJpeg.AsSpan(0, 64 * 1024), access: NetVips.Enums.Access.Sequential));
        Assert.Equal(new ImageHeader(64, 48, ImageFormat.Jpeg), ImageCodec.Identify(paddedJpeg));

        var png = Gradient(64, 48).EncodePng();
        var paddedPng = InsertPngTextChunk(png, 70 * 1024);
        Assert.True(paddedPng.Length > 64 * 1024);
        Assert.Throws<NetVips.VipsException>(() => NetVips.Image.NewFromBuffer(paddedPng.AsSpan(0, 64 * 1024), access: NetVips.Enums.Access.Sequential));
        Assert.Equal(new ImageHeader(64, 48, ImageFormat.Png), ImageCodec.Identify(paddedPng));
    }

    /// <summary>Inserts JPEG COM (0xFFFE) segments immediately after SOI (0xFFD8) so SOF sits past 64 KB.</summary>
    internal static byte[] InsertJpegCommentSegments(byte[] jpeg, int totalMetadataBytes)
    {
        using var ms = new MemoryStream(jpeg.Length + totalMetadataBytes + 64);
        ms.Write(jpeg, 0, 2); // SOI
        var remaining = totalMetadataBytes;
        while (remaining > 0)
        {
            var payload = Math.Min(remaining, 60_000);
            var segLen = payload + 2;
            ms.WriteByte(0xFF);
            ms.WriteByte(0xFE);
            ms.WriteByte((byte)(segLen >> 8));
            ms.WriteByte((byte)(segLen & 0xFF));
            ms.Write(new byte[payload]);
            remaining -= payload;
        }
        ms.Write(jpeg, 2, jpeg.Length - 2);
        return ms.ToArray();
    }

    /// <summary>Inserts a valid PNG tEXt chunk immediately after IHDR (byte 33) so IDAT sits past 64 KB.</summary>
    internal static byte[] InsertPngTextChunk(byte[] png, int textBytes)
    {
        const int afterIhdr = 8 + 4 + 4 + 13 + 4; // signature + IHDR chunk (33 bytes)
        var typeAndData = new byte[4 + 4 + textBytes]; // "tEXt" + "Key\0" + payload
        typeAndData[0] = (byte)'t'; typeAndData[1] = (byte)'E'; typeAndData[2] = (byte)'X'; typeAndData[3] = (byte)'t';
        typeAndData[4] = (byte)'k'; typeAndData[5] = (byte)'e'; typeAndData[6] = (byte)'y'; typeAndData[7] = 0;
        Array.Fill(typeAndData, (byte)'a', 8, textBytes);
        var crc = ~Reading.ArchiveHealthAnalyzer.UpdateCrc32Software(uint.MaxValue, typeAndData);

        using var ms = new MemoryStream(png.Length + typeAndData.Length + 8);
        ms.Write(png, 0, afterIhdr);
        var lenBytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(lenBytes, typeAndData.Length - 4);
        ms.Write(lenBytes);
        ms.Write(typeAndData);
        var crcBytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        ms.Write(crcBytes);
        ms.Write(png, afterIhdr, png.Length - afterIhdr);
        return ms.ToArray();
    }

    // Descrambling sources decode downloaded pages whole: a small file declaring a huge canvas must not be
    // allowed to allocate it (bug hunt L14-02).
    [Fact]
    public void A_whole_decode_refuses_an_image_over_the_pixel_limit()
    {
        using var image = NetVips.Image.Black(8000, 5001);
        var png = image.PngsaveBuffer(bitdepth: 1);

        Assert.Throws<NetVips.VipsException>(() => Raster.Decode(png, bands: 3));
        Assert.Throws<NetVips.VipsException>(() => Raster.DecodeNative(png));
        Assert.Throws<NetVips.VipsException>(() => Raster.DecodeNative(png, preserveAlpha: true));
    }

    // With 8 to 11 bytes left after IHDR, the chunk walk's bounds check wrapped, and a length of 0xFFFFFFF4 moved
    // the offset by 0, spinning forever inside the image work gate.
    [Fact]
    public async Task A_truncated_png_chunk_header_is_not_walked_forever()
    {
        var png = new byte[41];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(8), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 64);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), 64);
        png[24] = 8;
        png[25] = 2;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(33), 0xFFFFFFF4);
        "abCD"u8.CopyTo(png.AsSpan(37));

        var walk = Task.Run(() => ImageCodec.TryShape(png));

        // Times out rather than hangs the run when the walk spins.

        await walk.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // A palette PNG with a tRNS chunk loads with alpha, which makes its AVIF encode a single frame about three
    // times heavier than the grid tile it was weighed as (bug hunt L14-03).
    [Fact]
    public void A_palette_png_with_transparency_reads_as_having_alpha()
    {
        using var rgb = NetVips.Image.Black(64, 64, bands: 3) + 128;
        using var x = NetVips.Image.Xyz(64, 64)[0];
        using var withHole = (x > 15).Ifthenelse(255, 0);
        using var rgba = rgb.Bandjoin(withHole).Cast(NetVips.Enums.BandFormat.Uchar);
        var png = rgba.PngsaveBuffer(palette: true);
        Assert.Equal(3, png[25]);

        Assert.Equal(4, ImageCodec.TryShape(png)?.Bands);
    }

    [Fact]
    public void A_tiff_is_refused_because_its_loader_is_blocked()
    {
        using var image = NetVips.Image.Black(8, 8);
        var tiff = image.TiffsaveBuffer();

        Assert.Null(ImageCodec.DetectFormat(tiff));
        Assert.Null(ImageCodec.TryIdentify(tiff));
        Assert.Throws<NetVips.VipsException>(() => Raster.Decode(tiff));
    }

    [Fact]
    public void A_bmp_header_is_read_without_a_decoder()
    {
        var bmp = new byte[54];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(640).CopyTo(bmp, 18);
        BitConverter.GetBytes(-480).CopyTo(bmp, 22);

        Assert.Equal(new ImageHeader(640, 480, ImageFormat.Bmp), ImageCodec.Identify(bmp));
        Assert.Equal(ImageFormat.Bmp, ImageCodec.DetectFormat(bmp));
    }

    [Fact]
    public void A_cover_is_shrunk_but_never_enlarged()
    {
        var wide = ImageCodec.Identify(ImageCodec.JpegThumbnail(Gradient(900, 1200).EncodePng(), 400, 90, enlarge: false));
        var narrow = ImageCodec.Identify(ImageCodec.JpegThumbnail(Gradient(300, 450).EncodePng(), 400, 90, enlarge: false));

        Assert.Equal(new ImageHeader(400, 533, ImageFormat.Jpeg), wide);
        Assert.Equal(new ImageHeader(300, 450, ImageFormat.Jpeg), narrow);
    }

    [Fact]
    public void Raster_round_trips_losslessly_through_png()
    {
        var image = Gradient(17, 9);

        var back = Raster.Decode(image.EncodePng(), bands: 3);

        Assert.Equal(image.Pixels, back.Pixels);
    }

    [Fact]
    public void Two_sizes_of_one_page_hash_alike_and_another_page_does_not()
    {
        var page = Gradient(600, 900);
        var small = Path.Combine(_dir, "small.jpg");
        var large = Path.Combine(_dir, "large.png");
        var other = Path.Combine(_dir, "other.jpg");
        File.WriteAllBytes(large, page.EncodePng());
        File.WriteAllBytes(small, ImageCodec.JpegThumbnail(page.EncodePng(), 300, 80, enlarge: false));
        var flipped = new Raster(600, 900, bands: 3);
        for (var y = 0; y < 900; y++)
        for (var x = 0; x < 600; x++)
            flipped[x, y] = page[599 - x, 899 - y];
        File.WriteAllBytes(other, flipped.EncodeJpeg(80));

        var a = PerceptualHash.OfFile(large);
        var b = PerceptualHash.OfFile(small);
        var c = PerceptualHash.OfFile(other);

        Assert.True(PerceptualHash.Distance(a, b) <= 4, $"same page differs by {PerceptualHash.Distance(a, b)} bits");
        Assert.True(PerceptualHash.Distance(a, c) > 20, $"different pages differ by only {PerceptualHash.Distance(a, c)} bits");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public void Row_deviation_matches_a_plain_count_of_the_luma(int bands)
    {
        const int width = 37, height = 53;
        var random = new Random(bands);
        var pixels = new byte[width * height * bands];
        random.NextBytes(pixels);
        using var raw = NetVips.Image.NewFromMemory(pixels, width, height, bands, NetVips.Enums.BandFormat.Uchar);
        using var image = raw.Copy(interpretation: bands == 1 ? NetVips.Enums.Interpretation.Bw : NetVips.Enums.Interpretation.Srgb);

        var expected = PlainRowDeviation(image);

        Assert.Equal(expected, ImageCodec.RowDeviation(image));
    }

    [Fact]
    public void Row_deviation_stays_exact_on_rows_whose_squares_pass_a_uint()
    {
        // Half 255 and half 128: 140,000 px of squares sum to about 8.1e9.
        const int width = 140_000;
        var pixels = new byte[width * 2];
        for (var x = 0; x < pixels.Length; x++)
        {
            pixels[x] = (byte)(x % width < width / 2 ? 255 : 128);
        }

        using var raw = NetVips.Image.NewFromMemory(pixels, width, 2, 1, NetVips.Enums.BandFormat.Uchar);
        using var image = raw.Copy(interpretation: NetVips.Enums.Interpretation.Bw);

        Assert.Equal(PlainRowDeviation(image), ImageCodec.RowDeviation(image));
        Assert.Equal(63.5, ImageCodec.RowDeviation(image)[0]);
    }

    private static double[] PlainRowDeviation(NetVips.Image image)
    {
        using var flat = image.HasAlpha()
            ? image.Flatten(background: Enumerable.Repeat(255.0, image.Bands - 1).ToArray())
            : image.Copy();
        using var grey = flat.Bands >= 3 ? flat.Colourspace(NetVips.Enums.Interpretation.Bw) : flat.ExtractBand(0);
        var pixels = grey.WriteToMemory<byte>();
        var rows = new double[grey.Height];
        for (var y = 0; y < rows.Length; y++)
        {
            long sum = 0, squares = 0;
            foreach (var value in pixels.AsSpan(y * grey.Width, grey.Width))
            {
                sum += value;
                squares += value * value;
            }

            var mean = (double)sum / grey.Width;
            rows[y] = Math.Sqrt(Math.Max(0, (double)squares / grey.Width - mean * mean));
        }

        return rows;
    }
}

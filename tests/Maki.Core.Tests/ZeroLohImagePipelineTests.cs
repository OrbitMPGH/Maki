using System.IO.Compression;
using Maki.Core.Images;
using Maki.Core.Import;
using Maki.Core.Io;
using Maki.Core.Reading;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests;

public class ZeroLohImagePipelineTests
{
    private static bool SkipJxl => !JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1";

    [Fact]
    public void A_page_that_moves_is_not_upscaled()
    {
        // Frames that look alike are written as one.
        using var black = NetVips.Image.Black(16, 16, bands: 3);
        using var strip = NetVips.Image.Arrayjoin([black, black + 90, black + 180], across: 1);
        using var frames = strip.Cast(NetVips.Enums.BandFormat.Uchar).Mutate(m => m.Set(NetVips.GValue.GIntType, "page-height", 16));
        var moving = frames.WebpsaveBuffer(lossless: true);
        using var still = NetVips.Image.Black(16, 16, bands: 3);

        Assert.Equal(Maki.Core.Images.Upscaling.UpscaleReasons.Animated, ImageCodec.DecodeForUpscaleNative(moving).SkipReason);
        var (raster, reason) = ImageCodec.DecodeForUpscaleNative(still.WebpsaveBuffer());
        using (raster) Assert.Null(reason);
    }

    private static Raster Painted(int width, int height, int seed)
    {
        var image = new Raster(width, height, bands: 3);
        var rng = new Random(seed);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var g = rng.Next(24);
            var r = (byte)Math.Clamp(x * 200 / Math.Max(1, width) + g, 0, 255);
            var gr = (byte)Math.Clamp(40 + g, 0, 255);
            var b = (byte)Math.Clamp(y * 200 / Math.Max(1, height) + g, 0, 255);
            image[x, y] = new Rgba(r, gr, b);
        }

        return image;
    }

    private static byte[] EncodeJxl(int width, int height, int seed, int bands)
    {
        if (bands == 3)
        {
            return EncodeJxl(Painted(width, height, seed));
        }

        var rng = new Random(seed);
        var grey = new byte[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            grey[y * width + x] = (byte)Math.Clamp((x + y) * 180 / Math.Max(1, width + height) + rng.Next(24), 0, 255);
        }

        return JpegXl.Encode(grey, width, height, 1, 1.5f, 3);
    }

    private static byte[] EncodeWebp(Raster raster, bool lossless = false)
    {
        using var raw = VipsImage.NewFromMemory(raster.Pixels, raster.Width, raster.Height, raster.Bands, Enums.BandFormat.Uchar);
        using var srgb = raw.Copy(interpretation: raster.Bands == 1 ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
        return srgb.WebpsaveBuffer(q: 85, lossless: lossless, effort: 2);
    }

    private static byte[] EncodeJxl(Raster raster) =>
        JpegXl.Encode(raster.Pixels, raster.Width, raster.Height, raster.Bands, 1.5f, 3);

    private static MemoryStream PooledCopy(byte[] data)
    {
        var ms = PooledStreams.Get("test-stream", data.Length);
        ms.Write(data);
        ms.Position = 0;
        return ms;
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _pos);
            Buffer.BlockCopy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(1)]
    public void Native_jxl_transcode_and_decode_match_managed_decode(int bands)
    {
        if (SkipJxl) return;

        var jxl = EncodeJxl(320, 480, 11 + bands, bands);
        var (expectedPixels, expectedW, expectedH, expectedBands) = JpegXl.Decode(jxl, ArchiveHealthAnalyzer.MaxPixels);

        using var decoded = ImageCodec.DecodeJpegXl(jxl);
        Assert.Equal(expectedW, decoded.Width);
        Assert.Equal(expectedH, decoded.Height);
        Assert.Equal(expectedBands, decoded.Bands);
        Assert.Equal(expectedPixels, decoded.WriteToMemory<byte>());

        var expectedEncoded = expectedBands == 1
            ? ImageCodec.EncodeUpscaledGrey(expectedPixels, expectedW, expectedH)
            : ImageCodec.EncodeUpscaled(expectedPixels, expectedW, expectedH, grey: false, jpegXl: false);
        var actual = ImageCodec.TranscodeJpegXl(jxl, ArchiveHealthAnalyzer.MaxPixels);
        var actualSpan = ImageCodec.TranscodeUpscaledJpegXl(jxl.AsSpan());

        Assert.Equal(expectedEncoded.Extension, actual.Extension);
        Assert.Equal(expectedEncoded.Bytes, actual.Bytes);
        Assert.Equal(expectedEncoded.Bytes, actualSpan.Bytes);
    }

    [Fact]
    public void Stream_thumbnails_match_buffer_thumbnails_across_formats()
    {
        var samples = new List<(string Name, byte[] Bytes)>
        {
            ("jpeg", Painted(600, 900, 1).EncodeJpeg(88)),
            ("png", Painted(480, 720, 2).EncodePng()),
            ("webp", EncodeWebp(Painted(520, 780, 3))),
            ("webp-lossless", EncodeWebp(Painted(300, 450, 4), lossless: true)),
            ("avif", ImageCodec.EncodePage(Painted(320, 480, 5).EncodeJpeg(85), PageEncoding.Avif, 70, out _)!),
        };
        if (!SkipJxl)
        {
            samples.Add(("jxl", EncodeJxl(Painted(360, 540, 6))));
        }

        foreach (var (_, bytes) in samples)
        {
            var expectedJpeg = ImageCodec.JpegThumbnail(bytes, 200, 80, enlarge: true);
            var expectedWebp = ImageCodec.WebpThumbnail(bytes, 200, 78, enlarge: true, effort: 2);

            using (var pooled = PooledCopy(bytes))
            {
                Assert.Equal(expectedJpeg, ImageCodec.JpegThumbnail(pooled, 200, 80, enlarge: true));
            }

            using (var pooled = PooledCopy(bytes))
            {
                Assert.Equal(expectedWebp, ImageCodec.WebpThumbnail(pooled, 200, 78, enlarge: true, effort: 2));
            }

            using (var nonSeek = new NonSeekableStream(bytes))
            {
                Assert.Equal(expectedJpeg, ImageCodec.JpegThumbnail(nonSeek, 200, 80, enlarge: true));
            }
        }
    }

    [Fact]
    public void Stream_recap_and_credit_shrink_match_buffer_shrink_byte_for_byte()
    {
        var samples = new List<byte[]>
        {
            Painted(600, 900, 21).EncodeJpeg(85),
            Painted(500, 750, 22).EncodePng(),
            EncodeWebp(Painted(480, 720, 23)),
        };
        if (!SkipJxl)
        {
            samples.Add(EncodeJxl(Painted(400, 600, 24)));
        }

        foreach (var bytes in samples)
        {
            var expectedRecap = RecapDetector.Shrink(bytes);
            using (var pooled = PooledCopy(bytes))
            {
                var actualRecap = RecapDetector.Shrink(pooled);
                Assert.Equal(expectedRecap.Height, actualRecap.Height);
                Assert.Equal(expectedRecap.Pixels, actualRecap.Pixels);
            }

            var expectedCredit = CreditDetector.Shrink(bytes);
            using (var pooled = PooledCopy(bytes))
            {
                var actualCredit = CreditDetector.Shrink(pooled);
                Assert.Equal(expectedCredit.Height, actualCredit.Height);
                Assert.Equal(expectedCredit.Grey.Pixels, actualCredit.Grey.Pixels);
                Assert.Equal(expectedCredit.Colour, actualCredit.Colour);
                Assert.Equal(expectedCredit.White, actualCredit.White);
            }
        }
    }

    [Fact]
    public void Stream_transcode_matches_buffer_transcode_and_weighs_without_moving_position()
    {
        var samples = new List<byte[]>
        {
            Painted(640, 960, 31).EncodePng(),
            EncodeWebp(Painted(540, 810, 32)),
            EncodeWebp(Painted(400, 600, 33), lossless: true),
            ImageCodec.EncodePage(Painted(320, 480, 34).EncodeJpeg(85), PageEncoding.Avif, 70, out _)!,
        };
        if (!SkipJxl)
        {
            samples.Add(EncodeJxl(Painted(360, 540, 35)));
        }

        foreach (var bytes in samples)
        {
            using var pooled = PooledCopy(bytes);
            Assert.Equal(ImageWorkGate.Weigh(bytes), ImageWorkGate.Weigh(pooled));
            Assert.Equal(0, pooled.Position);

            Assert.Equal(ImageCodec.Transcode(bytes, TranscodeFormat.Jpeg), ImageCodec.Transcode(pooled, TranscodeFormat.Jpeg));

            pooled.Position = 0;
            var (expectedBrowser, expectedType) = ImageCodec.TranscodeForBrowser(bytes);
            var (actualBrowser, actualType) = ImageCodec.TranscodeForBrowser(pooled);
            Assert.Equal(expectedType, actualType);
            Assert.Equal(expectedBrowser, actualBrowser);
        }
    }

    [Fact]
    public void Avif_stream_inspection_matches_buffer_grid_detection_and_restores_position()
    {
        var grid = ImageCodec.EncodePage(Painted(720, 4200, 41).EncodeJpeg(80), PageEncoding.Avif, 70, out _)!;
        var single = ImageCodec.EncodePage(Painted(240, 360, 42).EncodeJpeg(80), PageEncoding.Avif, 70, out _)!;

        using (var gridStream = PooledCopy(grid))
        {
            var info = ImageCodec.InspectAvif(gridStream);
            Assert.True(info.IsGrid);
            Assert.Equal(720, info.Width);
            Assert.Equal(4200, info.Height);
            Assert.Equal(0, gridStream.Position);
            Assert.True(ImageCodec.IsAvifGrid(gridStream));
            Assert.Equal(0, gridStream.Position);
        }

        using (var singleStream = PooledCopy(single))
        {
            var info = ImageCodec.InspectAvif(singleStream);
            Assert.False(info.IsGrid);
            Assert.Equal(240, info.Width);
            Assert.Equal(360, info.Height);
            Assert.Equal(0, singleStream.Position);
            Assert.False(ImageCodec.IsAvifGrid(singleStream));
        }

        using (var garbage = PooledCopy([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]))
        {
            var info = ImageCodec.InspectAvif(garbage);
            Assert.False(info.IsGrid);
            Assert.Equal(0, info.Width);
            Assert.Equal(0, garbage.Position);
        }
    }

    [Fact]
    public void Single_decode_render_posters_matches_full_outputs_and_preserves_small_quality()
    {
        var source = Painted(1200, 1800, 51).EncodePng();
        var expectedJpeg = ImageCodec.JpegThumbnail(source, 400, 90, enlarge: false);
        var expectedWebp = ImageCodec.WebpThumbnail(source, 400, 82, enlarge: false);
        var expectedSmallJpeg = ImageCodec.JpegThumbnail(source, 240, 85, enlarge: false);

        using var stream = PooledCopy(source);
        var posters = ImageCodec.RenderPosters(stream, 400, 90, 82, 240, 85, 80);

        Assert.Equal(expectedJpeg, posters.Jpeg);
        Assert.Equal(expectedWebp, posters.Webp);
        Assert.NotNull(posters.SmallJpeg);
        Assert.NotNull(posters.SmallWebp);

        var smallJpegHdr = ImageCodec.Identify(posters.SmallJpeg!);
        var smallWebpHdr = ImageCodec.Identify(posters.SmallWebp!);
        Assert.Equal(new ImageHeader(240, 360, ImageFormat.Jpeg), smallJpegHdr);
        Assert.Equal(new ImageHeader(240, 360, ImageFormat.Webp), smallWebpHdr);

        var refPixels = Raster.Decode(expectedSmallJpeg, bands: 3);
        var actPixels = Raster.Decode(posters.SmallJpeg!, bands: 3);
        long absDiff = 0;
        for (var i = 0; i < refPixels.Pixels.Length; i++)
        {
            absDiff += Math.Abs(refPixels.Pixels[i] - actPixels.Pixels[i]);
        }

        var meanDiff = (double)absDiff / refPixels.Pixels.Length;
        Assert.True(meanDiff < 3.0, $"Expected close visual parity for small poster, got mean diff {meanDiff:F2}");

        var narrow = Painted(180, 270, 52).EncodePng();
        using var narrowStream = PooledCopy(narrow);
        var narrowPosters = ImageCodec.RenderPosters(narrowStream, 400, 90, 82, 240, 85, 80);
        Assert.Equal(new ImageHeader(180, 270, ImageFormat.Jpeg), ImageCodec.Identify(narrowPosters.Jpeg));
        Assert.Equal(new ImageHeader(180, 270, ImageFormat.Jpeg), ImageCodec.Identify(narrowPosters.SmallJpeg!));
        Assert.Equal(new ImageHeader(180, 270, ImageFormat.Webp), ImageCodec.Identify(narrowPosters.SmallWebp!));

        // EXIF 90-degree rotated source: all four posters must be upright with metadata stripped.
        using var uprightRaw = VipsImage.NewFromMemory(Painted(900, 600, 53).Pixels, 900, 600, 3, Enums.BandFormat.Uchar);
        using var uprightSrgb = uprightRaw.Copy(interpretation: Enums.Interpretation.Srgb);
        using var rotated = uprightSrgb.Mutate(m => m.Set(GValue.GIntType, "orientation", 6));
        var rotatedJpeg = rotated.JpegsaveBuffer(q: 90);
        using var rotatedStream = PooledCopy(rotatedJpeg);
        var rotatedPosters = ImageCodec.RenderPosters(rotatedStream, 400, 90, 82, 240, 85, 80);
        Assert.Equal(new ImageHeader(400, 600, ImageFormat.Jpeg), ImageCodec.Identify(rotatedPosters.Jpeg));
        Assert.Equal(new ImageHeader(400, 600, ImageFormat.Webp), ImageCodec.Identify(rotatedPosters.Webp!));
        Assert.Equal(new ImageHeader(240, 360, ImageFormat.Jpeg), ImageCodec.Identify(rotatedPosters.SmallJpeg!));
        Assert.Equal(new ImageHeader(240, 360, ImageFormat.Webp), ImageCodec.Identify(rotatedPosters.SmallWebp!));
        using var checkedPoster = VipsImage.NewFromBuffer(rotatedPosters.Jpeg);
        Assert.False(checkedPoster.Contains("exif-data"));
    }

    [Fact]
    public async Task Pooled_capped_reads_and_local_cover_respect_limits()
    {
        var payload = new byte[200_000];
        Random.Shared.NextBytes(payload);

        Assert.Equal(payload, PooledStreams.ReadAllBytesCapped(new MemoryStream(payload), 250_000, "test-cap", payload.Length));
        Assert.Null(PooledStreams.ReadAllBytesCapped(new MemoryStream(payload), 100_000, "test-cap", payload.Length));
        Assert.Null(PooledStreams.ReadAllBytesCapped(new NonSeekableStream(payload), 100_000, "test-cap"));

        using var copied = await PooledStreams.CopyCappedAsync(new NonSeekableStream(payload), 250_000, "test-cap-async", default);
        Assert.NotNull(copied);
        Assert.Equal(0, copied!.Position);
        Assert.Equal(payload, copied.ToArray());
        Assert.Null(await PooledStreams.CopyCappedAsync(new NonSeekableStream(payload), 100_000, "test-cap-async", default));

        var dir = Directory.CreateTempSubdirectory("maki-local-cover-").FullName;
        try
        {
            var jpeg = Painted(120, 180, 61).EncodeJpeg(85);
            var cbz = Path.Combine(dir, "Vol 01.cbz");
            using (var zip = ZipFile.Open(cbz, ZipArchiveMode.Create))
            {
                using var entry = zip.CreateEntry("001.jpg").Open();
                entry.Write(jpeg);
            }

            var cover = LocalSeriesMetadata.FindCover(dir, ComicSourceScanner.Scan(dir));
            Assert.Equal(jpeg, cover);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Native_byte_buffer_reads_streams_and_rejects_access_after_dispose()
    {
        var data = new byte[150_000];
        Random.Shared.NextBytes(data);

        using (var buf = await NativeByteBuffer.ReadStreamAsync(new NonSeekableStream(data), default))
        {
            Assert.Equal(data.Length, buf.Length);
            Assert.True(buf.Span.SequenceEqual(data));
        }

        using (var empty = NativeByteBuffer.ReadStream(new MemoryStream([])))
        {
            Assert.Equal(0, empty.Length);
            Assert.True(empty.Span.IsEmpty);
        }

        var disposed = NativeByteBuffer.ReadStream(new MemoryStream(data));
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = disposed.Span.Length);
    }

    [Fact]
    public void Avif_stream_inspection_handles_deep_iprp_malformed_ipco_and_oversized_meta()
    {
        // Deeply nested iprp boxes must not recurse/stack-overflow.
        const int depth = 20_000;
        var nested = new byte[12 + depth * 8];
        var metaSize = (uint)nested.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(nested.AsSpan(0, 4), metaSize);
        "meta"u8.CopyTo(nested.AsSpan(4, 4));
        for (var i = 0; i < depth; i++)
        {
            var off = 12 + i * 8;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(nested.AsSpan(off, 4), (uint)(nested.Length - off));
            "iprp"u8.CopyTo(nested.AsSpan(off + 4, 4));
        }

        using (var deepStream = new MemoryStream(nested))
        {
            var info = ImageCodec.InspectAvif(deepStream);
            Assert.False(info.IsGrid);
            Assert.False(info.Unknown);
        }

        // Valid grid pitm+iinf followed by a malformed ipco must still report IsGrid=true.
        using var malformedMeta = new MemoryStream();
        var bw = new BinaryWriter(malformedMeta);
        void WriteBe32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, v);
            bw.Write(b);
        }
        // pitm (version 0, item_id = 1): 14 bytes
        var pitm = new byte[] { 0, 0, 0, 14, (byte)'p', (byte)'i', (byte)'t', (byte)'m', 0, 0, 0, 0, 0, 1 };
        // infe (version 2, item_id = 1, type = "grid"): 20 bytes
        var infe = new byte[]
        {
            0, 0, 0, 20, (byte)'i', (byte)'n', (byte)'f', (byte)'e',
            2, 0, 0, 0,
            0, 1, 0, 0,
            (byte)'g', (byte)'r', (byte)'i', (byte)'d'
        };
        // iinf (version 0, count = 1, containing infe): 14 + 20 = 34 bytes
        var iinf = new byte[14 + infe.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(iinf.AsSpan(0, 4), (uint)iinf.Length);
        "iinf"u8.CopyTo(iinf.AsSpan(4, 4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(iinf.AsSpan(12, 2), 1);
        infe.CopyTo(iinf, 14);
        // Malformed iprp containing a truncated ipco claiming 9999 bytes
        var badIprp = new byte[] { 0, 0, 0, 16, (byte)'i', (byte)'p', (byte)'r', (byte)'p', 0, 0, 0x27, 0x0F, (byte)'i', (byte)'p', (byte)'c', (byte)'o' };
        var totalMeta = 12 + pitm.Length + iinf.Length + badIprp.Length;
        WriteBe32((uint)totalMeta);
        bw.Write("meta"u8);
        WriteBe32(0);
        bw.Write(pitm);
        bw.Write(iinf);
        bw.Write(badIprp);
        malformedMeta.Position = 0;

        var malformedInfo = ImageCodec.InspectAvif(malformedMeta);
        Assert.True(malformedInfo.IsGrid);
        Assert.Equal(0, malformedInfo.Width);
        Assert.Equal(0, malformedInfo.Height);

        // Oversized (>4 MiB) meta box reports Unknown=true and conservative IsAvifGrid=true.
        using var hugeMeta = new MemoryStream();
        var hugeLen = 5 * 1024 * 1024;
        hugeMeta.SetLength(hugeLen);
        Span<byte> hugeHdr = stackalloc byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hugeHdr[..4], (uint)hugeLen);
        "meta"u8.CopyTo(hugeHdr.Slice(4, 4));
        hugeMeta.Write(hugeHdr);
        hugeMeta.Position = 0;

        var hugeInfo = ImageCodec.InspectAvif(hugeMeta);
        Assert.True(hugeInfo.Unknown);
        Assert.True(ImageCodec.IsAvifGrid(hugeMeta));
    }

    [Fact]
    public void Stream_thumbnail_rethrows_mid_stream_io_errors()
    {
        var jpeg = Painted(640, 960, 71).EncodeJpeg(90);
        using var failing = new FailingAfterBytesStream(jpeg, jpeg.Length / 2);
        Assert.Throws<IOException>(() => ImageCodec.JpegThumbnail(failing, 200, 80, enlarge: true));
    }

    private sealed class FailingAfterBytesStream(byte[] data, int failAt) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => _pos = (int)value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= failAt)
            {
                throw new IOException("Simulated corrupt archive read");
            }

            var take = Math.Min(count, failAt - _pos);
            Buffer.BlockCopy(data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            _pos = origin switch
            {
                SeekOrigin.Begin => (int)offset,
                SeekOrigin.Current => _pos + (int)offset,
                SeekOrigin.End => data.Length + (int)offset,
                _ => _pos
            };
            return _pos;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

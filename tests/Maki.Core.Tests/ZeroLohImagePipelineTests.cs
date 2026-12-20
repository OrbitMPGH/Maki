using Maki.Core.Import; using Maki.Core.Io; using NetVips; using VipsImage = NetVips.Image;
namespace Maki.Core.Tests;
public class ZeroLohImagePipelineTests {
    private static bool SkipJxl => !JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1";
    private static Raster Painted(int width, int height, int seed) {
        var image = new Raster(width, height, bands: 3);
        var rng = new Random(seed);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++) { var g = rng.Next(24); var r = (byte)Math.Clamp(x * 200 / Math.Max(1, width) + g, 0, 255); var gr = (byte)Math.Clamp(40 + g, 0, 255); var b = (byte)Math.Clamp(y * 200 / Math.Max(1, height) + g, 0, 255); image[x, y] = new Rgba(r, gr, b); }
        return image;
    }
    private static byte[] EncodeJxl(int width, int height, int seed, int bands) {
        if (bands == 3) { return EncodeJxl(Painted(width, height, seed)); }
        var rng = new Random(seed);
        var grey = new byte[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++) { grey[y * width + x] = (byte)Math.Clamp((x + y) * 180 / Math.Max(1, width + height) + rng.Next(24), 0, 255); }
        return JpegXl.Encode(grey, width, height, 1, 1.5f, 3);
    }
    private static byte[] EncodeWebp(Raster raster, bool lossless = false) {
        using var raw = VipsImage.NewFromMemory(raster.Pixels, raster.Width, raster.Height, raster.Bands, Enums.BandFormat.Uchar);
        using var srgb = raw.Copy(interpretation: raster.Bands == 1 ? Enums.Interpretation.Bw : Enums.Interpretation.Srgb);
        return srgb.WebpsaveBuffer(q: 85, lossless: lossless, effort: 2);
    }
    private static byte[] EncodeJxl(Raster raster) => JpegXl.Encode(raster.Pixels, raster.Width, raster.Height, raster.Bands, 1.5f, 3);
    private static MemoryStream PooledCopy(byte[] data) { var ms = PooledStreams.Get("test-stream", data.Length); ms.Write(data); ms.Position = 0; return ms; }
    private sealed class NonSeekableStream(byte[] data) : Stream {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { var n = Math.Min(count, data.Length - _pos); Buffer.BlockCopy(data, _pos, buffer, offset, n); _pos += n; return n; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    [Theory] [InlineData(3)]
    [InlineData(1)]
    public void Native_jxl_transcode_and_decode_match_managed_decode(int bands) {
        if (SkipJxl) return;
        var jxl = EncodeJxl(320, 480, 11 + bands, bands);
        var (expectedPixels, expectedW, expectedH, expectedBands) = JpegXl.Decode(jxl, ArchiveHealthAnalyzer.MaxPixels);
        using var decoded = ImageCodec.DecodeJpegXl(jxl);
        Equal(expectedW, decoded.Width);
        Equal(expectedH, decoded.Height);
        Equal(expectedBands, decoded.Bands);
        Equal(expectedPixels, decoded.WriteToMemory<byte>());
        var expectedEncoded = expectedBands == 1 ? ImageCodec.EncodeUpscaledGrey(expectedPixels, expectedW, expectedH) : ImageCodec.EncodeUpscaled(expectedPixels, expectedW, expectedH, grey: false, jpegXl: false);
        var actual = ImageCodec.TranscodeJpegXl(jxl, ArchiveHealthAnalyzer.MaxPixels);
        var actualSpan = ImageCodec.TranscodeUpscaledJpegXl(jxl.AsSpan());
        Equal(expectedEncoded.Extension, actual.Extension);
        Equal(expectedEncoded.Bytes, actual.Bytes);
        Equal(expectedEncoded.Bytes, actualSpan.Bytes);
    }
    [Fact] public void Stream_thumbnails_match_buffer_thumbnails_across_formats() {
        var samples = new List<(string Name, byte[] Bytes)> {
            ("jpeg", Painted(600, 900, 1).EncodeJpeg(88)),
            ("png", Painted(480, 720, 2).EncodePng()),
            ("webp", EncodeWebp(Painted(520, 780, 3))),
            ("webp-lossless", EncodeWebp(Painted(300, 450, 4), lossless: true)),
            ("avif", ImageCodec.EncodePage(Painted(320, 480, 5).EncodeJpeg(85), PageEncoding.Avif, 70, out _)!),
        };
        if (!SkipJxl) { samples.Add(("jxl", EncodeJxl(Painted(360, 540, 6)))); }
        foreach (var (_, bytes) in samples) {
            var expectedJpeg = ImageCodec.JpegThumbnail(bytes, 200, 80, enlarge: true);
            var expectedWebp = ImageCodec.WebpThumbnail(bytes, 200, 78, enlarge: true, effort: 2);
            using (var pooled = PooledCopy(bytes)) { Equal(expectedJpeg, ImageCodec.JpegThumbnail(pooled, 200, 80, enlarge: true)); }
            using (var pooled = PooledCopy(bytes)) { Equal(expectedWebp, ImageCodec.WebpThumbnail(pooled, 200, 78, enlarge: true, effort: 2)); }
            using (var nonSeek = new NonSeekableStream(bytes)) { Equal(expectedJpeg, ImageCodec.JpegThumbnail(nonSeek, 200, 80, enlarge: true)); }
        }
    }
    [Fact] public void Stream_recap_and_credit_shrink_match_buffer_shrink_byte_for_byte() {
        var samples = new List<byte[]> { Painted(600, 900, 21).EncodeJpeg(85), Painted(500, 750, 22).EncodePng(), EncodeWebp(Painted(480, 720, 23)), };
        if (!SkipJxl) { samples.Add(EncodeJxl(Painted(400, 600, 24))); }
        foreach (var bytes in samples) {
            var expectedRecap = RecapDetector.Shrink(bytes);
            using (var pooled = PooledCopy(bytes)) { var actualRecap = RecapDetector.Shrink(pooled); Equal(expectedRecap.Height, actualRecap.Height); Equal(expectedRecap.Pixels, actualRecap.Pixels); }
            var expectedCredit = CreditDetector.Shrink(bytes);
            using (var pooled = PooledCopy(bytes)) { var actualCredit = CreditDetector.Shrink(pooled); Equal(expectedCredit.Height, actualCredit.Height); Equal(expectedCredit.Grey.Pixels, actualCredit.Grey.Pixels); Equal(expectedCredit.Colour, actualCredit.Colour); Equal(expectedCredit.White, actualCredit.White); }
        }
    }
    [Fact] public void Stream_transcode_matches_buffer_transcode_and_weighs_without_moving_position() {
        var samples = new List<byte[]> { Painted(640, 960, 31).EncodePng(), EncodeWebp(Painted(540, 810, 32)), EncodeWebp(Painted(400, 600, 33), lossless: true), ImageCodec.EncodePage(Painted(320, 480, 34).EncodeJpeg(85), PageEncoding.Avif, 70, out _)!, };
        if (!SkipJxl) { samples.Add(EncodeJxl(Painted(360, 540, 35))); }
        foreach (var bytes in samples) {
            using var pooled = PooledCopy(bytes);
            Equal(ImageWorkGate.Weigh(bytes), ImageWorkGate.Weigh(pooled));
            Equal(0, pooled.Position);
            Equal(ImageCodec.Transcode(bytes, TranscodeFormat.Jpeg), ImageCodec.Transcode(pooled, TranscodeFormat.Jpeg));
            pooled.Position = 0;
            var (expectedBrowser, expectedType) = ImageCodec.TranscodeForBrowser(bytes);
            var (actualBrowser, actualType) = ImageCodec.TranscodeForBrowser(pooled);
            Equal(expectedType, actualType);
            Equal(expectedBrowser, actualBrowser);
        }
    }
    [Fact] public void Avif_stream_inspection_matches_buffer_grid_detection_and_restores_position() {
        var grid = ImageCodec.EncodePage(Painted(720, 4200, 41).EncodeJpeg(80), PageEncoding.Avif, 70, out _)!;
        var single = ImageCodec.EncodePage(Painted(240, 360, 42).EncodeJpeg(80), PageEncoding.Avif, 70, out _)!;
        using (var gridStream = PooledCopy(grid)) { var info = ImageCodec.InspectAvif(gridStream); True(info.IsGrid); Equal(720, info.Width); Equal(4200, info.Height); Equal(0, gridStream.Position); True(ImageCodec.IsAvifGrid(gridStream)); Equal(0, gridStream.Position); }
        using (var singleStream = PooledCopy(single)) { var info = ImageCodec.InspectAvif(singleStream); False(info.IsGrid); Equal(240, info.Width); Equal(360, info.Height); Equal(0, singleStream.Position); False(ImageCodec.IsAvifGrid(singleStream)); }
        using (var garbage = PooledCopy([1, 2, 3, 4, 5, 6, 7, 8, 9, 10])) { var info = ImageCodec.InspectAvif(garbage); False(info.IsGrid); Equal(0, info.Width); Equal(0, garbage.Position); }
    }
    [Fact] public void Single_decode_render_posters_matches_full_outputs_and_preserves_small_quality() {
        var source = Painted(1200, 1800, 51).EncodePng();
        var expectedJpeg = ImageCodec.JpegThumbnail(source, 400, 90, enlarge: false);
        var expectedWebp = ImageCodec.WebpThumbnail(source, 400, 82, enlarge: false);
        var expectedSmallJpeg = ImageCodec.JpegThumbnail(source, 240, 85, enlarge: false);
        using var stream = PooledCopy(source);
        var posters = ImageCodec.RenderPosters(stream, 400, 90, 82, 240, 85, 80);
        Equal(expectedJpeg, posters.Jpeg);
        Equal(expectedWebp, posters.Webp);
        NotNull(posters.SmallJpeg);
        NotNull(posters.SmallWebp);
        var smallJpegHdr = ImageCodec.Identify(posters.SmallJpeg!);
        var smallWebpHdr = ImageCodec.Identify(posters.SmallWebp!);
        Equal(new ImageHeader(240, 360, ImageFormat.Jpeg), smallJpegHdr);
        Equal(new ImageHeader(240, 360, ImageFormat.Webp), smallWebpHdr);
        var refPixels = Raster.Decode(expectedSmallJpeg, bands: 3);
        var actPixels = Raster.Decode(posters.SmallJpeg!, bands: 3);
        long absDiff = 0;
        for (var i = 0; i < refPixels.Pixels.Length; i++) { absDiff += Math.Abs(refPixels.Pixels[i] - actPixels.Pixels[i]); }
        var meanDiff = (double)absDiff / refPixels.Pixels.Length;
        True(meanDiff < 3.0, $"Expected close visual parity for small poster, got mean diff {meanDiff:F2}");
        var narrow = Painted(180, 270, 52).EncodePng();
        using var narrowStream = PooledCopy(narrow);
        var narrowPosters = ImageCodec.RenderPosters(narrowStream, 400, 90, 82, 240, 85, 80);
        Equal(new ImageHeader(180, 270, ImageFormat.Jpeg), ImageCodec.Identify(narrowPosters.Jpeg));
        Equal(new ImageHeader(180, 270, ImageFormat.Jpeg), ImageCodec.Identify(narrowPosters.SmallJpeg!));
        Equal(new ImageHeader(180, 270, ImageFormat.Webp), ImageCodec.Identify(narrowPosters.SmallWebp!));
        using var uprightRaw = VipsImage.NewFromMemory(Painted(900, 600, 53).Pixels, 900, 600, 3, Enums.BandFormat.Uchar);
        using var uprightSrgb = uprightRaw.Copy(interpretation: Enums.Interpretation.Srgb);
        using var rotated = uprightSrgb.Mutate(m => m.Set(GValue.GIntType, "orientation", 6));
        var rotatedJpeg = rotated.JpegsaveBuffer(q: 90);
        using var rotatedStream = PooledCopy(rotatedJpeg);
        var rotatedPosters = ImageCodec.RenderPosters(rotatedStream, 400, 90, 82, 240, 85, 80);
        Equal(new ImageHeader(400, 600, ImageFormat.Jpeg), ImageCodec.Identify(rotatedPosters.Jpeg));
        Equal(new ImageHeader(400, 600, ImageFormat.Webp), ImageCodec.Identify(rotatedPosters.Webp!));
        Equal(new ImageHeader(240, 360, ImageFormat.Jpeg), ImageCodec.Identify(rotatedPosters.SmallJpeg!));
        Equal(new ImageHeader(240, 360, ImageFormat.Webp), ImageCodec.Identify(rotatedPosters.SmallWebp!));
        using var checkedPoster = VipsImage.NewFromBuffer(rotatedPosters.Jpeg);
        False(checkedPoster.Contains("exif-data"));
    }
    [Fact] public async Task Pooled_capped_reads_and_local_cover_respect_limits() {
        var payload = new byte[200_000];
        Random.Shared.NextBytes(payload);
        Equal(payload, PooledStreams.ReadAllBytesCapped(new MemoryStream(payload), 250_000, "test-cap", payload.Length));
        Null(PooledStreams.ReadAllBytesCapped(new MemoryStream(payload), 100_000, "test-cap", payload.Length));
        Null(PooledStreams.ReadAllBytesCapped(new NonSeekableStream(payload), 100_000, "test-cap"));
        using var copied = await PooledStreams.CopyCappedAsync(new NonSeekableStream(payload), 250_000, "test-cap-async", default);
        NotNull(copied);
        Equal(0, copied!.Position);
        Equal(payload, copied.ToArray());
        Null(await PooledStreams.CopyCappedAsync(new NonSeekableStream(payload), 100_000, "test-cap-async", default));
        var dir = Directory.CreateTempSubdirectory("maki-local-cover-").FullName;
        try {
            var jpeg = Painted(120, 180, 61).EncodeJpeg(85);
            var cbz = Combine(dir, "Vol 01.cbz");
            using (var zip = ZipFile.Open(cbz, ZipArchiveMode.Create)) { using var entry = zip.CreateEntry("001.jpg").Open(); entry.Write(jpeg); }
            Equal(jpeg, LocalSeriesMetadata.FindCover(dir, ComicSourceScanner.Scan(dir)));
        } finally { Directory.Delete(dir, recursive: true); }
    }
    [Fact] public async Task Native_byte_buffer_reads_streams_and_rejects_access_after_dispose() {
        var data = new byte[150_000];
        Random.Shared.NextBytes(data);
        using (var buf = await NativeByteBuffer.ReadStreamAsync(new NonSeekableStream(data), default)) { Equal(data.Length, buf.Length); True(buf.Span.SequenceEqual(data)); }
        using (var empty = NativeByteBuffer.ReadStream(new MemoryStream([]))) { Equal(0, empty.Length); True(empty.Span.IsEmpty); }
        var disposed = NativeByteBuffer.ReadStream(new MemoryStream(data));
        disposed.Dispose();
        Throws<ObjectDisposedException>(() => _ = disposed.Span.Length);
    }
    [Fact] public void Avif_stream_inspection_handles_deep_iprp_malformed_ipco_and_oversized_meta() {
        const int depth = 20_000;
        var nested = new byte[12 + depth * 8];
        var metaSize = (uint)nested.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(nested.AsSpan(0, 4), metaSize);
        "meta"u8.CopyTo(nested.AsSpan(4, 4));
        for (var i = 0; i < depth; i++) { var off = 12 + i * 8; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(nested.AsSpan(off, 4), (uint)(nested.Length - off)); "iprp"u8.CopyTo(nested.AsSpan(off + 4, 4)); }
        using (var deepStream = new MemoryStream(nested)) { var info = ImageCodec.InspectAvif(deepStream); False(info.IsGrid); False(info.Unknown); }
        using var malformedMeta = new MemoryStream();
        var bw = new BinaryWriter(malformedMeta);
        void WriteBe32(uint v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, v); bw.Write(b); }
        var pitm = new byte[] { 0, 0, 0, 14, (byte)'p', (byte)'i', (byte)'t', (byte)'m', 0, 0, 0, 0, 0, 1 };
        var infe = new byte[] { 0, 0, 0, 20, (byte)'i', (byte)'n', (byte)'f', (byte)'e', 2, 0, 0, 0, 0, 1, 0, 0, (byte)'g', (byte)'r', (byte)'i', (byte)'d' };
        var iinf = new byte[14 + infe.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(iinf.AsSpan(0, 4), (uint)iinf.Length);
        "iinf"u8.CopyTo(iinf.AsSpan(4, 4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(iinf.AsSpan(12, 2), 1);
        infe.CopyTo(iinf, 14);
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
        True(malformedInfo.IsGrid);
        Equal(0, malformedInfo.Width);
        Equal(0, malformedInfo.Height);
        using var hugeMeta = new MemoryStream();
        var hugeLen = 5 * 1024 * 1024;
        hugeMeta.SetLength(hugeLen);
        Span<byte> hugeHdr = stackalloc byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hugeHdr[..4], (uint)hugeLen);
        "meta"u8.CopyTo(hugeHdr.Slice(4, 4));
        hugeMeta.Write(hugeHdr);
        hugeMeta.Position = 0;
        var hugeInfo = ImageCodec.InspectAvif(hugeMeta);
        True(hugeInfo.Unknown);
        True(ImageCodec.IsAvifGrid(hugeMeta));
    }
    [Fact] public void Stream_thumbnail_rethrows_mid_stream_io_errors() { var jpeg = Painted(640, 960, 71).EncodeJpeg(90); using var failing = new FailingAfterBytesStream(jpeg, jpeg.Length / 2); Throws<IOException>(() => ImageCodec.JpegThumbnail(failing, 200, 80, enlarge: true)); }
    private sealed class FailingAfterBytesStream(byte[] data, int failAt) : Stream {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => _pos = (int)value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) {
            if (_pos >= failAt) { throw new IOException("Simulated corrupt archive read"); }
            var take = Math.Min(count, failAt - _pos);
            Buffer.BlockCopy(data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin) {
            _pos = origin switch { SeekOrigin.Begin => (int)offset, SeekOrigin.Current => _pos + (int)offset, SeekOrigin.End => data.Length + (int)offset, _ => _pos };
            return _pos;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

using System.IO.Compression;
using Maki.Core.Images;
using Maki.Core.Reading;
namespace Maki.Core.Tests;
public class ArchiveHealthAnalyzerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-analyzer-").FullName;
    public void Dispose() => Directory.Delete(root, true);
    private string Archive(params (string Name, byte[] Bytes)[] entries)
    {
        var path = Path.Combine(root, Guid.NewGuid() + ".cbz");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries) { using var stream = zip.CreateEntry(name).Open(); stream.Write(bytes); }
        return path;
    }
    private static byte[] Png(int compression = 6)
    {
        var image = new Raster(32, 48);
        for (var y = 0; y < image.Height; y++)
        for (var x = 0; x < image.Width; x++) image[x,y] = new Rgba((byte)(x*7), (byte)(y*5), (byte)((x+y)*3));
        return image.EncodePng(compression);
    }
    /// <summary>A 24-bit BMP written by hand: libvips has no BMP saver.</summary>
    private static byte[] Bmp(int width, int height)
    {
        var stride = (width * 3 + 3) & ~3;
        var bytes = new byte[54 + stride * height];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(width).CopyTo(bytes, 18);
        BitConverter.GetBytes(height).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        return bytes;
    }
    [Fact] public async Task Detects_empty_and_missing_files()
    {
        var path = Path.Combine(root,"empty.cbz"); await File.WriteAllBytesAsync(path, []);
        var empty = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Contains(empty.Problems,p=>p.Kind=="empty"); Assert.NotNull(empty.Hash);
        File.Delete(path); Assert.Contains((await ArchiveHealthAnalyzer.AnalyzeAsync(path)).Problems,p=>p.Kind=="missing");
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_password_is_named_as_the_reason_in_a_zip_and_in_a_pdf(bool verify)
    {
        var zip = Archive(("1.png", Png()));
        ComicSourceScannerTests.Lock(zip);
        Assert.Equal("health.finding.encrypted", Assert.Single((await ArchiveHealthAnalyzer.AnalyzeAsync(zip, verify: verify)).Problems).MessageKey);

        // Owner and user hashes no password was made from, so the empty one is refused.
        var pdf = Path.Combine(root, "locked.pdf");
        var hash = string.Concat(Enumerable.Repeat("5A", 32));
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> >>",
            $"<< /Filter /Standard /V 1 /R 2 /P -4 /O <{hash}> /U <{hash}> >>"
        ];
        var text = "%PDF-1.4\n";
        var xref = $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n";
        for (var i = 0; i < objects.Length; i++)
        {
            xref += $"{text.Length:D10} 00000 n \n";
            text += $"{i + 1} 0 obj\n{objects[i]}\nendobj\n";
        }
        await File.WriteAllTextAsync(pdf, text + xref +
            $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R /Encrypt 4 0 R /ID [<0123456789ABCDEF0123456789ABCDEF> <0123456789ABCDEF0123456789ABCDEF>] >>\nstartxref\n{text.Length}\n%%EOF\n");
        Assert.Equal("health.finding.encrypted", Assert.Single((await ArchiveHealthAnalyzer.AnalyzeAsync(pdf, verify: verify)).Problems).MessageKey);

        var broken = Path.Combine(root, "broken.pdf");
        await File.WriteAllTextAsync(broken, "broken");
        Assert.Equal("health.finding.pdfCorrupt", Assert.Single((await ArchiveHealthAnalyzer.AnalyzeAsync(broken, verify: verify)).Problems).MessageKey);
    }
    [Fact] public async Task Detects_invalid_zip_and_empty_page_catalog()
    {
        var path = Path.Combine(root,"bad.cbz"); await File.WriteAllTextAsync(path,"broken");
        Assert.Contains((await ArchiveHealthAnalyzer.AnalyzeAsync(path)).Problems,p=>p.Kind=="corrupt");
        Assert.Contains((await ArchiveHealthAnalyzer.AnalyzeAsync(Archive(("ComicInfo.xml", "<ComicInfo/>"u8.ToArray())))).Problems,p=>p.Kind=="noPages");
    }
    // Regression: page order used to sort lexically, so an unpadded archive's 10.png reported
    // right after 1.png, disagreeing with what CbzReader/VolumeChapterScanner actually read.
    [Fact] public async Task Page_order_is_natural_not_lexical()
    {
        var path = Archive(("10.png",Png()),("1.png",Png()),("2.png",Png()));
        var index = await ArchiveHealthAnalyzer.AnalyzeAsync(path);
        Assert.Equal(["1.png","2.png","10.png"], index.Pages.Select(p=>p.Name));
        var verified = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Equal(["1.png","2.png","10.png"], verified.Pages.Select(p=>p.Name));
    }
    [Fact] public async Task Indexing_takes_the_archive_at_its_word()
    {
        var path = Archive(("1.png",Png()),("2.png",Png()));
        var index = await ArchiveHealthAnalyzer.AnalyzeAsync(path);
        Assert.False(index.Verified);
        Assert.Equal("complete",index.Status);
        // The directory names the pages and orders them; it says nothing about their contents.
        Assert.Equal(2,index.Pages.Count);
        Assert.Null(index.Hash);
        Assert.All(index.Pages,p=>Assert.Null(p.RawHash));
        Assert.All(index.Pages,p=>Assert.Equal(0,p.Width));

        var verified = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.True(verified.Verified);
        Assert.NotNull(verified.Hash);
        Assert.All(verified.Pages,p=>Assert.NotNull(p.RawHash));
        Assert.All(verified.Pages,p=>Assert.Equal(32,p.Width));
    }
    [Fact] public async Task Only_a_verify_catches_bytes_that_rotted_on_disk()
    {
        // Stored uncompressed, so the page sits verbatim in the file and one flipped byte leaves
        // the checksum the archive recorded for that entry pointing at content that is no longer
        // there. This is the whole reason verify reads anything: the directory still describes a
        // perfectly good archive.
        var page = Png();
        var path = Path.Combine(root, Guid.NewGuid() + ".cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("1.png", CompressionLevel.NoCompression).Open();
            stream.Write(page);
        }
        var bytes = await File.ReadAllBytesAsync(path);
        var at = Enumerable.Range(0, bytes.Length - page.Length)
            .First(i => bytes.Skip(i).Take(page.Length).SequenceEqual(page));
        bytes[at + 40] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes);

        Assert.Empty((await ArchiveHealthAnalyzer.AnalyzeAsync(path)).Problems);
        Assert.Contains((await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true)).Problems,p=>p.Kind=="corrupt");
    }
    [Fact] public async Task Unsupported_avif_is_partial_not_corrupt()
    {
        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(Archive(("1.avif",new byte[256])), default, null, null, verify: true);
        Assert.Equal("partial",result.Status); Assert.NotNull(result.Hash);
        Assert.All(result.Problems,p=>Assert.Equal("info",p.Severity));
    }
    [Fact] public async Task Damaged_image_is_reported()
    {
        var archive = Archive(("1.png","broken"u8.ToArray()));
        // The index takes the name at its word; only reading the bytes shows it is not an image.
        Assert.Empty((await ArchiveHealthAnalyzer.AnalyzeAsync(archive)).Problems);
        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(archive, default, null, null, verify: true);
        Assert.Contains(result.Problems,p=>p.Kind=="damagedImage");
    }
    [Fact] public async Task A_truncated_header_is_reported_not_thrown()
    {
        // Every cut of a BMP, JPEG and WebP header must come back as a page, damaged or not,
        // never as an exception that aborts the archive's analysis.
        var image = new Raster(40, 30);
        foreach (var (name, good) in new[] { ("1.bmp", Bmp(40, 30)), ("1.jpg", image.EncodeJpeg(75)), ("1.webp", image.EncodeWebp(75)) })
        {
            for (var cut = 4; cut < Math.Min(good.Length, 120); cut += 2)
            {
                var result = await ArchiveHealthAnalyzer.AnalyzeAsync(Archive((name, good[..cut])), default, null, null, verify: true);
                Assert.Single(result.Pages);
            }
        }
    }
    [Fact] public async Task Too_many_entries_are_incomplete_not_corrupt()
    {
        var path = Archive(Enumerable.Range(0,10001).Select(i=>($"{i}.txt",Array.Empty<byte>())).ToArray());
        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(path);
        Assert.Equal("partial",result.Status); Assert.DoesNotContain(result.Problems,p=>p.Kind=="corrupt");
    }
    [Fact] public async Task Cancellation_propagates()
    {
        using var ct = new CancellationTokenSource(); ct.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>ArchiveHealthAnalyzer.AnalyzeAsync(Archive(("1.png",Png())),ct.Token));
    }
    [Fact] public async Task Corrupt_tail_byte_is_caught_by_crc_check()
    {
        var page = Png();
        // Round up to a length with remainder 5 mod 8 so the slicing-by-8 tail loop is exercised.
        var padded = new byte[((page.Length + 7) & ~7) + 5];
        page.CopyTo(padded, 0);
        var path = Path.Combine(root, Guid.NewGuid() + ".cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("1.png", CompressionLevel.NoCompression).Open();
            stream.Write(padded);
        }
        var bytes = await File.ReadAllBytesAsync(path);
        var at = Enumerable.Range(0, bytes.Length - padded.Length)
            .First(i => bytes.Skip(i).Take(padded.Length).SequenceEqual(padded));
        bytes[at + padded.Length - 1] ^= 0x01;
        await File.WriteAllBytesAsync(path, bytes);

        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Contains(result.Problems, p => p.Kind == "corrupt" && p.MessageKey == "health.finding.entryChecksumFailed");
    }
    [Fact] public async Task Corrupt_non_image_entry_is_caught_by_streaming_crc_check()
    {
        var xml = new byte[100_000];
        new Random(77).NextBytes(xml);
        var path = Path.Combine(root, Guid.NewGuid() + ".cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var s = zip.CreateEntry("ComicInfo.xml", CompressionLevel.NoCompression).Open()) s.Write(xml);
            using (var s = zip.CreateEntry("1.png", CompressionLevel.NoCompression).Open()) s.Write(Png());
        }
        var bytes = await File.ReadAllBytesAsync(path);
        var at = Enumerable.Range(0, bytes.Length - xml.Length)
            .First(i => bytes.Skip(i).Take(xml.Length).SequenceEqual(xml));
        bytes[at + xml.Length - 3] ^= 0x40;
        await File.WriteAllBytesAsync(path, bytes);

        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Contains(result.Problems, p => p.Kind == "corrupt" && p.MessageKey == "health.finding.entryChecksumFailed");
    }

    [Fact]
    public void Hardware_crc32_matches_software_table_across_sizes_and_streaming_chunks()
    {
        var rng = new Random(2026);
        var data = new byte[128 * 1024 + 37];
        rng.NextBytes(data);

        foreach (var len in new[] { 0, 1, 7, 8, 15, 16, 31, 63, 64, 65, 79, 80, 127, 128, 129, 255, 513, 4096, 65536, data.Length })
        {
            var slice = data.AsSpan(0, len);
            Assert.Equal(
                ArchiveHealthAnalyzer.UpdateCrc32Software(uint.MaxValue, slice),
                ArchiveHealthAnalyzer.UpdateCrc32(uint.MaxValue, slice));
            Assert.Equal(
                ArchiveHealthAnalyzer.UpdateCrc32Software(0x12345678u, slice),
                ArchiveHealthAnalyzer.UpdateCrc32(0x12345678u, slice));
        }

        // Verify streaming in irregular chunks matches one-shot software CRC.
        var streamed = uint.MaxValue;
        var offset = 0;
        var chunkSizes = new[] { 13, 64, 127, 4096, 65536, 17, 1024 };
        var ci = 0;
        while (offset < data.Length)
        {
            var take = Math.Min(chunkSizes[ci++ % chunkSizes.Length], data.Length - offset);
            streamed = ArchiveHealthAnalyzer.UpdateCrc32(streamed, data.AsSpan(offset, take));
            offset += take;
        }

        Assert.Equal(ArchiveHealthAnalyzer.UpdateCrc32Software(uint.MaxValue, data), streamed);
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Fastest)]
    public async Task Large_entries_over_2_mib_stream_with_exact_hash_dimensions_and_order(CompressionLevel level)
    {
        var largePng = LargePngOver2MiB();
        Assert.True(largePng.Length > ArchiveHealthAnalyzer.StreamingEntryThresholdBytes);
        var smallPng = Png();

        var path = Path.Combine(root, Guid.NewGuid() + ".cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var s = zip.CreateEntry("2.png", level).Open()) s.Write(largePng);
            using (var s = zip.CreateEntry("1.png", level).Open()) s.Write(smallPng);
            using (var s = zip.CreateEntry("ComicInfo.xml", level).Open()) s.Write("<ComicInfo/>"u8);
        }

        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Equal("complete", result.Status);
        Assert.Empty(result.Problems);
        Assert.Equal(2, result.Pages.Count);
        Assert.Equal("1.png", result.Pages[0].Name);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(smallPng)), result.Pages[0].RawHash);
        Assert.Equal((32, 48), (result.Pages[0].Width, result.Pages[0].Height));
        Assert.Equal("2.png", result.Pages[1].Name);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(largePng)), result.Pages[1].RawHash);
        Assert.Equal((1024, 900), (result.Pages[1].Width, result.Pages[1].Height));
    }

    [Fact]
    public async Task Large_entry_over_2_mib_falls_back_when_header_metadata_exceeds_64kb_and_catches_crc_and_damage()
    {
        // 1. Valid >2 MiB JPEG whose SOF sits past 64 KB of COM segments (forces header fallback).
        var baseJpeg = new Raster(64, 48).EncodeJpeg(90);
        var largeMetaJpeg = ImageCodecTests.InsertJpegCommentSegments(baseJpeg, ArchiveHealthAnalyzer.StreamingEntryThresholdBytes + 128 * 1024);
        Assert.True(largeMetaJpeg.Length > ArchiveHealthAnalyzer.StreamingEntryThresholdBytes);

        // 2. Large >2 MiB damaged image (garbage bytes).
        var garbage = new byte[ArchiveHealthAnalyzer.StreamingEntryThresholdBytes + 4096];
        new Random(99).NextBytes(garbage);

        // 3. Large >2 MiB unsupported AVIF.
        var badAvif = new byte[ArchiveHealthAnalyzer.StreamingEntryThresholdBytes + 4096];
        badAvif[4] = (byte)'f'; badAvif[5] = (byte)'t'; badAvif[6] = (byte)'y'; badAvif[7] = (byte)'p';
        badAvif[8] = (byte)'a'; badAvif[9] = (byte)'v'; badAvif[10] = (byte)'i'; badAvif[11] = (byte)'f';

        var path = Path.Combine(root, Guid.NewGuid() + ".cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var s = zip.CreateEntry("1.jpg", CompressionLevel.NoCompression).Open()) s.Write(largeMetaJpeg);
            using (var s = zip.CreateEntry("2.png", CompressionLevel.NoCompression).Open()) s.Write(garbage);
            using (var s = zip.CreateEntry("3.avif", CompressionLevel.NoCompression).Open()) s.Write(badAvif);
        }

        // Flip one byte deep inside 1.jpg's COM padding to trigger CRC failure while keeping JPEG valid.
        var archiveBytes = await File.ReadAllBytesAsync(path);
        var jpegOffset = FindSubsequence(archiveBytes, largeMetaJpeg.AsSpan(0, 64));
        archiveBytes[jpegOffset + 1024 * 1024] ^= 0x55;
        await File.WriteAllBytesAsync(path, archiveBytes);
        largeMetaJpeg[1024 * 1024] ^= 0x55;

        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Equal("partial", result.Status);
        Assert.Contains(result.Problems, p => p.Kind == "corrupt" && p.MessageKey == "health.finding.entryChecksumFailed");
        Assert.Contains(result.Problems, p => p.Kind == "damagedImage" && p.MessageKey == "health.finding.cannotRead");
        Assert.Contains(result.Problems, p => p.Kind == "incomplete" && p.MessageKey == "health.finding.unsupportedDecoder");

        Assert.Equal(3, result.Pages.Count);
        Assert.Equal(("1.jpg", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(largeMetaJpeg)), 64, 48),
            (result.Pages[0].Name, result.Pages[0].RawHash, result.Pages[0].Width, result.Pages[0].Height));
        Assert.Equal(("2.png", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(garbage)), 0, 0),
            (result.Pages[1].Name, result.Pages[1].RawHash, result.Pages[1].Width, result.Pages[1].Height));
        Assert.Equal(("3.avif", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(badAvif)), 0, 0),
            (result.Pages[2].Name, result.Pages[2].RawHash, result.Pages[2].Width, result.Pages[2].Height));
    }

    [Fact]
    public async Task Large_valid_avif_over_2_mib_with_eof_metadata_identifies_cleanly()
    {
        // Build a valid AVIF, then relocate its meta box after a >2 MiB free box so the metadata sits past 64 KB.
        var raster = new Raster(64, 48, bands: 3);
        for (var y = 0; y < raster.Height; y++)
        for (var x = 0; x < raster.Width; x++)
            raster[x, y] = new Rgba((byte)(x * 4), (byte)(y * 5), 120);

        byte[] avif;
        using (var img = NetVips.Image.NewFromMemory(raster.Pixels, raster.Width, raster.Height, 3, NetVips.Enums.BandFormat.Uchar)
            .Copy(interpretation: NetVips.Enums.Interpretation.Srgb))
        {
            avif = img.HeifsaveBuffer(q: 60, bitdepth: 8, compression: NetVips.Enums.ForeignHeifCompression.Av1, effort: 8);
        }

        var paddedAvif = MoveAvifMetaPastOffset(avif, ArchiveHealthAnalyzer.StreamingEntryThresholdBytes + 64 * 1024);
        Assert.True(paddedAvif.Length > ArchiveHealthAnalyzer.StreamingEntryThresholdBytes);
        Assert.Equal(new ImageHeader(64, 48, ImageFormat.Avif), ImageCodec.Identify(paddedAvif));

        var path = Path.Combine(root, Guid.NewGuid() + ".cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var s = zip.CreateEntry("1.avif", CompressionLevel.NoCompression).Open();
            s.Write(paddedAvif);
        }

        var result = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Equal("complete", result.Status);
        Assert.Empty(result.Problems);
        var page = Assert.Single(result.Pages);
        Assert.Equal(("1.avif", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(paddedAvif)), 64, 48),
            (page.Name, page.RawHash, page.Width, page.Height));
    }

    private static byte[] LargePngOver2MiB()
    {
        var image = new Raster(1024, 900, bands: 3);
        var rng = new Random(42);
        for (var y = 0; y < image.Height; y++)
        for (var x = 0; x < image.Width; x++)
        {
            image[x, y] = new Rgba((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
        }

        return image.EncodePng(compression: 1);
    }

    private static int FindSubsequence(byte[] haystack, ReadOnlySpan<byte> needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                return i;
            }
        }

        throw new InvalidOperationException("Subsequence not found.");
    }

    /// <summary>
    /// Rewrites an ISO BMFF AVIF by inserting a `free` box after `ftyp` and updating `iloc` offsets
    /// (or placing `meta` after `mdat` + `free`), so the file is >2 MiB and valid for libheif.
    /// </summary>
    private static byte[] MoveAvifMetaPastOffset(byte[] avif, int padSize)
    {
        // Locate top-level boxes: ftyp, meta, mdat
        var boxes = new List<(string Type, int Start, int Length)>();
        var pos = 0;
        while (pos + 8 <= avif.Length)
        {
            var size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(avif.AsSpan(pos, 4));
            var type = System.Text.Encoding.ASCII.GetString(avif, pos + 4, 4);
            if (size < 8 || pos + size > avif.Length) break;
            boxes.Add((type, pos, size));
            pos += size;
        }

        var ftyp = boxes.Single(b => b.Type == "ftyp");
        var meta = boxes.Single(b => b.Type == "meta");
        var mdat = boxes.Single(b => b.Type == "mdat");

        // Layout: [ftyp] [mdat] [free(padSize)] [meta(with updated iloc base/extent offset)]
        var oldMdatStart = mdat.Start;
        var newMdatStart = ftyp.Length;
        var offsetDelta = newMdatStart - oldMdatStart;

        var metaCopy = avif.AsSpan(meta.Start, meta.Length).ToArray();
        PatchIlocOffsets(metaCopy, offsetDelta);

        var freeBox = new byte[padSize];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(freeBox.AsSpan(0, 4), padSize);
        freeBox[4] = (byte)'f'; freeBox[5] = (byte)'r'; freeBox[6] = (byte)'e'; freeBox[7] = (byte)'e';

        using var ms = new MemoryStream(ftyp.Length + mdat.Length + padSize + metaCopy.Length);
        ms.Write(avif, ftyp.Start, ftyp.Length);
        ms.Write(avif, mdat.Start, mdat.Length);
        ms.Write(freeBox);
        ms.Write(metaCopy);
        return ms.ToArray();
    }

    private static void PatchIlocOffsets(byte[] meta, int delta)
    {
        // meta is a FullBox: 8-byte header + 4-byte version/flags, followed by child boxes
        var pos = 12;
        while (pos + 8 <= meta.Length)
        {
            var size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(meta.AsSpan(pos, 4));
            var type = System.Text.Encoding.ASCII.GetString(meta, pos + 4, 4);
            if (size < 8 || pos + size > meta.Length) break;
            if (type == "iloc")
            {
                var version = meta[pos + 8];
                var p = pos + 12;
                var offSize = (meta[p] >> 4) & 0xF;
                var lenSize = meta[p] & 0xF;
                var baseSize = (meta[p + 1] >> 4) & 0xF;
                var idxSize = version is 1 or 2 ? (meta[p + 1] & 0xF) : 0;
                p += 2;
                int itemCount;
                if (version < 2) { itemCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(meta.AsSpan(p, 2)); p += 2; }
                else { itemCount = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(meta.AsSpan(p, 4)); p += 4; }

                for (var i = 0; i < itemCount; i++)
                {
                    p += version < 2 ? 2 : 4; // item_ID
                    var constructionMethod = 0;
                    if (version is 1 or 2)
                    {
                        constructionMethod = meta[p + 1] & 0xF;
                        p += 2;
                    }
                    p += 2; // data_reference_index
                    if (baseSize > 0)
                    {
                        if (constructionMethod == 0) AdjustBigEndian(meta, p, baseSize, delta);
                        p += baseSize;
                    }
                    var extentCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(meta.AsSpan(p, 2));
                    p += 2;
                    for (var e = 0; e < extentCount; e++)
                    {
                        p += idxSize;
                        if (offSize > 0)
                        {
                            if (constructionMethod == 0 && baseSize == 0) AdjustBigEndian(meta, p, offSize, delta);
                            p += offSize;
                        }
                        p += lenSize;
                    }
                }
                return;
            }
            pos += size;
        }
    }

    private static void AdjustBigEndian(byte[] buf, int offset, int width, int delta)
    {
        if (width == 4)
        {
            var v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(offset, 4));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset, 4), (uint)(v + delta));
        }
        else if (width == 8)
        {
            var v = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(offset, 8));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(offset, 8), (ulong)((long)v + delta));
        }
    }
}

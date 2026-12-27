using Maki.Core.Download;
using Maki.Core.Images;

namespace Maki.Core.Tests;

/// <summary>
/// The gate between a downloaded page and the CBZ it gets packaged into. Worth testing directly:
/// a false negative fails a whole chapter over one file, and a false positive ships a corrupt
/// archive that only surfaces when somebody opens it months later.
/// </summary>
public class ImageValidatorTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("maki-imgvalidator").FullName;

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WritePng(string name, int width, int height)
    {
        return Write(name, new Raster(width, height).EncodePng());
    }

    /// <summary>
    /// The regression this class exists for. Some sources pad a chapter with separator pages that
    /// encode to well under the old 128-byte floor; rejecting them on length alone failed the whole
    /// download over a file that decodes perfectly well.
    /// </summary>
    [Fact]
    public async Task Accepts_a_bitmap()
    {
        const int width = 40, height = 30, stride = width * 3;
        var bytes = new byte[54 + (stride * height)];
        "BM"u8.CopyTo(bytes);
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(width).CopyTo(bytes, 18);
        BitConverter.GetBytes(height).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        var path = Write("page.jpg", bytes);

        Assert.True(await ImageValidator.IsValidImageAsync(path));
        Assert.Equal(".bmp", ImageValidator.ExtensionOf(path));
    }

    [Fact]
    public void A_page_is_named_by_its_bytes()
    {
        Assert.Equal(".png", ImageValidator.ExtensionOf(WritePng("page.jpg", 4, 4)));
        Assert.Equal(".jxl", ImageValidator.ExtensionOf(Write("page.webp", [0xFF, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])));
        Assert.Null(ImageValidator.ExtensionOf(Write("odd.jpg", "neither"u8.ToArray())));
        Assert.Null(ImageValidator.ExtensionOf(Write("empty.jpg", [])));
    }

    [Fact]
    public async Task Accepts_a_tiny_but_decodable_image()
    {
        var path = WritePng("separator.png", 1, 1);

        Assert.True(new FileInfo(path).Length < 128);
        Assert.True(await ImageValidator.IsValidImageAsync(path));
    }

    /// <summary>
    /// Dropping the length floor must not soften what "invalid" means: these are the shapes a
    /// failed download actually takes, and each one has to keep failing.
    /// </summary>
    [Fact]
    public async Task Rejects_an_empty_file()
    {
        Assert.False(await ImageValidator.IsValidImageAsync(Write("empty.png", [])));
    }

    [Fact]
    public async Task Rejects_an_html_error_page_served_with_an_image_name()
    {
        var body = "<!doctype html><html><body>404 not found</body></html>"u8.ToArray();

        Assert.False(await ImageValidator.IsValidImageAsync(Write("page.jpg", body)));
    }

    /// <summary>Right magic, no decodable image behind it — a truncated or interrupted download.</summary>
    [Fact]
    public async Task Rejects_a_truncated_png()
    {
        var full = await File.ReadAllBytesAsync(WritePng("full.png", 200, 200));

        Assert.False(await ImageValidator.IsValidImageAsync(Write("cut.png", full[..40])));
    }

    [Fact]
    public async Task A_cancelled_check_throws_instead_of_calling_the_file_invalid()
    {
        var path = WritePng("page.png", 200, 200);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageValidator.IsValidImageAsync(path, cts.Token));
    }

    [Fact]
    public async Task Rejects_a_missing_file()
    {
        Assert.False(await ImageValidator.IsValidImageAsync(Path.Combine(dir, "absent.png")));
    }

    /// <summary>
    /// AVIF is trusted on container magic alone (not every AVIF decodes here), so the length floor
    /// still applies there — it is the only thing standing in for a decode.
    /// </summary>
    [Fact]
    public async Task Rejects_a_short_avif_header_with_nothing_behind_it()
    {
        byte[] header = [0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f'];

        Assert.False(await ImageValidator.IsValidImageAsync(Write("short.avif", header)));
    }

    [Fact]
    public async Task Accepts_an_avif_container_of_plausible_length()
    {
        byte[] header = [0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f'];
        var file = new byte[256];
        header.CopyTo(file, 0);

        Assert.True(await ImageValidator.IsValidImageAsync(Write("ok.avif", file)));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "image/png")]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }, "image/gif")]
    public void Sniffs_the_media_type_from_the_bytes(byte[] header, string expected)
    {
        Assert.Equal(expected, ImageValidator.SniffMediaType(header));
    }

    [Fact]
    public void Sniffs_webp_only_when_the_riff_carries_it()
    {
        Assert.Equal("image/webp", ImageValidator.SniffMediaType("RIFF\0\0\0\0WEBPVP8 "u8));
        Assert.Null(ImageValidator.SniffMediaType("RIFF\0\0\0\0WAVEfmt "u8));
    }

    [Fact]
    public void Sniffs_avif_from_the_ftyp_brand()
    {
        byte[] avif = [0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f'];
        byte[] mp4 = [0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m'];

        Assert.Equal("image/avif", ImageValidator.SniffMediaType(avif));
        Assert.Null(ImageValidator.SniffMediaType(mp4));
    }

    [Fact]
    public void Sniffs_avif_under_a_generic_heif_major_brand_when_it_lists_avif()
    {
        static byte[] Ftyp(string major, params string[] compatible) =>
        [
            0, 0, 0, (byte)(16 + 4 * compatible.Length), .."ftyp"u8, ..System.Text.Encoding.ASCII.GetBytes(major), 0, 0, 0, 0,
            ..compatible.SelectMany(System.Text.Encoding.ASCII.GetBytes),
        ];

        Assert.Equal("image/avif", ImageValidator.SniffMediaType(Ftyp("mif1", "mif1", "avif", "miaf")));
        Assert.Equal("image/avif", ImageValidator.SniffMediaType(Ftyp("msf1", "msf1", "avis")));
        Assert.Null(ImageValidator.SniffMediaType(Ftyp("mif1", "mif1", "heic")));
        // A brand past the box's own size belongs to whatever follows it, not to this ftyp.
        Assert.Null(ImageValidator.SniffMediaType([.. Ftyp("mif1", "mif1"), .."avif"u8]));
    }

    /// <summary>
    /// The cover proxy serves what this returns from Maki's own origin, so anything that a browser
    /// would render as a document must come back null no matter what the upstream claimed.
    /// </summary>
    [Fact]
    public void Refuses_documents_and_empty_input()
    {
        Assert.Null(ImageValidator.SniffMediaType("<!doctype html><script>"u8));
        Assert.Null(ImageValidator.SniffMediaType("<svg xmlns=\"http://www.w3.org/2000/svg\">"u8));
        Assert.Null(ImageValidator.SniffMediaType(ReadOnlySpan<byte>.Empty));
        Assert.Null(ImageValidator.SniffMediaType(new byte[] { 0xFF, 0xD8 }));
    }

    [Fact]
    public async Task Validates_many_files_and_answers_in_their_order()
    {
        var files = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            files.Add(i % 5 == 3 ? Write($"{i:00}.png", "not an image"u8.ToArray()) : WritePng($"{i:00}.png", 40 + i, 60 + i));
        }

        files.Add(Path.Combine(dir, "missing.png"));

        var results = await ImageValidator.ValidateImagesAsync(files);

        Assert.Equal(files.Count, results.Length);
        for (var i = 0; i < files.Count; i++)
        {
            var single = await ImageValidator.ValidateImageAsync(files[i]);
            Assert.Equal(single, results[i]);
        }

        Assert.Equal(new ImageHeader(40, 60, ImageFormat.Png), results[0].Header);
        Assert.False(results[3].IsValid);
        Assert.False(results[^1].IsValid);
    }

    [Fact]
    public async Task A_cancelled_batch_throws_rather_than_reading_as_invalid()
    {
        var files = Enumerable.Range(0, 8).Select(i => WritePng($"{i}.png", 10, 10)).ToList();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageValidator.ValidateImagesAsync(files, cts.Token));
    }
}

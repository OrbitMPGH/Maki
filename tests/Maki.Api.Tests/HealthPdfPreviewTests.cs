using System.Reflection;
using System.Security.Cryptography;
using Maki.Core.Reading;
namespace Maki.Api.Tests;
public sealed class HealthPdfPreviewTests {
    private static async Task<IActionResult> VerifiedPreview(string path, string? hash, PageFingerprint page) {
        var controller = new HealthController(null!, null!, null!, null!, null!, null!, Loc, null!, null!, null!) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var method = typeof(HealthController).GetMethod("VerifiedPreview", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return await (Task<IActionResult>)method.Invoke(controller, [path, hash, page, CancellationToken.None])!;
    }
    [Fact] public async Task AVerifiedPdfPagePreviewServesTheRenderedImage() {
        var path = Combine(GetTempPath(), "maki-health-pdf-" + Guid.NewGuid().ToString("N") + ".pdf");
        PdfFixture.Write(path, count: 1);
        try {
            var fileHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
            using var rendered = await PdfReader.RenderPageAsync(path, 0, PdfReader.FingerprintEdge);
            var pageHash = Convert.ToHexString(SHA256.HashData(rendered.ToArray()));
            var page = new PageFingerprint("0001.jpg", pageHash, 0, 0);
            var result = await VerifiedPreview(path, fileHash, page);
            var file = IsAssignableFrom<FileResult>(result);
            Equal("image/jpeg", file.ContentType);
        } finally { File.Delete(path); }
    }
    [Fact] public async Task APdfPagePreviewWithAMismatchedHashIsRefused() {
        var path = Combine(GetTempPath(), "maki-health-pdf-" + Guid.NewGuid().ToString("N") + ".pdf");
        PdfFixture.Write(path, count: 1);
        try { var fileHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))); var page = new PageFingerprint("0001.jpg", "not-the-real-hash", 0, 0); var result = await VerifiedPreview(path, fileHash, page); IsType<ConflictResult>(result); }
        finally { File.Delete(path); }
    }
    [Fact] public async Task APdfPagePreviewForAnUnparsablePageNameIsNotFound() {
        var path = Combine(GetTempPath(), "maki-health-pdf-" + Guid.NewGuid().ToString("N") + ".pdf");
        PdfFixture.Write(path, count: 1);
        try { var fileHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))); var page = new PageFingerprint("not-a-page-name.png", "irrelevant", 0, 0); var result = await VerifiedPreview(path, fileHash, page); NotFoundRes(result); }
        finally { File.Delete(path); }
    }
    private static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static (string Path, PageFingerprint Page) StoredCbz(byte[] page) {
        var path = Combine(GetTempPath(), "maki-health-cbz-" + Guid.NewGuid().ToString("N") + ".cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) {
            foreach (var (name, bytes) in new[] { ("001.jpg", new byte[5000]), ("002.jpg", page), ("003.jpg", new byte[5000]) }) { using var stream = zip.CreateEntry(name, CompressionLevel.NoCompression).Open(); stream.Write(bytes); }
        }
        return (path, new PageFingerprint("002.jpg", HashOf(page), 0, 0));
    }
    private static void FlipOutsideThePage(string path) {
        var written = File.GetLastWriteTimeUtc(path);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite)) { file.Position = file.Length - 400; var b = file.ReadByte(); file.Position--; file.WriteByte((byte)(b ^ 0xFF)); }
        File.SetLastWriteTimeUtc(path, written);
    }
    [Fact] public async Task ACbzIsHashedWholeOnlyOnTheFirstPreviewOfItsVersion() {
        var page = Enumerable.Range(0, 8000).Select(i => (byte)(i * 7)).ToArray();
        var (path, fingerprint) = StoredCbz(page);
        try {
            var fileHash = HashOf(await File.ReadAllBytesAsync(path));
            IsAssignableFrom<FileResult>(await VerifiedPreview(path, fileHash, fingerprint));
            FlipOutsideThePage(path);
            IsAssignableFrom<FileResult>(await VerifiedPreview(path, fileHash, fingerprint));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(3));
            var changed = IsAssignableFrom<ObjectResult>(await VerifiedPreview(path, fileHash, fingerprint));
            Equal(StatusCodes.Status409Conflict, changed.StatusCode);
        } finally { File.Delete(path); }
    }
    [Fact] public async Task ACachedArchiveHashStillChecksTheServedPage() {
        var page = Enumerable.Range(0, 8000).Select(i => (byte)(i * 3)).ToArray();
        var (path, fingerprint) = StoredCbz(page);
        try {
            var fileHash = HashOf(await File.ReadAllBytesAsync(path));
            IsAssignableFrom<FileResult>(await VerifiedPreview(path, fileHash, fingerprint));
            var written = File.GetLastWriteTimeUtc(path);
            var bytes = await File.ReadAllBytesAsync(path);
            var at = bytes.AsSpan().IndexOf(page.AsSpan(0, 64));
            bytes[at + 10] ^= 0xFF;
            await File.WriteAllBytesAsync(path, bytes);
            File.SetLastWriteTimeUtc(path, written);
            IsType<ConflictResult>(await VerifiedPreview(path, fileHash, fingerprint));
        } finally { File.Delete(path); }
    }
}

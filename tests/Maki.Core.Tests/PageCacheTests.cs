using Maki.Core.Io;
namespace Maki.Core.Tests;
public class PageCacheTests {
    [Fact] public void MissingFileIsIgnored() => PageCache.DropAfterScan(Path.Combine(Path.GetTempPath(), $"maki-absent-{Guid.NewGuid():N}.bin"));
    [Fact] public void EmptyPathIsIgnored() { PageCache.DropAfterScan(""); PageCache.DropAfterScan("   "); }
    [Fact] public void OpenFileIsNotDisturbed() {
        var path = Path.Combine(Path.GetTempPath(), $"maki-page-cache-{Guid.NewGuid():N}.bin");
        try { File.WriteAllBytes(path, new byte[4096]); using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); PageCache.DropAfterScan(path); Assert.Equal(4096, held.Length); }
        finally { File.Delete(path); }
    }
    [Fact] public async Task CopyDroppingWritten_writesEveryByte_pastADrop() {
        var path = Path.Combine(Path.GetTempPath(), $"maki-page-cache-{Guid.NewGuid():N}.bin");
        try {
            var data = new byte[300_000]; new Random(7).NextBytes(data);
            await using (var output = File.Create(path)) { await PageCache.CopyDroppingWrittenAsync(new MemoryStream(data), output, CancellationToken.None, window: 4096); }
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
        } finally { File.Delete(path); }
    }
}

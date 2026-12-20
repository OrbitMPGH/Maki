namespace Maki.Core.Tests;
public class PageCacheManifestTests : IDisposable {
    private readonly string _dir = Combine(GetTempPath(), "maki-manifest-" + Guid.NewGuid().ToString("N"));
    public void Dispose() {
        if (Directory.Exists(_dir)) { Directory.Delete(_dir, recursive: true); }
    }
    [Fact] public void Same_source_chapter_keeps_the_pages_already_fetched() { var key = PageCacheManifest.Key(1, "abc", 3); PageCacheManifest.Prepare(_dir, key); File.WriteAllText(Combine(_dir, "000.jpg"), "page"); False(PageCacheManifest.Prepare(_dir, key)); True(File.Exists(Combine(_dir, "000.jpg"))); }
    [Fact] public void Another_mapping_empties_the_directory_before_reuse() {
        PageCacheManifest.Prepare(_dir, PageCacheManifest.Key(1, "abc", 3));
        File.WriteAllText(Combine(_dir, "000.jpg"), "page from source A");
        True(PageCacheManifest.Prepare(_dir, PageCacheManifest.Key(2, "xyz", 3)));
        False(File.Exists(Combine(_dir, "000.jpg")));
        Equal(PageCacheManifest.Key(2, "xyz", 3), File.ReadAllText(Combine(_dir, PageCacheManifest.FileName)));
    }
    [Fact] public void Pages_without_a_manifest_are_not_trusted() { Directory.CreateDirectory(_dir); File.WriteAllText(Combine(_dir, "000.jpg"), "unknown provenance"); True(PageCacheManifest.Prepare(_dir, PageCacheManifest.Key(1, "abc", 3))); False(File.Exists(Combine(_dir, "000.jpg"))); }
    [Fact] public async Task A_body_that_stops_arriving_fails_instead_of_hanging() {
        var time = new FakeTimeProvider();
        var stallTimeout = Secs(60);
        using var content = new StreamContent(new StallingStream(time, chunks: 1, gap: TimeSpan.Zero, stall: stallTimeout));
        using var destination = new MemoryStream();
        await ThrowsAsync<TimeoutException>(() => PageDownloader.CopyWithStallTimeoutAsync(content, destination, "https://cdn.test/1.jpg", stallTimeout, time, default));
        Equal(4, destination.Length);
    }
    [Fact] public async Task A_slow_body_that_keeps_arriving_is_not_cut_off() {
        var time = new FakeTimeProvider();
        using var content = new StreamContent(new StallingStream(time, chunks: 6, gap: Secs(50)));
        using var destination = new MemoryStream();
        await PageDownloader.CopyWithStallTimeoutAsync(content, destination, "https://cdn.test/1.jpg", Secs(60), time, default);
        Equal(24, destination.Length);
    }
    [Fact] public async Task Caller_cancellation_is_not_reported_as_a_stall() {
        var time = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        using var content = new StreamContent(new StallingStream(time, chunks: 1, gap: TimeSpan.Zero, stall: TimeSpan.Zero, onStall: cts.Cancel));
        using var destination = new MemoryStream();
        await ThrowsAnyAsync<OperationCanceledException>(() => PageDownloader.CopyWithStallTimeoutAsync(content, destination, "https://cdn.test/1.jpg", Secs(60), time, cts.Token));
    }
    [Fact] public async Task A_slow_write_is_not_counted_as_a_stall() {
        var time = new FakeTimeProvider();
        using var content = new StreamContent(new StallingStream(time, chunks: 3, gap: TimeSpan.Zero));
        using var destination = new SlowWriteStream(time, Secs(90));
        await PageDownloader.CopyWithStallTimeoutAsync(content, destination, "https://cdn.test/1.jpg", Secs(60), time, default);
        Equal(12, destination.Length);
    }
    private sealed class SlowWriteStream(FakeTimeProvider time, TimeSpan perWrite) : MemoryStream {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { time.Advance(perWrite); return base.WriteAsync(buffer, ct); }
    }
    private sealed class StallingStream(FakeTimeProvider time, int chunks, TimeSpan gap, TimeSpan? stall = null, Action? onStall = null) : Stream {
        private int _sent;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) {
            if (_sent < chunks) {
                if (_sent > 0) { time.Advance(gap); }
                ct.ThrowIfCancellationRequested();
                _sent++;
                "page"u8.CopyTo(buffer.Span);
                return ValueTask.FromResult(4);
            }
            if (stall is { } stallFor) { onStall?.Invoke(); time.Advance(stallFor); ct.ThrowIfCancellationRequested(); throw new InvalidOperationException("The stall timer did not fire"); }
            return ValueTask.FromResult(0);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

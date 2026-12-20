namespace Maki.Metadata.Tests;
public class MangaBakaDumpServiceTests : IDisposable {
    private readonly string _workDir =
        Directory.CreateDirectory(Combine(GetTempPath(), $"maki-dump-test-{Guid.NewGuid():N}")).FullName;
    private readonly FakeAppSettings _settings = new();
    private readonly MangaBakaDumpStatus _status = new();
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_workDir, recursive: true); }
        catch (IOException) {
        }
    }
    private MangaBakaDumpService CreateService(Dictionary<string, byte[]> responses) => new(new FakeDumpHttpClientFactory(responses), new MangaBakaDumpOptions(Combine(_workDir, "mangabaka.db"), _workDir), _settings, _status, NullLogger<MangaBakaDumpService>.Instance);
    private static (byte[] Compressed, string Sha1) CompressDb(string dbPath) {
        using var output = new MemoryStream();
        using (var input = File.OpenRead(dbPath))
        using (var compressor = new CompressionStream(output)) { input.CopyTo(compressor); }
        var bytes = output.ToArray();
        return (bytes, Convert.ToHexStringLower(SHA1.HashData(bytes)));
    }
    [Fact] public async Task Refresh_skips_download_when_checksum_unchanged() {
        var dbPath = Combine(_workDir, "mangabaka.db");
        using (var installed = new DumpDbBuilder()) { installed.AddSeries(377, "ONE PIECE").BuildSearchIndex(); SqliteConnection.ClearAllPools(); File.Copy(installed.Path, dbPath); }
        var before = await File.ReadAllBytesAsync(dbPath);
        _settings.Values[SettingKeys.MangaBakaDumpSha1] = "abc123";
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = "abc123  series.sqlite.zst"u8.ToArray() });
        False(await service.RefreshAsync());
        Equal(before, await File.ReadAllBytesAsync(dbPath));
    }
    [Theory] [InlineData("garbage")]
    [InlineData("truncated")]
    [InlineData("no-search-table")]
    public async Task Refresh_replaces_a_damaged_dump_even_when_the_checksum_is_unchanged(string damage) {
        var dbPath = Combine(_workDir, "mangabaka.db");
        using (var installed = new DumpDbBuilder()) {
            installed.AddSeries(1, "Old").AddFillerSeries(2000);
            if (damage != "no-search-table") { installed.BuildSearchIndex(); }
            SqliteConnection.ClearAllPools();
            File.Copy(installed.Path, dbPath);
        }
        if (damage == "garbage") { await File.WriteAllTextAsync(dbPath, "placeholder"); }
        else if (damage == "truncated") { await using var file = new FileStream(dbPath, FileMode.Open); file.SetLength(file.Length / 2); }
        NotNull(MangaBakaDumpService.IntegrityProblem(dbPath));
        using var source = new DumpDbBuilder();
        source.AddSeries(377, "ONE PIECE").AddFillerSeries(1000);
        var (compressed, sha1) = CompressDb(source.Path);
        _settings.Values[SettingKeys.MangaBakaDumpSha1] = sha1;
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = UTF8.GetBytes($"{sha1}  series.sqlite.zst"), ["series.sqlite.zst"] = compressed });
        True(await service.RefreshAsync());
        Null(MangaBakaDumpService.IntegrityProblem(dbPath));
        False(service.Damaged);
    }
    [Fact] public async Task A_damaged_dump_whose_download_fails_stays_flagged() {
        var dbPath = Combine(_workDir, "mangabaka.db");
        await File.WriteAllTextAsync(dbPath, "placeholder");
        _settings.Values[SettingKeys.MangaBakaDumpSha1] = "abc123";
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = "abc123  series.sqlite.zst"u8.ToArray() });
        await ThrowsAsync<HttpRequestException>(() => service.RefreshAsync());
        True(service.Damaged);
        True(File.Exists(dbPath));
    }
    [Fact] public async Task Refresh_downloads_verifies_indexes_and_swaps() {
        using var source = new DumpDbBuilder();
        source.AddSeries(377, "ONE PIECE").AddFillerSeries(1000);
        var (compressed, sha1) = CompressDb(source.Path);
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = UTF8.GetBytes($"{sha1}  series.sqlite.zst"), ["series.sqlite.zst"] = compressed });
        True(await service.RefreshAsync());
        var installedPath = Combine(_workDir, "mangabaka.db");
        True(File.Exists(installedPath));
        False(File.Exists(Combine(_workDir, "mangabaka.db.partial")));
        Equal(sha1, _settings.Values[SettingKeys.MangaBakaDumpSha1]);
        NotNull(_settings.Values[SettingKeys.MangaBakaDumpRefreshedAt]);
        var store = new MangaBakaLocalStore(new MangaBakaDumpOptions(installedPath, _workDir), NullLogger<MangaBakaLocalStore>.Instance);
        Equal("377", Single(await store.SearchAsync("one piece", ContentRating.Pornographic)).ProviderId);
        var progress = _status.Snapshot();
        False(progress.Running);
        Equal("idle", progress.Phase);
        True(progress.LastInstalled);
        Null(progress.LastError);
        Equal(compressed.LongLength, progress.DownloadedBytes);
    }
    [Fact] public async Task Refresh_names_an_empty_checksum_response() {
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = "   "u8.ToArray() });
        var ex = await ThrowsAsync<InvalidOperationException>(() => service.RefreshAsync());
        Contains("checksum response", ex.Message);
    }
    [Fact] public async Task Refresh_removes_the_old_files_journal_sidecars_before_swapping() {
        var installedPath = Combine(_workDir, "mangabaka.db");
        await File.WriteAllTextAsync(installedPath, "old");
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" }) { await File.WriteAllTextAsync(installedPath + suffix, "stale"); }
        using var source = new DumpDbBuilder();
        source.AddSeries(377, "ONE PIECE").AddFillerSeries(1000);
        var (compressed, sha1) = CompressDb(source.Path);
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = UTF8.GetBytes($"{sha1}  series.sqlite.zst"), ["series.sqlite.zst"] = compressed });
        True(await service.RefreshAsync());
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" }) { False(File.Exists(installedPath + suffix), suffix); }
    }
    [Fact] public async Task Refresh_reports_an_HttpClient_timeout_as_a_failure_not_a_shutdown() {
        var service = new MangaBakaDumpService(new HangingDumpHttpClientFactory("abc123  series.sqlite.zst"), new MangaBakaDumpOptions(Combine(_workDir, "mangabaka.db"), _workDir), _settings, _status, NullLogger<MangaBakaDumpService>.Instance);
        await ThrowsAsync<TimeoutException>(() => service.RefreshAsync());
        var progress = _status.Snapshot();
        False(progress.Running);
        Contains("timed out", progress.LastError);
    }
    [Fact] public async Task Refresh_cancelled_by_its_caller_is_not_a_failure() {
        using var cts = new CancellationTokenSource();
        var service = new MangaBakaDumpService(new HangingDumpHttpClientFactory("abc123  series.sqlite.zst", Mins(5), cts.Cancel), new MangaBakaDumpOptions(Combine(_workDir, "mangabaka.db"), _workDir), _settings, _status, NullLogger<MangaBakaDumpService>.Instance);
        await ThrowsAnyAsync<OperationCanceledException>(() => service.RefreshAsync(cts.Token));
        Null(_status.Snapshot().LastError);
    }
    [Fact] public async Task Refresh_cancelled_mid_download_stops_promptly_and_removes_the_staged_file() {
        using var source = new DumpDbBuilder();
        source.AddSeries(377, "ONE PIECE").AddFillerSeries(1000);
        var (compressed, sha1) = CompressDb(source.Path);
        using var cts = new CancellationTokenSource();
        var service = new MangaBakaDumpService(new DribblingDumpHttpClientFactory($"{sha1}  series.sqlite.zst", compressed, cts.Cancel), new MangaBakaDumpOptions(Combine(_workDir, "mangabaka.db"), _workDir), _settings, _status, NullLogger<MangaBakaDumpService>.Instance);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await ThrowsAnyAsync<OperationCanceledException>(() => service.RefreshAsync(cts.Token));
        True(watch.Elapsed < Secs(3), $"took {watch.Elapsed}");
        False(File.Exists(Combine(_workDir, "mangabaka.db.partial")));
        Null(_status.Snapshot().LastError);
    }
    [Fact] public void Interruptible_stops_a_running_statement_when_cancelled() {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_workDir, "slow.db")};Pooling=False");
        conn.Open();
        using (var create = conn.CreateCommand()) { create.CommandText = "CREATE TABLE t (x INTEGER)"; create.ExecuteNonQuery(); }
        using var cts = new CancellationTokenSource(Ms(200));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        ThrowsAny<OperationCanceledException>(() => MangaBakaDumpService.Interruptible(conn, cts.Token, () => { using var tx = conn.BeginTransaction(); using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO t
                WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c LIMIT 2000000000)
                SELECT x FROM c
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }));
        True(watch.Elapsed < Secs(5), $"took {watch.Elapsed}");
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM t";
        Equal(0L, (long)count.ExecuteScalar()!);
    }
    [Fact] public async Task Refresh_removes_a_staged_file_left_by_a_killed_run() {
        var dbPath = Combine(_workDir, "mangabaka.db");
        using (var installed = new DumpDbBuilder()) { installed.AddSeries(377, "ONE PIECE").BuildSearchIndex(); SqliteConnection.ClearAllPools(); File.Copy(installed.Path, dbPath); }
        var staged = Combine(_workDir, "mangabaka.db.partial");
        await File.WriteAllTextAsync(staged, "half a dump");
        await File.WriteAllTextAsync(staged + "-journal", "journal");
        _settings.Values[SettingKeys.MangaBakaDumpSha1] = "abc123";
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = "abc123  series.sqlite.zst"u8.ToArray() });
        False(await service.RefreshAsync());
        False(File.Exists(staged));
        False(File.Exists(staged + "-journal"));
    }
    [Fact] public async Task Refresh_rejects_checksum_mismatch_and_cleans_up() {
        using var source = new DumpDbBuilder();
        source.AddFillerSeries(1000);
        var (compressed, _) = CompressDb(source.Path);
        var service = CreateService(new Dictionary<string, byte[]> { ["series.sqlite.zst.sha1"] = "0000000000000000000000000000000000000000  series.sqlite.zst"u8.ToArray(), ["series.sqlite.zst"] = compressed });
        await ThrowsAsync<InvalidOperationException>(() => service.RefreshAsync());
        False(File.Exists(Combine(_workDir, "mangabaka.db")));
        False(File.Exists(Combine(_workDir, "mangabaka.db.partial")));
        False(_settings.Values.ContainsKey(SettingKeys.MangaBakaDumpSha1));
        var progress = _status.Snapshot();
        False(progress.Running);
        False(progress.LastInstalled);
        Contains("checksum mismatch", progress.LastError);
    }
}
public class FakeDumpHttpClientFactory(Dictionary<string, byte[]> responsesByUrlSuffix) : IHttpClientFactory {
    public HttpClient CreateClient(string name) {
        return new HttpClient(new FakeHandler(responsesByUrlSuffix)) { BaseAddress = new Uri("https://fixture.test/") };
    }
    private class FakeHandler(Dictionary<string, byte[]> responses) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var url = request.RequestUri!.ToString();
            foreach (var (suffix, body) in responses) {
                if (url.EndsWith(suffix, OrdinalIgnoreCase)) {
                    return FromResult(new HttpResponseMessage(OK) { Content = new ByteArrayContent(body) });
                }
            }
            return FromResult(new HttpResponseMessage(NotFound) { Content = new StringContent($"No fixture for {url}") });
        }
    }
}
public class HangingDumpHttpClientFactory(string sha1Line, TimeSpan? timeout = null, Action? onHang = null) : IHttpClientFactory {
    public HttpClient CreateClient(string name) => new(new Handler(sha1Line, onHang)) { BaseAddress = new Uri("https://fixture.test/"), Timeout = timeout ?? Ms(200), };
    private class Handler(string sha1Line, Action? onHang) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (request.RequestUri!.ToString().EndsWith(".sha1", OrdinalIgnoreCase)) {
                return new HttpResponseMessage(OK) { Content = new StringContent(sha1Line) };
            }
            onHang?.Invoke();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }
}
public class DribblingDumpHttpClientFactory(string sha1Line, byte[] body, Action onFirstRead) : IHttpClientFactory {
    public HttpClient CreateClient(string name) => new(new Handler(sha1Line, body, onFirstRead)) { BaseAddress = new Uri("https://fixture.test/"), };
    private class Handler(string sha1Line, byte[] body, Action onFirstRead) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            HttpContent content = request.RequestUri!.ToString().EndsWith(".sha1", OrdinalIgnoreCase) ? new StringContent(sha1Line) : new StreamContent(new DribbleStream(body, onFirstRead));
            return FromResult(new HttpResponseMessage(OK) { Content = content });
        }
    }
    private class DribbleStream(byte[] body, Action onFirstRead) : Stream {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) {
            if (_position > 0) { await Task.Delay(250, ct); }
            var read = Math.Min(Math.Min(buffer.Length, 1024), body.Length - _position);
            body.AsMemory(_position, read).CopyTo(buffer);
            if (_position == 0) { onFirstRead(); }
            _position += read;
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() {
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

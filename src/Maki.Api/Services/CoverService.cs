namespace Maki.Api.Services;

public class CoverService(IHttpClientFactory httpClientFactory, AppPaths paths, IAppSettings settings, ILogger<CoverService> logger)
    : INotificationCoverStore {
    private const int PosterWidth = 400;
    private const int SmallPosterWidth = 240;
    internal const long MaxDownloadBytes = 20 * 1024 * 1024;
    internal static async Task<MemoryStream> CopyCappedAsync(Stream stream, long? contentLength, long cap, CancellationToken ct) {
        if (contentLength > cap) throw new InvalidDataException($"Cover is {contentLength} bytes, over the {cap} byte limit");
        return await PooledStreams.CopyCappedAsync(stream, cap, "cover-download", ct, expectedLength: contentLength)
            ?? throw new InvalidDataException($"Cover is over the {cap} byte limit");
    }

    public string CoverPathFor(int seriesId) => Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover.jpg");
    public string SmallCoverPathFor(int seriesId) => Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover-sm.jpg");
    public string WebpCoverPathFor(int seriesId) => Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover.webp");
    public string SmallWebpCoverPathFor(int seriesId) => Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover-sm.webp");
    public Task<string?> EnsureWebpCoverAsync(int seriesId, CancellationToken ct = default) =>
        EnsureDerivedPosterAsync(seriesId, WebpCoverPathFor(seriesId),
            bytes => ImageCodec.WebpThumbnail(bytes, PosterWidth, 82, enlarge: false), "webp cover", ct);
    public Task<string?> EnsureSmallWebpCoverAsync(int seriesId, CancellationToken ct = default) =>
        EnsureDerivedPosterAsync(seriesId, SmallWebpCoverPathFor(seriesId),
            bytes => ImageCodec.WebpThumbnail(bytes, SmallPosterWidth, 80, enlarge: false), "small webp cover", ct);
    public Task<string?> EnsureSmallCoverAsync(int seriesId, CancellationToken ct = default) =>
        EnsureDerivedPosterAsync(seriesId, SmallCoverPathFor(seriesId), SmallPoster, "small cover", ct);
    private sealed class InflightDerived {
        public readonly CancellationTokenSource Cts = new();
        public int Waiters;
        public bool Done;
        public Task<string?> Task = null!;
    }

    private readonly object _inflightLock = new();
    private readonly Dictionary<string, InflightDerived> _inflightDerived = new(StringComparer.Ordinal);
    private async Task<string?> EnsureDerivedPosterAsync(int seriesId, string target, Func<byte[], byte[]> render, string label, CancellationToken ct) {
        var cover = CoverPathFor(seriesId);
        var coverInfo = new FileInfo(cover);
        if (!coverInfo.Exists) return null;
        var targetInfo = new FileInfo(target);
        if (targetInfo.Exists && targetInfo.LastWriteTimeUtc >= coverInfo.LastWriteTimeUtc) return target;
        InflightDerived entry;
        lock (_inflightLock)
            if (_inflightDerived.TryGetValue(target, out var existing) && !existing.Done && !existing.Cts.IsCancellationRequested) {
                existing.Waiters++;
                entry = existing;
            } else {
                entry = new InflightDerived { Waiters = 1 };
                _inflightDerived[target] = entry;
                entry.Task = RenderDerivedPosterAsync(target, entry, seriesId, cover, render, label);
            }
        try { return await entry.Task.WaitAsync(ct); } finally {
            lock (_inflightLock)
                if (--entry.Waiters == 0 && !entry.Done) {
                    if (_inflightDerived.TryGetValue(target, out var current) && ReferenceEquals(current, entry))
                        _inflightDerived.Remove(target);
                    entry.Cts.Cancel();
                }
        }
    }

    private async Task<string?> RenderDerivedPosterAsync(string target, InflightDerived entry, int seriesId, string cover, Func<byte[], byte[]> render, string label) {
        try {
            var token = entry.Cts.Token;
            var coverInfo = new FileInfo(cover);
            if (!coverInfo.Exists) return null;
            var targetInfo = new FileInfo(target);
            if (targetInfo.Exists && targetInfo.LastWriteTimeUtc >= coverInfo.LastWriteTimeUtc) return target;
            var stamp = coverInfo.LastWriteTimeUtc;
            var bytes = await File.ReadAllBytesAsync(cover, token);
            var poster = await ImageWorkGate.RunAsync(() => Task.FromResult(render(bytes)), ImageWorkGate.Weigh(bytes), token);
            lock (PosterLock(seriesId))
                if (File.GetLastWriteTimeUtc(cover) == stamp) WriteAtomicFile(target, poster);
            return File.Exists(target) ? target : null;
        } catch (OperationCanceledException) { return null; } catch (Exception ex) {
            logger.LogWarning(ex, "Could not make the {Label} for series {SeriesId}", label, seriesId);
            return null;
        } finally {
            lock (_inflightLock) {
                entry.Done = true;
                if (_inflightDerived.TryGetValue(target, out var current) && ReferenceEquals(current, entry))
                    _inflightDerived.Remove(target);
            }
            entry.Cts.Dispose();
        }
    }

    private static readonly object[] PosterLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
    private static object PosterLock(int seriesId) => PosterLocks[(uint)seriesId % (uint)PosterLocks.Length];
    private static byte[] SmallPoster(byte[] source) => ImageCodec.JpegThumbnail(source, SmallPosterWidth, 85, enlarge: false);
    private static void WriteAtomicFile(string target, byte[] poster) {
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try {
            File.WriteAllBytes(temp, poster);
            File.Move(temp, target, overwrite: true);
        } catch {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal event Action<int>? CoverDeleted;
    public void DeleteCover(int seriesId) {
        var dir = Path.GetDirectoryName(CoverPathFor(seriesId))!;
        CoverVersionCache.Remove(CoverPathFor(seriesId));
        CoverDeleted?.Invoke(seriesId);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogWarning(ex, "Could not remove the cover folder {Folder} for series {SeriesId}", dir, seriesId);
        }
    }

    string? INotificationCoverStore.PosterPathFor(int seriesId) {
        var path = CoverPathFor(seriesId);
        return File.Exists(path) ? path : null;
    }

    private static bool SameBytes(string a, string b) {
        var first = new FileInfo(a);
        var second = new FileInfo(b);
        return second.Exists && first.Length == second.Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    public async Task<string?> DownloadCoverAsync(int seriesId, string coverUrl, CancellationToken ct = default) {
        try {
            var client = httpClientFactory.CreateClient("covers");
            using var response = await client.GetAsync(coverUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffered = await CopyCappedAsync(stream, response.Content.Headers.ContentLength, MaxDownloadBytes, ct);
            return await ImageWorkGate.RunAsync(() => Task.FromResult(SavePoster(seriesId, buffered)), ImageWorkGate.Weigh(buffered), ct);
        } catch (Exception ex) {
            logger.LogWarning(ex, "Failed to download cover for series {SeriesId} from {Url}", seriesId, coverUrl);
            return null;
        }
    }

    public Task<string> StoreUploadedCoverAsync(int seriesId, MemoryStream content, CancellationToken ct = default) =>
        ImageWorkGate.RunAsync(() => Task.FromResult(SavePoster(seriesId, content)), ct);
    private string SavePoster(int seriesId, Stream source) {
        var posters = ImageCodec.RenderPosters(
            source, PosterWidth, jpegQuality: 90, webpQuality: 82, SmallPosterWidth, smallJpegQuality: 85, smallWebpQuality: 80,
            ex => logger.LogWarning(ex, "Could not make derived covers for series {SeriesId}", seriesId));
        var poster = posters.Jpeg;
        var small = posters.SmallJpeg;
        var posterWebp = posters.Webp;
        var smallWebp = posters.SmallWebp;
        var target = CoverPathFor(seriesId);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        lock (PosterLock(seriesId)) {
            try {
                File.WriteAllBytes(temp, poster);
                if (SameBytes(temp, target)) {
                    // Keeps the write time, which is what the cover URL's cache-buster follows.
                    File.Delete(temp);
                } else {
                    File.Move(temp, target, overwrite: true);
                    CoverVersionCache.Set(target, File.GetLastWriteTimeUtc(target).Ticks);
                }
            } catch {
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            TryWriteDerived(seriesId, SmallCoverPathFor(seriesId), small, "small cover");
            TryWriteDerived(seriesId, WebpCoverPathFor(seriesId), posterWebp, "webp cover");
            TryWriteDerived(seriesId, SmallWebpCoverPathFor(seriesId), smallWebp, "small webp cover");
        }
        return target;
    }

    private void TryWriteDerived(int seriesId, string path, byte[]? bytes, string label) {
        if (bytes is null) return;
        try { WriteAtomicFile(path, bytes); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogWarning(ex, "Could not write the {Label} for series {SeriesId}", label, seriesId);
        }
    }

    public Task WriteLibraryCoverAsync(Series series, CancellationToken ct = default) =>
        series.RootFolder is null
            ? Task.CompletedTask
            : WriteLibraryCoverAsync(series.Id, Path.Combine(series.RootFolder.Path, series.FolderName), ct);
    private string LibraryCoverRecordFor(int seriesId) =>
        Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "library-cover.sha256");
    private static bool WrittenByMaki(string cover, string record) =>
        File.Exists(record) && File.ReadAllText(record).Trim() == Sha256Of(cover);
    public bool IsMakiLibraryCover(int seriesId, string cover) {
        try {
            return File.Exists(cover)
                   && (WrittenByMaki(cover, LibraryCoverRecordFor(seriesId)) || SameBytes(cover, CoverPathFor(seriesId)));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public string? LibraryCoverHash(int seriesId) {
        var record = LibraryCoverRecordFor(seriesId);
        try { return File.Exists(record) ? File.ReadAllText(record).Trim() : null; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string Sha256Of(string path) {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public async Task WriteLibraryCoverAsync(int seriesId, string seriesFolder, CancellationToken ct = default) {
        if (await settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder, ct) != "true") return;
        var source = CoverPathFor(seriesId);
        if (!File.Exists(source)) return;
        try {
            var target = Path.Combine(seriesFolder, "cover.jpg");
            var record = LibraryCoverRecordFor(seriesId);
            if (File.Exists(target) && !SameBytes(source, target) && !WrittenByMaki(target, record)) return;
            Directory.CreateDirectory(seriesFolder);
            File.Copy(source, target, overwrite: true);
            File.WriteAllText(record, Sha256Of(target));
        } catch (Exception ex) {
            logger.LogWarning(ex, "Failed to write library cover for series {SeriesId} to {Folder}", seriesId, seriesFolder);
        }
    }
}

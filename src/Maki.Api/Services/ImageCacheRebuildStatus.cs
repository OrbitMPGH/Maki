namespace Maki.Api.Services;

public record ImageCacheUsage(int CoverFiles, long CoverBytes, int ThumbnailFiles, long ThumbnailBytes, int SeriesTotal, int CoversMissing);

public record ImageCacheRebuildSnapshot(
    bool Running, string Phase, bool Force, int Processed, int Total, int Downloaded, int Failed, int Skipped,
    int ThumbnailsCleared, DateTime? StartedAt, DateTime? FinishedAt, string? LastError);

public class ImageCacheRebuildStatus {
    readonly object _gate = new();
    bool _running;
    string _phase = "idle";
    bool _force;
    int _processed;
    int _total;
    int _downloaded;
    int _failed;
    int _skipped;
    int _thumbnailsCleared;
    DateTime? _startedAt;
    DateTime? _finishedAt;
    string? _lastError;
    public bool Running {
        get {
            lock (_gate) return _running;
        }
    }

    public bool TryBegin(bool force) {
        lock (_gate) {
            if (_running) return false;
            _running = true;
            _phase = "clearing";
            _force = force;
            _processed = 0;
            _total = 0;
            _downloaded = 0;
            _failed = 0;
            _skipped = 0;
            _thumbnailsCleared = 0;
            _startedAt = UtcNow;
            _finishedAt = null;
            _lastError = null;
            return true;
        }
    }

    public void SetPhase(string phase) {
        lock (_gate) _phase = phase;
    }

    public void SetTotal(int total) {
        lock (_gate) _total = total;
    }

    public void ReportThumbnailsCleared(int count) {
        lock (_gate) _thumbnailsCleared = count;
    }

    public void ReportCover(bool downloaded, bool failed, bool skipped) {
        lock (_gate) {
            _processed++;
            if (downloaded) _downloaded++;
            if (failed) _failed++;
            if (skipped) _skipped++;
        }
    }

    public void End(string? error) {
        lock (_gate) {
            _running = false;
            _phase = "idle";
            _finishedAt = UtcNow;
            _lastError = error;
        }
    }

    static readonly TimeSpan UsageTtl = Secs(30);
    ImageCacheUsage? _usage;
    DateTime _usageAt;
    public ImageCacheUsage? CachedUsage() {
        lock (_gate) return _usage is not null && UtcNow - _usageAt < UsageTtl ? _usage : null;
    }

    public void CacheUsage(ImageCacheUsage usage) {
        lock (_gate) {
            _usage = usage;
            _usageAt = UtcNow;
        }
    }

    public void InvalidateUsage() {
        lock (_gate) _usage = null;
    }

    public ImageCacheRebuildSnapshot Snapshot() {
        lock (_gate)
            return new ImageCacheRebuildSnapshot(
                _running, _phase, _force, _processed, _total, _downloaded, _failed, _skipped,
                _thumbnailsCleared, _startedAt, _finishedAt, _lastError);
    }
}

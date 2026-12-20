namespace Maki.Api.Services;

public record ImageCacheUsage(int CoverFiles, long CoverBytes, int ThumbnailFiles, long ThumbnailBytes, int SeriesTotal, int CoversMissing);

public record ImageCacheRebuildSnapshot(
    bool Running, string Phase, bool Force, int Processed, int Total, int Downloaded, int Failed, int Skipped,
    int ThumbnailsCleared, DateTime? StartedAt, DateTime? FinishedAt, string? LastError);

public class ImageCacheRebuildStatus {
    private readonly object _gate = new();
    private bool _running;
    private string _phase = "idle";
    private bool _force;
    private int _processed;
    private int _total;
    private int _downloaded;
    private int _failed;
    private int _skipped;
    private int _thumbnailsCleared;
    private DateTime? _startedAt;
    private DateTime? _finishedAt;
    private string? _lastError;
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
            _startedAt = DateTime.UtcNow;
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
            _finishedAt = DateTime.UtcNow;
            _lastError = error;
        }
    }

    private static readonly TimeSpan UsageTtl = TimeSpan.FromSeconds(30);
    private ImageCacheUsage? _usage;
    private DateTime _usageAt;
    public ImageCacheUsage? CachedUsage() {
        lock (_gate) return _usage is not null && DateTime.UtcNow - _usageAt < UsageTtl ? _usage : null;
    }

    public void CacheUsage(ImageCacheUsage usage) {
        lock (_gate) {
            _usage = usage;
            _usageAt = DateTime.UtcNow;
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

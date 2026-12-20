namespace Maki.Metadata.MangaBaka;

public record MangaBakaDumpProgress(
    bool Running, string Phase, long DownloadedBytes, long? TotalBytes, double? IndexProgress, long? BytesPerSecond,
    int? EstimatedSecondsRemaining, DateTime? StartedAt, DateTime? FinishedAt, bool LastInstalled, string? LastError);

public class MangaBakaDumpStatus(Func<DateTime>? clock = null) {
    const double RateSmoothing = 0.3;
    const double MinIndexedForEstimate = 0.03;
    const double MinIndexSecondsForEstimate = 3;
    readonly Func<DateTime> _clock = clock ?? (() => UtcNow);
    readonly object _gate = new();
    bool _running;
    string _phase = "idle";
    long _downloaded;
    long? _total;
    double _bytesPerSecond;
    DateTime? _lastReportAt;
    long _lastReportBytes;
    double _indexed;
    DateTime? _indexStartedAt;
    DateTime? _startedAt;
    DateTime? _finishedAt;
    bool _lastInstalled;
    string? _lastError;
    string? _damage;
    public bool Running {
        get {
            lock (_gate) return _running;
        }
    }

    public void Begin() {
        lock (_gate) {
            _running = true;
            _phase = "checking";
            _downloaded = 0;
            _total = null;
            _bytesPerSecond = 0;
            _lastReportAt = null;
            _lastReportBytes = 0;
            _indexed = 0;
            _indexStartedAt = null;
            _startedAt = _clock();
            _finishedAt = null;
            _lastError = null;
        }
    }

    public void SetPhase(string phase) {
        lock (_gate) _phase = phase;
    }

    public void BeginDownload(long? totalBytes) {
        lock (_gate) {
            _phase = "downloading";
            _total = totalBytes;
            _downloaded = 0;
            _bytesPerSecond = 0;
            _lastReportAt = _clock();
            _lastReportBytes = 0;
        }
    }

    public void BeginIndexing() {
        lock (_gate) {
            _phase = "indexing";
            _indexed = 0;
            _indexStartedAt = _clock();
        }
    }

    public void ReportIndexed(double fraction) {
        lock (_gate) _indexed = Max(_indexed, Clamp(fraction, 0, 1));
    }

    public void ReportDownloaded(long downloadedBytes) {
        lock (_gate) {
            var now = _clock();
            if (_lastReportAt is { } previous) {
                var elapsed = (now - previous).TotalSeconds;
                var bytes = downloadedBytes - _lastReportBytes;

                if (elapsed < 0.5) {
                    _downloaded = downloadedBytes;
                    return;
                }
                if (bytes > 0) {
                    var rate = bytes / elapsed;
                    _bytesPerSecond = _bytesPerSecond > 0 ? (RateSmoothing * rate) + ((1 - RateSmoothing) * _bytesPerSecond) : rate;
                }
            }
            _lastReportAt = now;
            _lastReportBytes = downloadedBytes;
            _downloaded = downloadedBytes;
        }
    }

    public void End(bool installed, string? error) {
        lock (_gate) {
            _running = false;
            _phase = "idle";
            _finishedAt = _clock();
            _lastInstalled = installed;
            _lastError = error;
        }
    }

    public string? Damage {
        get {
            lock (_gate) return _damage;
        }
        set {
            lock (_gate) _damage = value;
        }
    }

    public MangaBakaDumpProgress Snapshot() {
        lock (_gate)
            return new MangaBakaDumpProgress(
                _running, _phase, _downloaded, _total, _phase == "indexing" ? _indexed : null,
                _bytesPerSecond > 0 ? (long)_bytesPerSecond : null, EstimateSecondsRemaining(), _startedAt, _finishedAt,
                _lastInstalled, _lastError);
    }

    int? EstimateSecondsRemaining() {
        if (!_running) return null;
        double seconds;
        if (_phase == "indexing" && _indexStartedAt is { } indexStarted) {
            var elapsed = (_clock() - indexStarted).TotalSeconds;
            if (_indexed < MinIndexedForEstimate || elapsed < MinIndexSecondsForEstimate) return null;
            seconds = elapsed * (1 - _indexed) / _indexed;
        } else if (_phase == "downloading" && _total is { } total && _bytesPerSecond > 0) {
            var remaining = total - _downloaded;
            if (remaining <= 0) return 0;
            seconds = remaining / _bytesPerSecond;
        } else return null;
        return (int)Max(0, Min(seconds, Days(1).TotalSeconds));
    }
}

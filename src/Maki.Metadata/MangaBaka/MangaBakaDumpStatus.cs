namespace Maki.Metadata.MangaBaka;

public record MangaBakaDumpProgress(
    bool Running,
    string Phase,
    long DownloadedBytes,
    long? TotalBytes,
    double? IndexProgress,
    long? BytesPerSecond,
    int? EstimatedSecondsRemaining,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    bool LastInstalled,
    string? LastError);

public class MangaBakaDumpStatus(Func<DateTime>? clock = null)
{
    private const double RateSmoothing = 0.3;
    private const double MinIndexedForEstimate = 0.03;
    private const double MinIndexSecondsForEstimate = 3;
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly object _gate = new();
    private bool _running;
    private string _phase = "idle";
    private long _downloaded;
    private long? _total;
    private double _bytesPerSecond;
    private DateTime? _lastReportAt;
    private long _lastReportBytes;
    private double _indexed;
    private DateTime? _indexStartedAt;
    private DateTime? _startedAt;
    private DateTime? _finishedAt;
    private bool _lastInstalled;
    private string? _lastError;
    private string? _damage;

    public bool Running
    {
        get
        {
            lock (_gate) return _running;
        }
    }

    public void Begin()
    {
        lock (_gate)
        {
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

    public void SetPhase(string phase)
    {
        lock (_gate) _phase = phase;
    }

    public void BeginDownload(long? totalBytes)
    {
        lock (_gate)
        {
            _phase = "downloading";
            _total = totalBytes;
            _downloaded = 0;
            _bytesPerSecond = 0;
            _lastReportAt = _clock();
            _lastReportBytes = 0;
        }
    }

    public void BeginIndexing()
    {
        lock (_gate)
        {
            _phase = "indexing";
            _indexed = 0;
            _indexStartedAt = _clock();
        }
    }

    public void ReportIndexed(double fraction)
    {
        lock (_gate) _indexed = Math.Max(_indexed, Math.Clamp(fraction, 0, 1));
    }

    public void ReportDownloaded(long downloadedBytes)
    {
        lock (_gate)
        {
            var now = _clock();
            if (_lastReportAt is { } previous)
            {
                var elapsed = (now - previous).TotalSeconds;
                var bytes = downloadedBytes - _lastReportBytes;

                // Throttled so a per-read update doesn't measure a rate over a microsecond.
                if (elapsed < 0.5)
                {
                    _downloaded = downloadedBytes;
                    return;
                }

                if (bytes > 0)
                {
                    var rate = bytes / elapsed;
                    _bytesPerSecond = _bytesPerSecond > 0
                        ? (RateSmoothing * rate) + ((1 - RateSmoothing) * _bytesPerSecond)
                        : rate;
                }
            }

            _lastReportAt = now;
            _lastReportBytes = downloadedBytes;
            _downloaded = downloadedBytes;
        }
    }

    public void End(bool installed, string? error)
    {
        lock (_gate)
        {
            _running = false;
            _phase = "idle";
            _finishedAt = _clock();
            _lastInstalled = installed;
            _lastError = error;
        }
    }

    public string? Damage
    {
        get
        {
            lock (_gate) return _damage;
        }
        set
        {
            lock (_gate) _damage = value;
        }
    }

    public MangaBakaDumpProgress Snapshot()
    {
        lock (_gate)
        {
            return new MangaBakaDumpProgress(
                _running, _phase, _downloaded, _total,
                _phase == "indexing" ? _indexed : null,
                _bytesPerSecond > 0 ? (long)_bytesPerSecond : null,
                EstimateSecondsRemaining(),
                _startedAt, _finishedAt, _lastInstalled, _lastError);
        }
    }

    private int? EstimateSecondsRemaining()
    {
        if (!_running) return null;
        double seconds;
        if (_phase == "indexing" && _indexStartedAt is { } indexStarted)
        {
            var elapsed = (_clock() - indexStarted).TotalSeconds;
            if (_indexed < MinIndexedForEstimate || elapsed < MinIndexSecondsForEstimate) return null;
            seconds = elapsed * (1 - _indexed) / _indexed;
        }
        else if (_phase == "downloading" && _total is { } total && _bytesPerSecond > 0)
        {
            var remaining = total - _downloaded;
            if (remaining <= 0) return 0;
            seconds = remaining / _bytesPerSecond;
        }
        else return null;

        return (int)Math.Max(0, Math.Min(seconds, TimeSpan.FromDays(1).TotalSeconds));
    }
}

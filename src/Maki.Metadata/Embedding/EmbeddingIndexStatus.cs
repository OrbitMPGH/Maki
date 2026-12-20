namespace Maki.Metadata.Embedding;

public record EmbeddingIndexSnapshot(
    bool Running, string Phase, int Embedded, int Scanned, int? RecommendableTotal, DateTime? StartedAt, DateTime? FinishedAt,
    int LastEmbedded, int LastSkipped, string? LastError, int? EstimatedSecondsRemaining);

public class EmbeddingIndexStatus(Func<DateTime>? clock = null) {
    const double RateSmoothing = 0.3;
    readonly Func<DateTime> _clock = clock ?? (() => UtcNow);
    readonly object _gate = new();
    double _rowsPerSecond;
    DateTime? _lastReportAt;
    int _lastReportScanned;
    bool _running;
    string _phase = "idle";
    int _embedded;
    int _scanned;
    int? _total;
    DateTime? _startedAt;
    DateTime? _finishedAt;
    int _lastEmbedded;
    int _lastSkipped;
    string? _lastError;
    public bool Running {
        get {
            lock (_gate) return _running;
        }
    }

    public void Begin() {
        lock (_gate) {
            _running = true;
            _phase = "preparing";
            _embedded = 0;
            _scanned = 0;
            _startedAt = _clock();
            _finishedAt = null;
            _lastError = null;
            _rowsPerSecond = 0;
            _lastReportAt = null;
            _lastReportScanned = 0;
        }
    }

    public void SetPhase(string phase) {
        lock (_gate) _phase = phase;
    }

    public void SetTotal(int total) {
        lock (_gate) _total = total;
    }

    public void Report(int scanned, int embedded) {
        lock (_gate) {
            var now = _clock();
            if (_lastReportAt is { } previous) {
                var elapsed = (now - previous).TotalSeconds;
                var rows = scanned - _lastReportScanned;
                if (elapsed > 0 && rows > 0) {
                    var rate = rows / elapsed;
                    _rowsPerSecond = _rowsPerSecond > 0 ? (RateSmoothing * rate) + ((1 - RateSmoothing) * _rowsPerSecond) : rate;
                }
            }
            _lastReportAt = now;
            _lastReportScanned = scanned;
            _scanned = scanned;
            _embedded = embedded;
        }
    }

    public void End(int embedded, int skipped, string? error) {
        lock (_gate) {
            _running = false;
            _phase = "idle";
            _embedded = embedded;
            _lastEmbedded = embedded;
            _lastSkipped = skipped;
            _finishedAt = _clock();
            _lastError = error;
        }
    }

    public EmbeddingIndexSnapshot Snapshot() {
        lock (_gate)
            return new EmbeddingIndexSnapshot(
                _running, _phase, _embedded, _scanned, _total, _startedAt, _finishedAt, _lastEmbedded, _lastSkipped, _lastError,
                EstimateSecondsRemaining());
    }

    int? EstimateSecondsRemaining() {
        if (!_running || _phase != "indexing" || _total is not { } total || _rowsPerSecond <= 0) return null;
        var remaining = total - _scanned;
        if (remaining <= 0) return 0;

        var sinceLastReport = _lastReportAt is { } last ? (_clock() - last).TotalSeconds : 0;
        var seconds = (remaining / _rowsPerSecond) - sinceLastReport;
        return (int)Max(0, Min(seconds, Days(1).TotalSeconds));
    }
}

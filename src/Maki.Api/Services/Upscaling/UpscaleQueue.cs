namespace Maki.Api.Services.Upscaling;

public readonly record struct UpscaleWorkKey(int ChapterFileId, string ArchiveVersion, int AbsIndex, string Model, string Marks = "") {
    public static UpscaleWorkKey Of(ReaderService.PageSlice slice, int page, string model, string? marks) =>
        new(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage + page, model, marks ?? string.Empty);
}

public readonly record struct UpscaleTarget(int ChapterId, int Page);
public readonly record struct UpscaleReader(int UserId, string? Session = null);
public sealed record UpscaleRequestItem(UpscaleWorkKey Key, UpscaleTarget Target, ReaderService.PageSlice Slice);
public sealed record UpscaleNext(UpscaleWorkKey Key, ReaderService.PageSlice Slice);

public enum UpscaleJobState { Queued, Working }
public sealed record UpscaleQueueSnapshot(
    int Pending, int Working, IReadOnlyDictionary<UpscaleWorkKey, UpscaleJobState> States, int Background = 0,
    int BackgroundWorking = 0);

public sealed class UpscaleJob(UpscaleWorkKey key, ReaderService.PageSlice slice) {
    public UpscaleWorkKey Key { get; } = key;
    public ReaderService.PageSlice Slice { get; } = slice;
    private readonly CancellationTokenSource _abandon = new();
    private readonly CancellationTokenSource _widen = new();
    internal Dictionary<UpscaleReader, UpscaleTarget> Waiters { get; } = [];
    internal bool Working { get; set; }
    internal bool Background { get; set; }
    internal IReadOnlySet<int> Owners { get; set; } = NoOwners;
    internal static readonly IReadOnlySet<int> NoOwners = new HashSet<int>();
    public CancellationToken Abandoned => _abandon.Token;
    internal void Abandon() => _abandon.Cancel();
    public CancellationToken Widen => _widen.Token;
    internal void WidenNow() => _widen.Cancel();
}

public sealed class UpscaleQueue(TimeProvider? time = null) {
    public static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(2);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly record struct Touch(DateTimeOffset At, long First);
    private sealed class Lane(List<UpscaleWorkKey> keys, int window) {
        public List<UpscaleWorkKey> Keys { get; } = keys;
        public int Window { get; private set; } = window;
        public UpscaleWorkKey PopFront() {
            var key = Keys[0];
            Keys.RemoveAt(0);
            Window = Math.Max(0, Window - 1);
            return key;
        }
        public void Remove(UpscaleWorkKey key) {
            var at = Keys.IndexOf(key);
            if (at < 0) return;
            Keys.RemoveAt(at);
            if (at < Window) Window--;
        }
    }

    public const int MaxPendingPerUser = 32;
    public const int MaxChapterPages = 1000;
    public const int MaxSessionsPerUser = 4;
    private const int MemoCapacity = 1024;
    private static readonly TimeSpan MemoLifetime = TimeSpan.FromMinutes(10);
    private readonly Lock _gate = new();
    private readonly Dictionary<UpscaleWorkKey, UpscaleJob> _jobs = [];
    private readonly Dictionary<UpscaleReader, Lane> _lanes = [];
    private readonly Dictionary<UpscaleReader, Touch> _touched = [];
    private long _touchSeq;
    private readonly Dictionary<int, UpscaleReader> _lastServed = [];
    private readonly Dictionary<int, string> _sharedBy = [];
    private readonly Queue<int> _turns = new();
    private readonly HashSet<int> _inTurns = [];
    private readonly Dictionary<UpscaleWorkKey, (UpscaleOutcome Outcome, DateTime At, long Seq)> _memo = [];
    private readonly Queue<(UpscaleWorkKey Key, long Seq)> _memoOrder = new();
    private long _memoSeq;
    private readonly SemaphoreSlim _signal = new(0);
    private List<(UpscaleWorkKey Key, ReaderService.PageSlice Slice, IReadOnlySet<int> Owners)> _background = [];
    // Whether a reader tab, and a user's last request, said its browser decodes JPEG XL. Absent is unknown.
    private readonly Dictionary<UpscaleReader, bool> _decodes = [];
    private readonly Dictionary<int, bool> _userDecodes = [];
    public IReadOnlyList<UpscaleJobState> Replace(
        int userId, int chapterId, string model, IReadOnlyList<UpscaleRequestItem> items, int cap = MaxPendingPerUser,
        IReadOnlySet<UpscaleWorkKey>? notWanted = null, string? session = null, int? window = null, bool visible = true,
        bool? jpegXl = null) {
        notWanted ??= new HashSet<UpscaleWorkKey>();
        var taken = items.Take(cap).ToList();
        var states = new UpscaleJobState[taken.Count];
        var added = false;
        var widen = new List<UpscaleJob>();
        lock (_gate) {
            var reader = ReaderFor(userId, session);
            var first = _touched.TryGetValue(reader, out var was) ? was.First : ++_touchSeq;
            if (visible) _touched[reader] = new Touch(_time.GetUtcNow(), first);
            else if (!_touched.ContainsKey(reader)) _touched[reader] = new Touch(DateTimeOffset.MinValue, first);
            if (session is null) _sharedBy.Remove(userId);
            else if (reader.Session is null) _sharedBy[userId] = session;
            if (jpegXl is { } decodes) _userDecodes[userId] = decodes;
            // A tab folded into the shared lane says nothing for the others in it.
            if (reader.Session == session)
                if (jpegXl is { } own) _decodes[reader] = own;
                else _decodes.Remove(reader);
            var old = _lanes.TryGetValue(reader, out var lane) ? lane.Keys : [];
            var windowAdded = 0;
            var requested = taken.Select(i => i.Key).ToHashSet();
            var floor = taken.Where(i => i.Target.ChapterId == chapterId).Select(i => i.Target.Page).DefaultIfEmpty(int.MinValue)
                .Min();
            var next = new List<UpscaleWorkKey>();
            var inNext = new HashSet<UpscaleWorkKey>();
            for (var i = 0; i < taken.Count; i++) {
                var item = taken[i];
                if (!_jobs.TryGetValue(item.Key, out var job) || job.Abandoned.IsCancellationRequested) {
                    job = new UpscaleJob(item.Key, item.Slice);
                    _jobs[item.Key] = job;
                    added = true;
                }
                job.Waiters[reader] = item.Target;
                if (job.Working) {
                    if (job.Background) widen.Add(job);
                    states[i] = UpscaleJobState.Working;
                    continue;
                }
                states[i] = UpscaleJobState.Queued;
                if (inNext.Add(item.Key)) {
                    next.Add(item.Key);
                    added = true;
                    if (i < window) windowAdded++;
                }
            }
            foreach (var key in old) {
                if (requested.Contains(key) || !_jobs.TryGetValue(key, out var job)) continue;
                var sameChapter = job.Waiters.TryGetValue(reader, out var target) && target.ChapterId == chapterId && key.Model == model;
                if (sameChapter && target.Page >= floor && !job.Working && next.Count < cap && !notWanted.Contains(key)) {
                    if (inNext.Add(key)) next.Add(key);
                } else Leave(job, reader);
            }
            foreach (var job in _jobs.Values)
                if (job.Working && !requested.Contains(job.Key) && job.Waiters.TryGetValue(reader, out var target)
                    && (target.ChapterId != chapterId || job.Key.Model != model || target.Page < floor || notWanted.Contains(job.Key))) {
                    job.Waiters.Remove(reader);
                    if (job.Waiters.Count == 0 && !job.Background) job.Abandon();
                }
            if (next.Count > 0)
                foreach (var job in _jobs.Values.Where(j => j is { Working: true, Background: true, Waiters.Count: 0 }))
                    job.Abandon();
            if (next.Count == 0) _lanes.Remove(reader);
            else {
                _lanes[reader] = new Lane(next, window is null ? next.Count : windowAdded);
                if (_inTurns.Add(userId)) _turns.Enqueue(userId);
            }
        }
        // Outside the lock: widening starts the page's remaining tile workers from the callback.
        foreach (var job in widen) job.WidenNow();
        if (added) Wake();
        return states;
    }

    public void Cancel(int userId, string? session = null) {
        var reader = new UpscaleReader(userId, session);
        lock (_gate) {
            if (session is not null && !_touched.ContainsKey(reader)) {
                if (!_sharedBy.TryGetValue(userId, out var by) || by != session) return;
                reader = new UpscaleReader(userId, null);
            }
            if (reader.Session is null) _sharedBy.Remove(userId);
            _touched.Remove(reader);
            _decodes.Remove(reader);
            if (_lanes.Remove(reader, out var lane))
                foreach (var key in lane.Keys)
                    if (_jobs.TryGetValue(key, out var job)) Leave(job, reader);
            foreach (var job in _jobs.Values.Where(j => j.Working && j.Waiters.ContainsKey(reader)).ToList()) {
                job.Waiters.Remove(reader);
                if (job.Waiters.Count == 0 && !job.Background) job.Abandon();
            }
        }
    }

    private UpscaleReader ReaderFor(int userId, string? session) {
        var reader = new UpscaleReader(userId, session);
        if (session is null || _touched.ContainsKey(reader)) return reader;
        var mine = _touched.Keys.Where(r => r.UserId == userId && r.Session is not null).ToList();
        if (mine.Count < MaxSessionsPerUser) return reader;
        foreach (var idle in mine.Where(r => !_lanes.ContainsKey(r) && !_jobs.Values.Any(j => j.Waiters.ContainsKey(r)))) {
            _touched.Remove(idle);
            _decodes.Remove(idle);
        }
        return mine.Count(_touched.ContainsKey) < MaxSessionsPerUser ? reader : new UpscaleReader(userId, null);
    }

    public void SetBackground(
        IReadOnlyList<(UpscaleWorkKey Key, ReaderService.PageSlice Slice)> items,
        IReadOnlyDictionary<UpscaleWorkKey, IReadOnlySet<int>>? owners = null) {
        var seen = new HashSet<UpscaleWorkKey>();
        var list = items.Where(i => seen.Add(i.Key))
            .Select(i => (i.Key, i.Slice, owners?.GetValueOrDefault(i.Key) ?? UpscaleJob.NoOwners))
            .ToList();
        lock (_gate) _background = list;
        if (list.Count > 0) Wake();
    }

    public bool HasForegroundWork {
        get {
            lock (_gate) return _lanes.Count > 0 || _jobs.Values.Any(j => j.Working && j.Waiters.Count > 0);
        }
    }

    public bool IsWorking {
        get {
            lock (_gate) return _jobs.Values.Any(j => j.Working);
        }
    }

    public bool HasBackground {
        get {
            lock (_gate) return _background.Count > 0;
        }
    }

    public UpscaleJob? TryDequeue(bool allowBackground = true) {
        lock (_gate) return Next(allowBackground, take: true)?.Job;
    }

    public UpscaleNext? PeekNext(bool allowBackground) {
        lock (_gate) return Next(allowBackground, take: false) is { } next ? new UpscaleNext(next.Key, next.Slice) : null;
    }

    private (UpscaleJob? Job, UpscaleWorkKey Key, ReaderService.PageSlice Slice)? Next(bool allowBackground, bool take) {
        var now = _time.GetUtcNow();
        while (_turns.Count > 0) {
            var user = _turns.Peek();
            UpscaleJob? picked = null;
            while (picked is null && NextReader(user, now) is { } reader) {
                var lane = _lanes[reader];
                var key = lane.Keys[0];
                var usable = _jobs.TryGetValue(key, out var job) && !job.Working && job.Waiters.Count > 0;
                if (usable && !take) return (null, key, job!.Slice);
                lane.PopFront();
                if (lane.Keys.Count == 0) _lanes.Remove(reader);
                if (!usable) {
                    if (job is { Working: false, Waiters.Count: 0, Background: false }) _jobs.Remove(key);
                    continue;
                }
                picked = job;
                _lastServed[user] = reader;
            }
            _turns.Dequeue();
            _inTurns.Remove(user);
            if (picked is null) continue;
            picked.Working = true;
            foreach (var other in picked.Waiters.Keys)
                if (_lanes.TryGetValue(other, out var otherLane)) {
                    otherLane.Remove(picked.Key);
                    if (otherLane.Keys.Count == 0) _lanes.Remove(other);
                }
            if (_lanes.Keys.Any(r => r.UserId == user) && _inTurns.Add(user)) _turns.Enqueue(user);
            return (picked, picked.Key, picked.Slice);
        }
        return allowBackground ? NextBackground(take) : null;
    }

    private (UpscaleJob? Job, UpscaleWorkKey Key, ReaderService.PageSlice Slice)? NextBackground(bool take) {
        var now = DateTime.UtcNow;
        while (_background.Count > 0) {
            var (key, slice, owners) = _background[0];
            if (_memo.TryGetValue(key, out var memo) && now - memo.At <= MemoLifetime
                || _jobs.TryGetValue(key, out var running) && (running.Working || running.Abandoned.IsCancellationRequested)) {
                _background.RemoveAt(0);
                continue;
            }
            if (!take) return (null, key, slice);
            _background.RemoveAt(0);
            if (!_jobs.TryGetValue(key, out var job)) {
                job = new UpscaleJob(key, slice);
                _jobs[key] = job;
            }
            job.Background = true;
            job.Owners = owners;
            job.Working = true;
            foreach (var other in job.Waiters.Keys)
                if (_lanes.TryGetValue(other, out var otherLane)) {
                    otherLane.Remove(key);
                    if (otherLane.Keys.Count == 0) _lanes.Remove(other);
                }
            return (job, key, slice);
        }
        return null;
    }

    private UpscaleReader? NextReader(int user, DateTimeOffset now) {
        var lanes = _lanes.Where(l => l.Key.UserId == user)
            .Select(l => (Reader: l.Key, l.Value.Window, Touch: _touched.GetValueOrDefault(l.Key)))
            .ToList();
        if (lanes.Count == 0) return null;
        var active = lanes.Where(l => now - l.Touch.At <= ActiveWindow).OrderBy(l => l.Touch.First).ToList();
        if (active.Count == 0)
            return lanes.OrderByDescending(l => l.Touch.At).ThenByDescending(l => l.Touch.First).First().Reader;
        var pool = active.Any(l => l.Window > 0) ? active.Where(l => l.Window > 0).ToList() : active;
        var last = _lastServed.TryGetValue(user, out var served) ? _touched.GetValueOrDefault(served).First : long.MinValue;
        var after = pool.FindIndex(l => l.Touch.First > last);
        return pool[after < 0 ? 0 : after].Reader;
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
    public void Wake() {
        lock (_signal)
            if (_signal.CurrentCount == 0) _signal.Release();
    }

    public bool DecodesJpegXl(UpscaleJob job) {
        lock (_gate) {
            if (job.Waiters.Count == 0 && job.Owners.Count == 0) return true;
            return job.Waiters.Keys.Any(r => _decodes.GetValueOrDefault(r, true))
                   || job.Owners.Any(u => _userDecodes.GetValueOrDefault(u, true));
        }
    }

    public IReadOnlyList<KeyValuePair<int, UpscaleTarget>> WaitersOf(UpscaleJob job) {
        lock (_gate) return ByUser(job);
    }

    public IReadOnlyList<KeyValuePair<int, UpscaleTarget>> Complete(UpscaleJob job, UpscaleOutcome outcome, string? reason) {
        lock (_gate) {
            if (_jobs.TryGetValue(job.Key, out var current) && ReferenceEquals(current, job)) _jobs.Remove(job.Key);
            job.Working = false;
            if (job.Background && reason == UpscaleReasons.Abandoned && !_background.Any(b => b.Key == job.Key))
                _background.Insert(0, (job.Key, job.Slice, job.Owners));
            if (outcome == UpscaleOutcome.Ready
                || reason is UpscaleReasons.ModelUnavailable or UpscaleReasons.UnknownModel or UpscaleReasons.CacheWriteFailed
                    or UpscaleReasons.Abandoned)
                _memo.Remove(job.Key);
            else Remember(job.Key, outcome);
            return ByUser(job);
        }
    }

    private static List<KeyValuePair<int, UpscaleTarget>> ByUser(UpscaleJob job) =>
        job.Waiters.Select(w => KeyValuePair.Create(w.Key.UserId, w.Value)).Distinct().ToList();
    public UpscaleOutcome? RecentOutcome(UpscaleWorkKey key) {
        lock (_gate) {
            if (!_memo.TryGetValue(key, out var memo)) return null;
            if (DateTime.UtcNow - memo.At > MemoLifetime) {
                _memo.Remove(key);
                return null;
            }
            return memo.Outcome;
        }
    }

    public void ForgetModel(string model) {
        lock (_gate)
            foreach (var key in _memo.Keys.Where(k => k.Model == model).ToList()) _memo.Remove(key);
    }

    public void Clear() {
        lock (_gate) {
            foreach (var key in _jobs.Where(j => !j.Value.Working).Select(j => j.Key).ToList()) _jobs.Remove(key);
            _lanes.Clear();
            _background = [];
            _touched.Clear();
            _decodes.Clear();
            _lastServed.Clear();
            _sharedBy.Clear();
            _turns.Clear();
            _inTurns.Clear();
        }
    }

    public UpscaleQueueSnapshot Snapshot() {
        lock (_gate) {
            var states = _jobs.ToDictionary(j => j.Key, j => j.Value.Working ? UpscaleJobState.Working : UpscaleJobState.Queued);
            var working = states.Values.Count(s => s == UpscaleJobState.Working);
            var backgroundWorking = _jobs.Values.Count(j => j.Working && j.Background && j.Waiters.Count == 0);
            return new UpscaleQueueSnapshot(states.Count - working, working, states, _background.Count, backgroundWorking);
        }
    }

    internal int PendingFor(int userId, string? session = null) {
        lock (_gate) return _lanes.TryGetValue(new UpscaleReader(userId, session), out var lane) ? lane.Keys.Count : 0;
    }

    private void Leave(UpscaleJob job, UpscaleReader reader) {
        job.Waiters.Remove(reader);
        if (job.Waiters.Count == 0 && !job.Working && !job.Background) _jobs.Remove(job.Key);
    }

    internal int MemoOrderCount {
        get {
            lock (_gate) return _memoOrder.Count;
        }
    }

    private void Remember(UpscaleWorkKey key, UpscaleOutcome outcome) {
        var seq = ++_memoSeq;
        _memo[key] = (outcome, DateTime.UtcNow, seq);
        _memoOrder.Enqueue((key, seq));
        while (_memo.Count > MemoCapacity && _memoOrder.TryDequeue(out var oldest))
            if (IsCurrent(oldest)) _memo.Remove(oldest.Key);
        if (_memoOrder.Count > 2 * Math.Max(_memo.Count, MemoCapacity / 4)) {
            var live = _memoOrder.Where(IsCurrent).ToList();
            _memoOrder.Clear();
            foreach (var entry in live) _memoOrder.Enqueue(entry);
        }
    }

    private bool IsCurrent((UpscaleWorkKey Key, long Seq) entry) =>
        _memo.TryGetValue(entry.Key, out var memo) && memo.Seq == entry.Seq;
}

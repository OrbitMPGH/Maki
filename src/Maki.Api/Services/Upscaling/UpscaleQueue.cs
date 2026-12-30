using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

/// <summary>One page of one archive version through one model, whoever asked for it.</summary>
/// <param name="Marks">
/// The watermark state the page is cleaned under (<see cref="Watermarks.WatermarkPages.Suffix"/>), so a
/// page made before a scan or a switch flip can never be served under the version that followed.
/// </param>
public readonly record struct UpscaleWorkKey(int ChapterFileId, string ArchiveVersion, int AbsIndex, string Model, string Marks = "")
{
    /// <summary>The key for a page of <paramref name="slice"/> under <paramref name="marks"/>, read once per request.</summary>
    public static UpscaleWorkKey Of(ReaderService.PageSlice slice, int page, string model, string? marks) =>
        new(slice.ChapterFileId, slice.ArchiveVersion + ReaderPageOrder.Tag(slice.Pages), slice.StartPage + page, model, marks ?? string.Empty);
}

/// <summary>The chapter and page index a reader used to ask, which is what the push names back to them.</summary>
public readonly record struct UpscaleTarget(int ChapterId, int Page);

/// <summary>
/// One reader: a user and the session id their reader tab sent, so two tabs or devices on one account
/// keep separate lanes. Null for clients that send none, which share one lane per user.
/// </summary>
public readonly record struct UpscaleReader(int UserId, string? Session = null);

public sealed record UpscaleRequestItem(UpscaleWorkKey Key, UpscaleTarget Target, ReaderService.PageSlice Slice);

/// <summary>The page <see cref="UpscaleQueue.TryDequeue"/> would return next.</summary>
public sealed record UpscaleNext(UpscaleWorkKey Key, ReaderService.PageSlice Slice);

public enum UpscaleJobState
{
    Queued,
    Working
}

public sealed record UpscaleQueueSnapshot(
    int Pending, int Working, IReadOnlyDictionary<UpscaleWorkKey, UpscaleJobState> States, int Background = 0,
    int BackgroundWorking = 0);

public sealed class UpscaleJob(UpscaleWorkKey key, ReaderService.PageSlice slice)
{
    public UpscaleWorkKey Key { get; } = key;

    public ReaderService.PageSlice Slice { get; } = slice;

    private readonly CancellationTokenSource _abandon = new();
    private readonly CancellationTokenSource _widen = new();

    internal Dictionary<UpscaleReader, UpscaleTarget> Waiters { get; } = [];

    internal bool Working { get; set; }

    /// <summary>Taken from the prepare-ahead list: it runs with nobody waiting and is never abandoned for that.</summary>
    internal bool Background { get; set; }

    /// <summary>The users a prepare-ahead page was planned for, who will see it later.</summary>
    internal IReadOnlySet<int> Owners { get; set; } = NoOwners;

    internal static readonly IReadOnlySet<int> NoOwners = new HashSet<int>();

    /// <summary>Cancelled when every reader left this job while it ran.</summary>
    public CancellationToken Abandoned => _abandon.Token;

    internal void Abandon() => _abandon.Cancel();

    /// <summary>Cancelled when a reader starts waiting on this job while it runs from the prepare-ahead list.</summary>
    public CancellationToken Widen => _widen.Token;

    internal void WidenNow() => _widen.Cancel();
}

/// <summary>
/// Pages waiting for the server upscaler. A page several readers want is one job with all of them
/// waiting on it. Each reader (a user's tab) has a FIFO lane of at most <see cref="MaxPendingPerUser"/>
/// pages, or a window plus the whole chapter's rest. Users are served round robin, so one reader
/// paging fast cannot starve another, however many tabs they have open. On a user's turn their tabs
/// that asked while visible in the last <see cref="ActiveWindow"/> take turns, every one's window
/// before any one's rest; tabs not active lately only run once those have nothing pending, so a tab
/// left open elsewhere never slows the ones being read. A job nobody waits on any more is dropped
/// before it starts. One already running finishes and lands in the cache, unless its last reader
/// paged past it or moved to another chapter or model: then it is abandoned, so the page they
/// turned to does not wait out one nobody will look at.
/// <para>
/// Below every reader sits the prepare-ahead list (<see cref="SetBackground"/>), pages of chapters
/// nobody has open yet. It runs only when no reader has anything pending, and a running page from it
/// is abandoned the moment a reader queues work, then put back at the front of the list.
/// </para>
/// </summary>
public sealed class UpscaleQueue(TimeProvider? time = null)
{
    /// <summary>How recently a tab must have asked, while visible, to share its user's turns.</summary>
    public static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>When a reader last asked while visible, and a sequence number fixing their place in the rotation.</summary>
    private readonly record struct Touch(DateTimeOffset At, long First);

    /// <summary>A reader's pending pages in order; the first <see cref="Window"/> are their reading window, the rest backlog.</summary>
    private sealed class Lane(List<UpscaleWorkKey> keys, int window)
    {
        public List<UpscaleWorkKey> Keys { get; } = keys;

        public int Window { get; private set; } = window;

        public UpscaleWorkKey PopFront()
        {
            var key = Keys[0];
            Keys.RemoveAt(0);
            Window = Math.Max(0, Window - 1);
            return key;
        }

        public void Remove(UpscaleWorkKey key)
        {
            var at = Keys.IndexOf(key);
            if (at < 0)
            {
                return;
            }

            Keys.RemoveAt(at);
            if (at < Window)
            {
                Window--;
            }
        }
    }

    public const int MaxPendingPerUser = 32;

    /// <summary>The cap for a reader who asked for their whole chapter (the reader's "Whole chapter" setting).</summary>
    public const int MaxChapterPages = 1000;

    /// <summary>Tabs with their own lane per user; a further tab shares the user's session-less lane.</summary>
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

    /// <summary>
    /// Makes <paramref name="items"/> this reader's pending work, current page first. Their pending
    /// pages of another chapter or model are dropped, and so are older pages behind the lowest page
    /// asked for in this chapter: the reader paged past them before they were done. A running one
    /// is abandoned when nobody else waits on it. Older pages ahead stay behind the new ones while
    /// there is room under the cap, except <paramref name="notWanted"/>: pages the reader shows plain,
    /// dropped like the pages behind. Returns a state per item (only the first <paramref name="cap"/>
    /// items are taken, <see cref="MaxPendingPerUser"/> unless the reader asked for the whole chapter).
    /// The first <paramref name="window"/> items are the reader's window and the rest backlog; null
    /// makes them all window. A request from a hidden tab (<paramref name="visible"/> false) does not
    /// make that tab active. <paramref name="jpegXl"/> is whether the tab's browser decodes JPEG XL, null
    /// when the client did not say (an older one), which counts as yes.
    /// </summary>
    public IReadOnlyList<UpscaleJobState> Replace(
        int userId,
        int chapterId,
        string model,
        IReadOnlyList<UpscaleRequestItem> items,
        int cap = MaxPendingPerUser,
        IReadOnlySet<UpscaleWorkKey>? notWanted = null,
        string? session = null,
        int? window = null,
        bool visible = true,
        bool? jpegXl = null)
    {
        notWanted ??= new HashSet<UpscaleWorkKey>();
        var taken = items.Take(cap).ToList();
        var states = new UpscaleJobState[taken.Count];
        var added = false;
        var widen = new List<UpscaleJob>();
        lock (_gate)
        {
            var reader = ReaderFor(userId, session);
            var first = _touched.TryGetValue(reader, out var was) ? was.First : ++_touchSeq;
            if (visible)
            {
                _touched[reader] = new Touch(_time.GetUtcNow(), first);
            }
            else if (!_touched.ContainsKey(reader))
            {
                _touched[reader] = new Touch(DateTimeOffset.MinValue, first);
            }

            if (session is null)
            {
                _sharedBy.Remove(userId);
            }
            else if (reader.Session is null)
            {
                _sharedBy[userId] = session;
            }

            if (jpegXl is { } decodes)
            {
                _userDecodes[userId] = decodes;
            }

            // A tab folded into the shared lane says nothing for the others in it.
            if (reader.Session == session)
            {
                if (jpegXl is { } own)
                {
                    _decodes[reader] = own;
                }
                else
                {
                    _decodes.Remove(reader);
                }
            }

            var old = _lanes.TryGetValue(reader, out var lane) ? lane.Keys : [];
            var windowAdded = 0;
            var requested = taken.Select(i => i.Key).ToHashSet();
            var floor = taken.Where(i => i.Target.ChapterId == chapterId)
                .Select(i => i.Target.Page)
                .DefaultIfEmpty(int.MinValue)
                .Min();
            var next = new List<UpscaleWorkKey>();
            var inNext = new HashSet<UpscaleWorkKey>();
            for (var i = 0; i < taken.Count; i++)
            {
                var item = taken[i];
                if (!_jobs.TryGetValue(item.Key, out var job) || job.Abandoned.IsCancellationRequested)
                {
                    job = new UpscaleJob(item.Key, item.Slice);
                    _jobs[item.Key] = job;
                    added = true;
                }

                job.Waiters[reader] = item.Target;
                if (job.Working)
                {
                    if (job.Background)
                    {
                        widen.Add(job);
                    }

                    states[i] = UpscaleJobState.Working;
                    continue;
                }

                states[i] = UpscaleJobState.Queued;
                if (inNext.Add(item.Key))
                {
                    next.Add(item.Key);
                    added = true;
                    if (i < window)
                    {
                        windowAdded++;
                    }
                }
            }

            foreach (var key in old)
            {
                if (requested.Contains(key) || !_jobs.TryGetValue(key, out var job))
                {
                    continue;
                }

                var sameChapter = job.Waiters.TryGetValue(reader, out var target)
                                  && target.ChapterId == chapterId && key.Model == model;
                if (sameChapter && target.Page >= floor && !job.Working && next.Count < cap && !notWanted.Contains(key))
                {
                    if (inNext.Add(key))
                    {
                        next.Add(key);
                    }
                }
                else
                {
                    Leave(job, reader);
                }
            }

            foreach (var job in _jobs.Values)
            {
                if (job.Working && !requested.Contains(job.Key) && job.Waiters.TryGetValue(reader, out var target)
                    && (target.ChapterId != chapterId || job.Key.Model != model || target.Page < floor || notWanted.Contains(job.Key)))
                {
                    job.Waiters.Remove(reader);
                    if (job.Waiters.Count == 0 && !job.Background)
                    {
                        job.Abandon();
                    }
                }
            }

            if (next.Count > 0)
            {
                foreach (var job in _jobs.Values.Where(j => j is { Working: true, Background: true, Waiters.Count: 0 }))
                {
                    job.Abandon();
                }
            }

            if (next.Count == 0)
            {
                _lanes.Remove(reader);
            }
            else
            {
                _lanes[reader] = new Lane(next, window is null ? next.Count : windowAdded);
                if (_inTurns.Add(userId))
                {
                    _turns.Enqueue(userId);
                }
            }
        }

        // Outside the lock: widening starts the page's remaining tile workers from the callback.
        foreach (var job in widen)
        {
            job.WidenNow();
        }

        if (added)
        {
            Wake();
        }

        return states;
    }

    /// <summary>
    /// Drops everything this reader has pending, and abandons a running page nobody else waits on.
    /// Called when they leave the reader with the whole chapter still going. Only the reader with this
    /// <paramref name="session"/> is touched; the user's other tabs keep theirs. A tab folded into the
    /// shared lane clears it only while it was the last to fill it, since other tabs use it too.
    /// </summary>
    public void Cancel(int userId, string? session = null)
    {
        var reader = new UpscaleReader(userId, session);
        lock (_gate)
        {
            if (session is not null && !_touched.ContainsKey(reader))
            {
                if (!_sharedBy.TryGetValue(userId, out var by) || by != session)
                {
                    return;
                }

                reader = new UpscaleReader(userId, null);
            }

            if (reader.Session is null)
            {
                _sharedBy.Remove(userId);
            }

            _touched.Remove(reader);
            _decodes.Remove(reader);
            if (_lanes.Remove(reader, out var lane))
            {
                foreach (var key in lane.Keys)
                {
                    if (_jobs.TryGetValue(key, out var job))
                    {
                        Leave(job, reader);
                    }
                }
            }

            foreach (var job in _jobs.Values.Where(j => j.Working && j.Waiters.ContainsKey(reader)).ToList())
            {
                job.Waiters.Remove(reader);
                if (job.Waiters.Count == 0 && !job.Background)
                {
                    job.Abandon();
                }
            }
        }
    }

    /// <summary>
    /// The reader a request belongs to. A user keeps at most <see cref="MaxSessionsPerUser"/> tabs with
    /// lanes of their own; a further tab, while the others still have work, shares the session-less lane
    /// older clients use, so a client inventing sessions cannot hold more than a few lanes.
    /// </summary>
    private UpscaleReader ReaderFor(int userId, string? session)
    {
        var reader = new UpscaleReader(userId, session);
        if (session is null || _touched.ContainsKey(reader))
        {
            return reader;
        }

        var mine = _touched.Keys.Where(r => r.UserId == userId && r.Session is not null).ToList();
        if (mine.Count < MaxSessionsPerUser)
        {
            return reader;
        }

        foreach (var idle in mine.Where(r => !_lanes.ContainsKey(r) && !_jobs.Values.Any(j => j.Waiters.ContainsKey(r))))
        {
            _touched.Remove(idle);
            _decodes.Remove(idle);
        }

        return mine.Count(_touched.ContainsKey) < MaxSessionsPerUser ? reader : new UpscaleReader(userId, null);
    }

    /// <summary>
    /// Replaces the prepare-ahead list, in the order the pages should run. Pages already cached or
    /// already queued by a reader are cheap: the worker answers a cached page without running it.
    /// <paramref name="owners"/> names the users each page was planned for; a page without any is
    /// treated as wanted by a browser that decodes JPEG XL.
    /// </summary>
    public void SetBackground(
        IReadOnlyList<(UpscaleWorkKey Key, ReaderService.PageSlice Slice)> items,
        IReadOnlyDictionary<UpscaleWorkKey, IReadOnlySet<int>>? owners = null)
    {
        var seen = new HashSet<UpscaleWorkKey>();
        var list = items.Where(i => seen.Add(i.Key))
            .Select(i => (i.Key, i.Slice, owners?.GetValueOrDefault(i.Key) ?? UpscaleJob.NoOwners))
            .ToList();
        lock (_gate)
        {
            _background = list;
        }

        if (list.Count > 0)
        {
            Wake();
        }
    }

    /// <summary>Whether any reader has a page queued or running right now.</summary>
    public bool HasForegroundWork
    {
        get
        {
            lock (_gate)
            {
                return _lanes.Count > 0 || _jobs.Values.Any(j => j.Working && j.Waiters.Count > 0);
            }
        }
    }

    /// <summary>Whether any upscale job (foreground or prepare-ahead) is running right now.</summary>
    public bool IsWorking
    {
        get
        {
            lock (_gate)
            {
                return _jobs.Values.Any(j => j.Working);
            }
        }
    }

    /// <summary>Whether prepare-ahead pages are waiting to run.</summary>
    public bool HasBackground
    {
        get
        {
            lock (_gate)
            {
                return _background.Count > 0;
            }
        }
    }

    /// <summary>
    /// The next job: one page from the next user in turn, from the lane <see cref="NextReader"/> picks
    /// among theirs, else the next page of the prepare-ahead list when <paramref name="allowBackground"/>
    /// is true. Null when nothing eligible is waiting.
    /// </summary>
    public UpscaleJob? TryDequeue(bool allowBackground = true)
    {
        lock (_gate)
        {
            return Next(allowBackground, take: true)?.Job;
        }
    }

    /// <summary>
    /// The page <see cref="TryDequeue"/> would return now, without taking it: the same selection, which drops only what
    /// <see cref="TryDequeue"/> would skip on its way to it (pages nobody waits on any more, users with nothing left).
    /// </summary>
    public UpscaleNext? PeekNext(bool allowBackground)
    {
        lock (_gate)
        {
            return Next(allowBackground, take: false) is { } next ? new UpscaleNext(next.Key, next.Slice) : null;
        }
    }

    /// <summary>
    /// The selection behind <see cref="TryDequeue"/> and <see cref="PeekNext"/>. Called under the lock. Only
    /// <paramref name="take"/> marks the job working, takes it off its lanes and the prepare-ahead list and moves the
    /// user to the back of the turns; the job is null without it.
    /// </summary>
    private (UpscaleJob? Job, UpscaleWorkKey Key, ReaderService.PageSlice Slice)? Next(bool allowBackground, bool take)
    {
        var now = _time.GetUtcNow();
        while (_turns.Count > 0)
        {
            var user = _turns.Peek();
            UpscaleJob? picked = null;
            while (picked is null && NextReader(user, now) is { } reader)
            {
                var lane = _lanes[reader];
                var key = lane.Keys[0];
                var usable = _jobs.TryGetValue(key, out var job) && !job.Working && job.Waiters.Count > 0;
                if (usable && !take)
                {
                    return (null, key, job!.Slice);
                }

                lane.PopFront();
                if (lane.Keys.Count == 0)
                {
                    _lanes.Remove(reader);
                }

                if (!usable)
                {
                    if (job is { Working: false, Waiters.Count: 0, Background: false })
                    {
                        _jobs.Remove(key);
                    }

                    continue;
                }

                picked = job;
                _lastServed[user] = reader;
            }

            _turns.Dequeue();
            _inTurns.Remove(user);
            if (picked is null)
            {
                continue;
            }

            picked.Working = true;
            foreach (var other in picked.Waiters.Keys)
            {
                if (_lanes.TryGetValue(other, out var otherLane))
                {
                    otherLane.Remove(picked.Key);
                    if (otherLane.Keys.Count == 0)
                    {
                        _lanes.Remove(other);
                    }
                }
            }

            if (_lanes.Keys.Any(r => r.UserId == user) && _inTurns.Add(user))
            {
                _turns.Enqueue(user);
            }

            return (picked, picked.Key, picked.Slice);
        }

        return allowBackground ? NextBackground(take) : null;
    }

    /// <summary>
    /// The next prepare-ahead page that is not running or recently failed. Called under the lock. Without
    /// <paramref name="take"/> it stays on the list and no job is made.
    /// </summary>
    private (UpscaleJob? Job, UpscaleWorkKey Key, ReaderService.PageSlice Slice)? NextBackground(bool take)
    {
        var now = DateTime.UtcNow;
        while (_background.Count > 0)
        {
            var (key, slice, owners) = _background[0];
            if (_memo.TryGetValue(key, out var memo) && now - memo.At <= MemoLifetime
                || _jobs.TryGetValue(key, out var running) && (running.Working || running.Abandoned.IsCancellationRequested))
            {
                _background.RemoveAt(0);
                continue;
            }

            if (!take)
            {
                return (null, key, slice);
            }

            _background.RemoveAt(0);
            if (!_jobs.TryGetValue(key, out var job))
            {
                job = new UpscaleJob(key, slice);
                _jobs[key] = job;
            }

            job.Background = true;
            job.Owners = owners;
            job.Working = true;
            foreach (var other in job.Waiters.Keys)
            {
                if (_lanes.TryGetValue(other, out var otherLane))
                {
                    otherLane.Remove(key);
                    if (otherLane.Keys.Count == 0)
                    {
                        _lanes.Remove(other);
                    }
                }
            }

            return (job, key, slice);
        }

        return null;
    }

    /// <summary>
    /// Whose lane serves this user's turn. Tabs active in the last <see cref="ActiveWindow"/> take
    /// turns in a fixed rotation, those with window pages left first, so every active tab's window
    /// comes before any active tab's backlog. Once every active lane is empty, the most recently
    /// active of the rest goes.
    /// </summary>
    private UpscaleReader? NextReader(int user, DateTimeOffset now)
    {
        var lanes = _lanes.Where(l => l.Key.UserId == user)
            .Select(l => (Reader: l.Key, l.Value.Window, Touch: _touched.GetValueOrDefault(l.Key)))
            .ToList();
        if (lanes.Count == 0)
        {
            return null;
        }

        var active = lanes.Where(l => now - l.Touch.At <= ActiveWindow).OrderBy(l => l.Touch.First).ToList();
        if (active.Count == 0)
        {
            return lanes.OrderByDescending(l => l.Touch.At).ThenByDescending(l => l.Touch.First).First().Reader;
        }

        var pool = active.Any(l => l.Window > 0) ? active.Where(l => l.Window > 0).ToList() : active;
        var last = _lastServed.TryGetValue(user, out var served) ? _touched.GetValueOrDefault(served).First : long.MinValue;
        var after = pool.FindIndex(l => l.Touch.First > last);
        return pool[after < 0 ? 0 : after].Reader;
    }

    /// <summary>Waits until work may have arrived, or the timeout passes.</summary>
    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    /// <summary>Wakes the worker, which then re-reads the settings.</summary>
    public void Wake()
    {
        lock (_signal)
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    /// <summary>
    /// Whether anyone who will see <paramref name="job"/> may decode JPEG XL: a waiting tab that said so
    /// or did not say, or, for a prepare-ahead page, a user it was planned for whose last request said
    /// so or who never sent one. False only when every one of them is known not to, so the page can be
    /// WebP from the start. A page made as WebP stays WebP for a browser that could show JPEG XL later.
    /// </summary>
    public bool DecodesJpegXl(UpscaleJob job)
    {
        lock (_gate)
        {
            if (job.Waiters.Count == 0 && job.Owners.Count == 0)
            {
                return true;
            }

            return job.Waiters.Keys.Any(r => _decodes.GetValueOrDefault(r, true))
                   || job.Owners.Any(u => _userDecodes.GetValueOrDefault(u, true));
        }
    }

    /// <summary>Who is waiting on <paramref name="job"/> right now.</summary>
    public IReadOnlyList<KeyValuePair<int, UpscaleTarget>> WaitersOf(UpscaleJob job)
    {
        lock (_gate)
        {
            return ByUser(job);
        }
    }

    /// <summary>
    /// Ends a job and returns everyone waiting on it at that moment, including readers who asked
    /// while it ran. A failed or skipped page is remembered for a while so it is not queued again
    /// on every page turn.
    /// </summary>
    public IReadOnlyList<KeyValuePair<int, UpscaleTarget>> Complete(UpscaleJob job, UpscaleOutcome outcome, string? reason)
    {
        lock (_gate)
        {
            if (_jobs.TryGetValue(job.Key, out var current) && ReferenceEquals(current, job))
            {
                _jobs.Remove(job.Key);
            }

            job.Working = false;
            if (job.Background && reason == UpscaleReasons.Abandoned && !_background.Any(b => b.Key == job.Key))
            {
                _background.Insert(0, (job.Key, job.Slice, job.Owners));
            }

            if (outcome == UpscaleOutcome.Ready
                || reason is UpscaleReasons.ModelUnavailable or UpscaleReasons.UnknownModel or UpscaleReasons.CacheWriteFailed
                    or UpscaleReasons.Abandoned)
            {
                _memo.Remove(job.Key);
            }
            else
            {
                Remember(job.Key, outcome);
            }

            return ByUser(job);
        }
    }

    /// <summary>The push goes to a user, not a tab, so two tabs waiting on one page are told once.</summary>
    private static List<KeyValuePair<int, UpscaleTarget>> ByUser(UpscaleJob job) =>
        job.Waiters.Select(w => KeyValuePair.Create(w.Key.UserId, w.Value)).Distinct().ToList();

    /// <summary>Failed or Skipped when this page ended that way in the last few minutes, else null.</summary>
    public UpscaleOutcome? RecentOutcome(UpscaleWorkKey key)
    {
        lock (_gate)
        {
            if (!_memo.TryGetValue(key, out var memo))
            {
                return null;
            }

            if (DateTime.UtcNow - memo.At > MemoLifetime)
            {
                _memo.Remove(key);
                return null;
            }

            return memo.Outcome;
        }
    }

    /// <summary>Forgets remembered failures for a model whose file was replaced or deleted.</summary>
    public void ForgetModel(string model)
    {
        lock (_gate)
        {
            foreach (var key in _memo.Keys.Where(k => k.Model == model).ToList())
            {
                _memo.Remove(key);
            }
        }
    }

    /// <summary>Drops every job that has not started.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var key in _jobs.Where(j => !j.Value.Working).Select(j => j.Key).ToList())
            {
                _jobs.Remove(key);
            }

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

    public UpscaleQueueSnapshot Snapshot()
    {
        lock (_gate)
        {
            var states = _jobs.ToDictionary(j => j.Key, j => j.Value.Working ? UpscaleJobState.Working : UpscaleJobState.Queued);
            var working = states.Values.Count(s => s == UpscaleJobState.Working);
            var backgroundWorking = _jobs.Values.Count(j => j.Working && j.Background && j.Waiters.Count == 0);
            return new UpscaleQueueSnapshot(states.Count - working, working, states, _background.Count, backgroundWorking);
        }
    }

    internal int PendingFor(int userId, string? session = null)
    {
        lock (_gate)
        {
            return _lanes.TryGetValue(new UpscaleReader(userId, session), out var lane) ? lane.Keys.Count : 0;
        }
    }

    private void Leave(UpscaleJob job, UpscaleReader reader)
    {
        job.Waiters.Remove(reader);
        if (job.Waiters.Count == 0 && !job.Working && !job.Background)
        {
            _jobs.Remove(job.Key);
        }
    }

    internal int MemoOrderCount
    {
        get
        {
            lock (_gate)
            {
                return _memoOrder.Count;
            }
        }
    }

    /// <summary>
    /// The order queue keeps a sequence number per entry, so a key remembered again, or forgotten
    /// elsewhere, leaves a stale entry that is skipped rather than evicting a fresh one. Stale entries
    /// are compacted away once they outnumber the live ones.
    /// </summary>
    private void Remember(UpscaleWorkKey key, UpscaleOutcome outcome)
    {
        var seq = ++_memoSeq;
        _memo[key] = (outcome, DateTime.UtcNow, seq);
        _memoOrder.Enqueue((key, seq));
        while (_memo.Count > MemoCapacity && _memoOrder.TryDequeue(out var oldest))
        {
            if (IsCurrent(oldest))
            {
                _memo.Remove(oldest.Key);
            }
        }

        if (_memoOrder.Count > 2 * Math.Max(_memo.Count, MemoCapacity / 4))
        {
            var live = _memoOrder.Where(IsCurrent).ToList();
            _memoOrder.Clear();
            foreach (var entry in live)
            {
                _memoOrder.Enqueue(entry);
            }
        }
    }

    private bool IsCurrent((UpscaleWorkKey Key, long Seq) entry) =>
        _memo.TryGetValue(entry.Key, out var memo) && memo.Seq == entry.Seq;
}

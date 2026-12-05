namespace Maki.Core;

/// <summary>
/// When a cached artifact was last handed to a caller, so an idle instance can give its memory
/// back.
///
/// <para>
/// Shared by the artifact caches and the headless browsers because the bookkeeping is identical in
/// all of them and getting it subtly different in one is the kind of thing nothing would notice: a
/// holder that forgot to stamp on its fast path would look idle while it was being used on every
/// request, and would then reload on a timer forever.
/// </para>
/// </summary>
public sealed class IdleStamp
{
    private readonly TimeProvider? _time;
    private long _ticks;
    private int _touched;

    public IdleStamp() : this(null)
    {
    }

    public IdleStamp(TimeProvider? time)
    {
        _time = time;
        _ticks = NowTicks();
    }

    private long NowTicks() => _time?.GetUtcNow().UtcTicks ?? DateTime.UtcNow.Ticks;

    /// <summary>Records a read. Called on every hand-out, cached or freshly built.</summary>
    public void Touch()
    {
        Interlocked.Exchange(ref _ticks, NowTicks());
        Volatile.Write(ref _touched, 1);
    }

    /// <summary>How long since the last hand-out, or since construction when there was none.</summary>
    public TimeSpan Idle =>
        new(Math.Max(0, NowTicks() - Interlocked.Read(ref _ticks)));

    /// <summary>
    /// Whether anything was handed out within <paramref name="window"/>. Unlike <see cref="Idle"/>,
    /// false for a holder nothing has read yet, so a fresh process does not count as recent use.
    /// </summary>
    public bool UsedWithin(TimeSpan window) => Volatile.Read(ref _touched) == 1 && Idle < window;
}

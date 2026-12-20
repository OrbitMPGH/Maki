namespace Maki.Core;

public sealed class IdleStamp {
    private readonly TimeProvider? _time;
    private long _ticks;
    private int _touched;
    public IdleStamp() : this(null) { }
    public IdleStamp(TimeProvider? time) {
        _time = time;
        _ticks = NowTicks();
    }

    private long NowTicks() => _time?.GetUtcNow().UtcTicks ?? DateTime.UtcNow.Ticks;
    public void Touch() {
        Interlocked.Exchange(ref _ticks, NowTicks());
        Volatile.Write(ref _touched, 1);
    }

    public TimeSpan Idle => new(Math.Max(0, NowTicks() - Interlocked.Read(ref _ticks)));
    public bool UsedWithin(TimeSpan window) => Volatile.Read(ref _touched) == 1 && Idle < window;
}

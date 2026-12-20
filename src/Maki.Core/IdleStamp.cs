namespace Maki.Core;

public sealed class IdleStamp {
    readonly TimeProvider? _time;
    long _ticks;
    int _touched;
    public IdleStamp() : this(null) { }
    public IdleStamp(TimeProvider? time) {
        _time = time;
        _ticks = NowTicks();
    }

    long NowTicks() => _time?.GetUtcNow().UtcTicks ?? UtcNow.Ticks;
    public void Touch() {
        Interlocked.Exchange(ref _ticks, NowTicks());
        Volatile.Write(ref _touched, 1);
    }

    public TimeSpan Idle => new(Max(0, NowTicks() - Interlocked.Read(ref _ticks)));
    public bool UsedWithin(TimeSpan window) => Volatile.Read(ref _touched) == 1 && Idle < window;
}

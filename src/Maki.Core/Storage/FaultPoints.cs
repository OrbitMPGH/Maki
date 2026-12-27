using System.Runtime.CompilerServices;

namespace Maki.Core.Storage;

/// <summary>
/// Test-only fault-injection seam. Zero behaviour change when inactive.
/// </summary>
internal static class FaultPoints
{
    private static int _activeCount;
    private static Action<string>? _processGlobal;
    private static readonly AsyncLocal<Action<string>?> Current = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Step(string name)
    {
        if (Volatile.Read(ref _activeCount) == 0)
        {
            return;
        }

        var handler = Current.Value ?? Volatile.Read(ref _processGlobal);
        handler?.Invoke(name);
    }

    internal static IDisposable Scope(Action<string> handler, bool processGlobal = false)
    {
        if (processGlobal)
        {
            var previousGlobal = Interlocked.Exchange(ref _processGlobal, handler);
            Interlocked.Increment(ref _activeCount);
            return new GlobalReset(previousGlobal);
        }

        var previous = Current.Value;
        Current.Value = handler;
        Interlocked.Increment(ref _activeCount);
        return new AsyncReset(previous);
    }

    private sealed class AsyncReset(Action<string>? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Current.Value = previous;
            Interlocked.Decrement(ref _activeCount);
        }
    }

    private sealed class GlobalReset(Action<string>? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Volatile.Write(ref _processGlobal, previous);
            Interlocked.Decrement(ref _activeCount);
        }
    }
}

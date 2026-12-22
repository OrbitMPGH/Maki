using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Maki.Data;

/// <summary>
/// EF's check that a context is not used by two callers at once, told apart by thread. EF enters it
/// once per row read, and its own version marks the caller in an AsyncLocal each time, which copied
/// the request's whole execution context twice per row: a third of what the library list allocated.
/// Microsoft.Data.Sqlite never awaits anything, so a caller that is inside the section stays on its
/// thread until it leaves.
/// </summary>
internal sealed class ThreadConcurrencyDetector : IConcurrencyDetector
{
    private int _owner;
    private int _depth;

    public ConcurrencyDetectorCriticalSectionDisposer EnterCriticalSection()
    {
        var caller = Environment.CurrentManagedThreadId;
        var owner = Interlocked.CompareExchange(ref _owner, caller, 0);
        if (owner != 0 && owner != caller)
        {
            throw new InvalidOperationException(CoreStrings.ConcurrentMethodInvocation);
        }

        _depth++;
        return new ConcurrencyDetectorCriticalSectionDisposer(this);
    }

    public void ExitCriticalSection()
    {
        if (--_depth == 0)
        {
            Volatile.Write(ref _owner, 0);
        }
    }
}

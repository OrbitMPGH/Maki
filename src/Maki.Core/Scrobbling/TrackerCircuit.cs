namespace Maki.Core.Scrobbling;

/// <summary>
/// The tracker could not be reached: a network error or timeout after the retries, a 5xx, or a rate limit
/// that did not lift. Counted by <see cref="TrackerCircuit"/>; an answer the tracker gave (a 4xx, an API error)
/// is a plain <see cref="TrackerException"/> and is not.
/// </summary>
public class TrackerUnreachableException(string message, Exception? inner = null) : TrackerException(message, inner);

/// <summary>
/// Takes a tracker out for <see cref="OpenFor"/> once <see cref="Threshold"/> calls in a row could not reach it,
/// by throwing <see cref="TrackerBackOffException"/>, which the sync takes as "skip this tracker for the rest of
/// the pass". Without it an outage cost every pending series its full retries and timeouts.
/// </summary>
public sealed class TrackerCircuit(string label)
{
    internal const int Threshold = 3;

    internal static readonly TimeSpan OpenFor = TimeSpan.FromMinutes(15);

    private readonly Lock _lock = new();
    private int _failures;
    private DateTimeOffset _openUntil = DateTimeOffset.MinValue;

    public async Task<T> RunAsync<T>(Func<Task<T>> call)
    {
        ThrowIfOpen();
        try
        {
            var result = await call();
            Reached();
            return result;
        }
        catch (TrackerUnreachableException e)
        {
            throw Unreachable(e);
        }
        catch (TrackerException e) when (e is not TrackerBackOffException)
        {
            Reached();
            throw;
        }
    }

    private void ThrowIfOpen()
    {
        DateTimeOffset until;
        lock (_lock)
        {
            until = _openUntil;
        }

        if (DateTimeOffset.UtcNow < until)
        {
            throw new TrackerBackOffException($"{label} could not be reached; trying again later", until);
        }
    }

    private void Reached()
    {
        lock (_lock)
        {
            _failures = 0;
        }
    }

    private TrackerException Unreachable(TrackerUnreachableException e)
    {
        lock (_lock)
        {
            if (++_failures < Threshold)
            {
                return e;
            }

            _failures = 0;
            _openUntil = DateTimeOffset.UtcNow + OpenFor;
            return new TrackerBackOffException($"{label} could not be reached: {e.Message}", _openUntil);
        }
    }
}

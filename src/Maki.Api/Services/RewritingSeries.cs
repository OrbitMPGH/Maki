using System.Collections.Concurrent;

namespace Maki.Api.Services;

/// <summary>
/// Series whose archives an import is linking and rewriting now. The credit and watermark searches leave
/// them alone: what they read would have to be searched again, and on Windows an open archive can't be replaced.
/// </summary>
public sealed class RewritingSeries
{
    private readonly ConcurrentDictionary<int, bool> _ids = new();

    public List<int> Ids => [.. _ids.Keys];

    /// <summary>Holds the series until disposed, then wakes both searches. The caller has the series lock.</summary>
    public IDisposable Hold(int seriesId)
    {
        _ids[seriesId] = true;
        return new Held(_ids, seriesId);
    }

    private sealed class Held(ConcurrentDictionary<int, bool> ids, int seriesId) : IDisposable
    {
        public void Dispose()
        {
            if (ids.TryRemove(seriesId, out _))
            {
                CreditScanWorker.Signal();
                Watermarks.WatermarkScanWorker.Signal();
            }
        }
    }
}

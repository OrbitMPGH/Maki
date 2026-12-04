using Maki.Core.Io;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Lightweight reusable background-thread pool for blocking upscaler tile workers and streamed page encoders.
/// Eliminates per-page OS thread creation/destruction (<c>TaskCreationOptions.LongRunning</c>) without risking
/// .NET ThreadPool starvation during synchronous native inference or libjxl/libvips callbacks.
/// Idle threads exit automatically after <see cref="DefaultIdleTimeout"/> or immediately on <see cref="Trim"/>
/// / <see cref="Dispose"/>, keeping idle thread count and allocator tcache retention at zero.
/// </summary>
internal sealed class TileWorkerPool : IDisposable
{
    internal const int MaxIdleWorkers = 24;
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private readonly List<Worker> _idle = [];
    private readonly TimeSpan _idleTimeout;
    private bool _disposed;

    public TileWorkerPool(TimeSpan? idleTimeout = null) =>
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;

    /// <summary>Idle threads currently parked for reuse. Tests only.</summary>
    internal int IdleCount
    {
        get
        {
            lock (_lock)
            {
                return _idle.Count;
            }
        }
    }

    public Task Run(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (!_disposed && _idle.Count > 0)
            {
                var last = _idle.Count - 1;
                var reused = _idle[last];
                _idle.RemoveAt(last);
                reused.Assign(work, done);
                return done.Task;
            }
        }

        var worker = new Worker(this, work, done);
        worker.Start();
        return done.Task;
    }

    public Task<T> Run<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Run(() =>
        {
            try
            {
                done.TrySetResult(work());
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        });
        return done.Task;
    }

    /// <summary>Signals every idle worker thread to exit immediately so idle stacks and allocator tcaches are freed.</summary>
    public void Trim()
    {
        lock (_lock)
        {
            WakeIdleToExitLocked();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            WakeIdleToExitLocked();
        }
    }

    private void WakeIdleToExitLocked()
    {
        if (_idle.Count == 0)
        {
            return;
        }

        foreach (var worker in _idle)
        {
            worker.StopLocked();
        }

        _idle.Clear();
    }

    private sealed class Worker(TileWorkerPool pool, Action initialWork, TaskCompletionSource initialDone)
    {
        private readonly ManualResetEventSlim _wake = new(false);
        private Action? _work = initialWork;
        private TaskCompletionSource? _done = initialDone;
        private bool _inIdle;

        public void Start()
        {
            var thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "maki-upscale-worker",
            };
            // Never inherit AsyncLocals (HTTP context, logging scopes, Activity) onto a reusable worker thread.
            using (ExecutionContext.SuppressFlow())
            {
                thread.Start();
            }
        }

        // Called under pool._lock while _inIdle is true (this thread cannot exit or dispose _wake until it acquires pool._lock).
        public void Assign(Action work, TaskCompletionSource done)
        {
            _inIdle = false;
            _work = work;
            _done = done;
            _wake.Set();
        }

        // Called under pool._lock while _inIdle is true.
        public void StopLocked()
        {
            _inIdle = false;
            _wake.Set();
        }

        private void Loop()
        {
            var work = _work!;
            var done = _done!;
            _work = null;
            _done = null;
            try
            {
                while (true)
                {
                    try
                    {
                        work();
                        done.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        done.TrySetException(ex);
                    }

                    NativeHeap.FlushThreadCache();
                    work = null!;
                    done = null!;

                    lock (pool._lock)
                    {
                        if (pool._disposed || pool._idle.Count >= MaxIdleWorkers)
                        {
                            return;
                        }

                        _wake.Reset();
                        _inIdle = true;
                        pool._idle.Add(this);
                    }

                    _wake.Wait(pool._idleTimeout);

                    lock (pool._lock)
                    {
                        if (_work is not null)
                        {
                            work = _work;
                            done = _done!;
                            _work = null;
                            _done = null;
                            continue;
                        }

                        if (_inIdle)
                        {
                            pool._idle.Remove(this);
                            _inIdle = false;
                        }

                        return;
                    }
                }
            }
            finally
            {
                _wake.Dispose();
            }
        }
    }
}

using Microsoft.ML.OnnxRuntime;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Ref-counted lease on the one process-wide ORT CPU env arena (<c>kSameAsRequested</c>), shared by
/// the credit OCR and the search reranker while either is loaded. ORT holds a single registered
/// allocator per device, so a second owner has to share it. A session opts in with
/// <c>session.use_env_allocators</c>, and a run started with <see cref="CreateShrinkRunOptions"/>
/// hands every free region back when it ends.
/// </summary>
public sealed class OrtCpuArena : IDisposable
{
    /// <summary>Small, because each run that shrinks gives the arena back anyway.</summary>
    private const int InitialChunkBytes = 1024 * 1024;

    private static readonly object Sync = new();
    private static int _users;
    private static OrtMemoryInfo? _memInfo;
    private static OrtArenaCfg? _arenaCfg;

    private int _disposed;

    private OrtCpuArena()
    {
    }

    public static RunOptions CreateShrinkRunOptions()
    {
        var options = new RunOptions();
        options.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", "cpu:0");
        return options;
    }

    public static OrtCpuArena? TryAcquire()
    {
        lock (Sync)
        {
            if (_users > 0)
            {
                _users++;
                return new OrtCpuArena();
            }

            OrtArenaCfg? cfg = null;
            OrtMemoryInfo? mem = null;
            try
            {
                // arenaExtendStrategy = 1 (kSameAsRequested), initialChunkSizeBytes = 1 MiB.
                cfg = new OrtArenaCfg(0, 1, InitialChunkBytes, -1);
                mem = new OrtMemoryInfo(OrtMemoryInfo.allocatorCPU, OrtAllocatorType.ArenaAllocator, 0, OrtMemType.Default);
                OrtEnv.Instance().CreateAndRegisterAllocator(mem, cfg);
                _arenaCfg = cfg;
                _memInfo = mem;
                _users = 1;
                return new OrtCpuArena();
            }
            catch (OnnxRuntimeException)
            {
                mem?.Dispose();
                cfg?.Dispose();
                return null;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (Sync)
        {
            if (_users == 0 || --_users > 0)
            {
                return;
            }

            var mem = _memInfo;
            var cfg = _arenaCfg;
            _memInfo = null;
            _arenaCfg = null;
            try
            {
                if (mem is not null)
                {
                    OrtEnv.Instance().UnregisterAllocator(mem);
                }
            }
            catch (OnnxRuntimeException)
            {
            }
            finally
            {
                mem?.Dispose();
                cfg?.Dispose();
            }
        }
    }
}

using Maki.Core.Io;
using Maki.Metadata.Embedding;
using Maki.Metadata.SearchProfiles;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Unloads the ONNX embedding session once nothing has used it for a while.
///
/// <para>
/// The default model is ~140 MB resident and used to stay that way for the rest of the process once
/// anything touched it, which on a typical instance is one natural-language search. Almost nothing
/// needs it: recommendations score vectors the index already holds, and local indexing only runs
/// when series are added. So the steady state was that much memory held for a feature the
/// server was not using.
/// </para>
///
/// <para>
/// The cost of being wrong is a reload on the next typed query, about 0.12 s, during which that
/// query is answered from the title index and the search box asks again. The window started at
/// fifteen minutes, then five; it is one, because over 120 MB held for a reload that cheap was the
/// wrong trade. Set
/// <c>MAKI_EMBED_IDLE_MINUTES=0</c> to keep the session loaded forever, which is the old behaviour
/// and what a machine with RAM to spare and a search-heavy household wants.
/// </para>
/// </summary>
[DisallowConcurrentExecution]
public class EmbedderIdleUnloadJob(
    TextEmbedder embedder,
    CrossEncoderReranker? reranker = null) : IJob
{
    public static readonly JobKey Key = new("embedder-idle-unload");

    public const string IdleMinutesVariable = "MAKI_EMBED_IDLE_MINUTES";

    private const int DefaultIdleMinutes = 1;

    public Task Execute(IJobExecutionContext context)
    {
        var minutes = Resolve(Environment.GetEnvironmentVariable(IdleMinutesVariable));
        if (minutes > 0)
        {
            var idle = TimeSpan.FromMinutes(minutes);
            var unloaded = embedder.ReleaseIfIdle(idle);
            if (reranker is not null && reranker.ReleaseIfIdle(idle))
            {
                unloaded = true;
            }

            if (unloaded)
            {
                // The session going means the typed searches or the indexing pass that used it have
                // stopped, so the heap their tensors churned is collected now. The artifact unload does
                // the same, but nothing else would after an indexing pass, or with artifact unloading off.
                NativeHeap.CollectAndTrim();
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Minutes of idleness before the session goes. Zero disables the unload; anything unparseable
    /// or negative falls back to the default rather than being read as "never", since a typo in an
    /// environment variable should not silently restore a quarter-gigabyte of residency.
    /// </summary>
    internal static int Resolve(string? value) => IdleWindow.Resolve(value, DefaultIdleMinutes);
}

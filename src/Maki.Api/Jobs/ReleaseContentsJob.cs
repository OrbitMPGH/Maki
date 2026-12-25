using Maki.Api.Services;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>Reads what is inside the volume archives sources list, a budget per run (<see cref="ReleaseContentsReader"/>).</summary>
[DisallowConcurrentExecution]
public class ReleaseContentsJob(ReleaseContentsReader reader) : IJob
{
    public static readonly JobKey Key = new("release-contents");

    public Task Execute(IJobExecutionContext context) =>
        reader.RunAsync(ReleaseContentsReader.ReleasesPerRun, context.CancellationToken);
}

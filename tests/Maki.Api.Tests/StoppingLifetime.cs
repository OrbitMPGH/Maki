using Microsoft.Extensions.Hosting;

namespace Maki.Api.Tests;

/// <summary>A host that stops when the token does.</summary>
internal sealed class StoppingLifetime(CancellationToken stopping) : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => stopping;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void StopApplication()
    {
    }
}

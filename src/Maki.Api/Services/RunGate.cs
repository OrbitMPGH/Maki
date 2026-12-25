namespace Maki.Api.Services;

/// <summary>
/// Lets one run of a kind go at a time and turns a second away. Registered as singletons, so the
/// whole app shares one gate per kind while each test has its own.
/// </summary>
public abstract class RunGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsRunning => _gate.CurrentCount == 0;

    public bool TryEnter(CancellationToken ct) => _gate.Wait(0, ct);

    public void Exit() => _gate.Release();
}

public sealed class UpgradeScanGate : RunGate;

public sealed class VolumeSearchGate : RunGate;

public sealed class HealthRefreshGate : RunGate;

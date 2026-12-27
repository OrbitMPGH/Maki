using System.Diagnostics;
using System.Text.Json;
using Maki.Core.Storage;
using Maki.Core.Tests;

namespace Maki.Api.Tests.FaultInjection;

internal enum CutMode
{
    None,
    Exception,
    ProcessDeath,
    FullDiskLibrary,
    FullDiskDatabase,
    SimulatedNoSpace,
    ShareGoneDetach,
    ShareGoneUnreadable,
}

internal sealed class FaultInjectedException(int step, string stepName, int hResult = unchecked((int)0x8007001D))
    : IOException($"Injected fault at step {step} ({stepName})", hResult)
{
    public int Step { get; } = step;
    public string StepName { get; } = stepName;
}

internal sealed record ChildFaultHit(int CutStep, string StepName, IReadOnlyList<string> StepsSeen);

internal sealed record ChildRunResult(bool ReachedCut, string? CutStepName, IReadOnlyList<string> StepsSeen, int ExitCode, string StdErr);

/// <summary>
/// Tracks step counts during an operation and triggers the selected fault at target step N.
/// </summary>
internal sealed class FaultController : IDisposable
{
    private readonly int _targetStep;
    private readonly CutMode _mode;
    private readonly FaultWorkspace _workspace;
    private readonly string? _hitMarkerFile;
    private readonly List<string> _steps = [];
    private int _currentStep;
    private bool _triggered;
    private DeniedFolder? _deniedFolder;

    public bool WasTriggered => _triggered;
    public string? TriggeredStepName { get; private set; }
    public IReadOnlyList<string> StepsSeen => _steps;
    public int TotalSteps => _currentStep;

    public FaultController(int targetStep, CutMode mode, FaultWorkspace workspace, string? hitMarkerFile = null)
    {
        _targetStep = targetStep;
        _mode = mode;
        _workspace = workspace;
        _hitMarkerFile = hitMarkerFile;
    }

    public IDisposable Activate(bool processGlobal = false) =>
        FaultPoints.Scope(OnStep, processGlobal);

    private void OnStep(string name)
    {
        // Post-commit DB interceptor notifications run after SQLite already committed and cannot
        // throw in real SQLite (real SQLite commit failures throw at db:before-commit).
        // Stamp-trash date-setting failures are already handled on feature/issue-mining-round-2.
        // Both remain active for ProcessDeath (SIGKILL), FullDisk*, and ShareGoneDetach.
        if (_mode is CutMode.Exception or CutMode.SimulatedNoSpace &&
            (name is "db:after-commit" or "db:after-save" or "db:after-nonquery"
                or "fs:upgrade-stamp-trash:before" or "fs:upgrade-stamp-trash:after"
                or "fs:conv-stamp-trash:before" or "fs:conv-stamp-trash:after"))
        {
            return;
        }

        var step = Interlocked.Increment(ref _currentStep);
        lock (_steps)
        {
            _steps.Add($"{step}:{name}");
        }

        if (_mode == CutMode.None || _triggered || step != _targetStep)
        {
            return;
        }

        _triggered = true;
        TriggeredStepName = name;

        switch (_mode)
        {
            case CutMode.Exception:
                throw new FaultInjectedException(step, name);

            case CutMode.SimulatedNoSpace:
                throw new IOException(
                    $"No space left on device (simulated at step {step}: {name})",
                    OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);

            case CutMode.ProcessDeath:
                if (_hitMarkerFile is not null)
                {
                    List<string> snapshot;
                    lock (_steps)
                    {
                        snapshot = [.. _steps];
                    }

                    var json = JsonSerializer.Serialize(new ChildFaultHit(step, name, snapshot));
                    using var fs = new FileStream(_hitMarkerFile, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                    using var sw = new StreamWriter(fs);
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                // SIGKILL / TerminateProcess: zero catch blocks, zero finally blocks, zero graceful SQLite close.
                Process.GetCurrentProcess().Kill();
                while (true)
                {
                    Thread.Sleep(1000);
                }

            case CutMode.FullDiskLibrary:
                (_workspace.LibraryVolume ?? throw new InvalidOperationException("LibraryVolume not mounted."))
                    .FillToCapacity();
                break;

            case CutMode.FullDiskDatabase:
                (_workspace.ConfigVolume ?? throw new InvalidOperationException("ConfigVolume not mounted."))
                    .FillToCapacity();
                break;

            case CutMode.ShareGoneDetach:
                (_workspace.LibraryVolume ?? throw new InvalidOperationException("LibraryVolume not mounted."))
                    .ForceDetach();
                break;

            case CutMode.ShareGoneUnreadable:
                _deniedFolder = DeniedFolder.TryCreate(_workspace.LibraryDir);
                if (_deniedFolder is null)
                {
                    throw new IOException($"Could not deny read/exec access on {_workspace.LibraryDir}");
                }
                break;
        }
    }

    public void RestoreShareOrDisk()
    {
        _deniedFolder?.Dispose();
        _deniedFolder = null;
        _workspace.LibraryVolume?.FreeFiller();
        _workspace.ConfigVolume?.FreeFiller();
        if (_workspace.LibraryVolume is { IsMounted: false })
        {
            _workspace.LibraryVolume.Reattach();
        }
    }

    public void Dispose()
    {
        _deniedFolder?.Dispose();
        _deniedFolder = null;
    }

    /// <summary>
    /// Runs a static entry point inside Maki.FaultChild so ProcessDeath truly SIGKILLs a child process.
    /// </summary>
    public static async Task<ChildRunResult> RunChildProcessAsync(
        FaultWorkspace workspace,
        Type scenarioType,
        string methodName,
        int cutStep,
        string scenarioArgJson,
        TimeSpan? timeout = null)
    {
        var baseDir = AppContext.BaseDirectory;
        var faultChildDll = Path.Combine(baseDir, "Maki.FaultChild.dll");
        var testAssemblyDll = scenarioType.Assembly.Location;
        var depsJson = Path.ChangeExtension(testAssemblyDll, ".deps.json");
        var runtimeConfigJson = Path.ChangeExtension(testAssemblyDll, ".runtimeconfig.json");

        if (!File.Exists(faultChildDll))
        {
            throw new FileNotFoundException($"Maki.FaultChild.dll not found at {faultChildDll}");
        }

        var markerFile = Path.Combine(workspace.RootDir, $"fault-hit-{cutStep}.json");
        if (File.Exists(markerFile))
        {
            File.Delete(markerFile);
        }

        var payloadFile = Path.Combine(workspace.RootDir, $"fault-payload-{cutStep}.json");
        await File.WriteAllTextAsync(payloadFile, scenarioArgJson);

        var dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var psi = new ProcessStartInfo(dotnetHost)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["MAKI_POST_STARTUP_TRIM"] = "0";
        psi.Environment["MAKI_STARTUP_SEQUENCE"] = "0";

        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add("--depsfile");
        psi.ArgumentList.Add(depsJson);
        psi.ArgumentList.Add("--runtimeconfig");
        psi.ArgumentList.Add(runtimeConfigJson);
        psi.ArgumentList.Add(faultChildDll);
        psi.ArgumentList.Add(testAssemblyDll);
        psi.ArgumentList.Add(scenarioType.FullName!);
        psi.ArgumentList.Add(methodName);
        psi.ArgumentList.Add(workspace.RootDir);
        psi.ArgumentList.Add(workspace.ConfigDir);
        psi.ArgumentList.Add(workspace.LibraryDir);
        psi.ArgumentList.Add(workspace.SecondaryLibraryDir);
        psi.ArgumentList.Add(workspace.ExternalDir);
        psi.ArgumentList.Add(cutStep.ToString());
        psi.ArgumentList.Add(markerFile);
        psi.ArgumentList.Add(payloadFile);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start Maki.FaultChild process.");

        var stderrTask = proc.StandardError.ReadToEndAsync();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();

        var waitLimit = timeout ?? TimeSpan.FromSeconds(60);
        using var cts = new CancellationTokenSource(waitLimit);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Maki.FaultChild timed out after {waitLimit.TotalSeconds:0}s at step {cutStep}.");
        }

        var stderr = await stderrTask;
        _ = await stdoutTask;

        if (File.Exists(markerFile))
        {
            var hit = JsonSerializer.Deserialize<ChildFaultHit>(await File.ReadAllTextAsync(markerFile));
            if (hit is not null)
            {
                return new ChildRunResult(true, hit.StepName, hit.StepsSeen, proc.ExitCode, stderr);
            }
        }

        return new ChildRunResult(false, null, [], proc.ExitCode, stderr);
    }
}

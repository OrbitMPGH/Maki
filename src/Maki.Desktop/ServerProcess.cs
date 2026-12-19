using System.Diagnostics;

namespace Maki.Desktop;

// Runs Maki.Api as a windowless child; closing its stdin signals clean shutdown (DesktopParentWatcher).
internal sealed class ServerProcess
{
    public const int RestartExitCode = 10;
    public const int ApplyUpdateExitCode = 11;

    private Process? _process;

    public event Action<int>? Exited;

    public bool IsRunning
    {
        get
        {
            try { return _process is { HasExited: false }; }
            catch (InvalidOperationException) { return false; }
        }
    }

    public void Start()
    {
        var executable = DesktopPaths.ServerExecutable;
        var start = executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo("dotnet") { ArgumentList = { executable } }
            : new ProcessStartInfo(executable);
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        start.Environment["MAKI_CONFIG_DIR"] = DesktopPaths.ConfigDir;
        start.Environment["MAKI_RUNTIME"] = "desktop";
        start.Environment["MAKI_DESKTOP_PARENT"] = "1";

        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.Exited += (_, _) =>
        {
            var code = process.ExitCode;
            Interlocked.CompareExchange(ref _process, null, process);
            process.Dispose();
            Exited?.Invoke(code);
        };
        process.Start();
        _process = process;
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        if (_process is not { } process) return;
        try
        {
            if (process.HasExited) return;
            process.StandardInput.Close();
            using var wait = new CancellationTokenSource(timeout);
            try { await process.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); }
        }
        catch (InvalidOperationException) { }
    }
}

namespace Maki.Core.Import;

internal static class SevenZipProcess {
    internal const int MaxStdoutChars = 16 * 1024 * 1024;
    const int MaxCapturedStderrChars = 64 * 1024;
    const int KillWaitMilliseconds = 5000;
    static readonly TimeSpan OutputDrainTimeout = Secs(10);
    static readonly TimeSpan CancelDrainTimeout = Secs(2);
    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    internal static Action<int>? OnStartedForTests { get; set; }
    internal record Result(int ExitCode, string Stdout, string Stderr, bool OutputTruncated);
    internal static Result RunCapture(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        using var process = Start(executablePath, arguments);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxStdoutChars);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedStderrChars);
        WaitForExitOrThrow(process, arguments[0], timeout, ct, stdoutTask, stderrTask);
        if (!Task.WaitAll([stdoutTask, stderrTask], OutputDrainTimeout))
            return new Result(process.ExitCode, "", "", OutputTruncated: true);
        return new Result(process.ExitCode, stdoutTask.Result.Text, stderrTask.Result.Text, stdoutTask.Result.Truncated);
    }

    internal static (int ExitCode, string Stderr, bool OutputTruncated) RunStreamStdout(
        string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, Func<string, bool> onLine) {
        ct.ThrowIfCancellationRequested();
        using var process = Start(executablePath, arguments);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedStderrChars);
        var stdoutTask = Task.Run(() => {
            var charsRead = 0L;
            while (process.StandardOutput.ReadLine() is { } line) {
                charsRead += line.Length + 1;
                if (charsRead > MaxStdoutChars || !onLine(line)) {
                    TryKillTree(process);
                    return true;
                }
            }
            return false;
        });
        WaitForExitOrThrow(process, arguments[0], timeout, ct, stdoutTask, stderrTask);
        return Task.WaitAll([stdoutTask, stderrTask], OutputDrainTimeout)
            ? (process.ExitCode, stderrTask.Result.Text, stdoutTask.Result)
            : (process.ExitCode, "", true);
    }

    static Process Start(string executablePath, IReadOnlyList<string> arguments) {
        var psi = new ProcessStartInfo(executablePath) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Utf8NoBom, StandardErrorEncoding = Utf8NoBom};
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {executablePath}");
        if (OperatingSystem.IsWindows()) WindowsChildJob.Assign(process);

        process.StandardInput.Close();
        OnStartedForTests?.Invoke(process.Id);
        return process;
    }

    static void WaitForExitOrThrow(Process process, string command, TimeSpan timeout, CancellationToken ct, Task stdoutTask, Task stderrTask) {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try { process.WaitForExitAsync(linkedCts.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) {
            TryKillTree(process);
            try { Task.WaitAll([stdoutTask, stderrTask], CancelDrainTimeout); } catch { }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new TimeoutException($"7-Zip timed out after {timeout.TotalSeconds:F0} s while running '{command}'");
        }
    }

    static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int maxChars) {
        var sb = new StringBuilder();
        var buf = new char[4096];
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
            if (sb.Length < maxChars) {
                var take = Min(read, maxChars - sb.Length);
                sb.Append(buf, 0, take);
                if (take < read) truncated = true;
            } else truncated = true;
        return (sb.ToString(), truncated);
    }

    static void TryKillTree(Process process) {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(KillWaitMilliseconds); } } catch { }
    }
}

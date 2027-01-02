using System.Diagnostics;
using System.Text;

namespace Maki.Core.Import;

/// <summary>
/// Runs a 7-Zip child with stdin closed, bounded output capture, a timeout, cancellation that kills
/// the whole tree, and (on Windows) a kill-on-close job so a hard kill of Maki takes the child too.
/// </summary>
internal static class SevenZipProcess
{
    /// <summary>Stdout cap in UTF-16 characters, newlines included; past it the child is killed.</summary>
    internal const int MaxStdoutChars = 16 * 1024 * 1024;

    private const int MaxCapturedStderrChars = 64 * 1024;
    private const int KillWaitMilliseconds = 5000;

    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CancelDrainTimeout = TimeSpan.FromSeconds(2);

    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Test hook called right after a child process starts, for in-flight cancellation tests.</summary>
    internal static Action<int>? OnStartedForTests { get; set; }

    internal sealed record Result(int ExitCode, string Stdout, string Stderr, bool OutputTruncated);

    internal static Result RunCapture(
        string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var process = Start(executablePath, arguments);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxStdoutChars);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedStderrChars);

        WaitForExitOrThrow(process, arguments[0], timeout, ct, stdoutTask, stderrTask);

        if (!Task.WaitAll([stdoutTask, stderrTask], OutputDrainTimeout))
        {
            return new Result(process.ExitCode, string.Empty, string.Empty, OutputTruncated: true);
        }

        var (stdout, outTruncated) = stdoutTask.Result;
        var (stderr, _) = stderrTask.Result;
        return new Result(process.ExitCode, stdout, stderr, outTruncated);
    }

    /// <summary>
    /// Feeds stdout to <paramref name="onLine"/> line by line instead of buffering it. The child is
    /// killed and the output reported truncated once <see cref="MaxStdoutChars"/> is passed or
    /// <paramref name="onLine"/> returns false.
    /// </summary>
    internal static (int ExitCode, string Stderr, bool OutputTruncated) RunStreamStdout(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct,
        Func<string, bool> onLine)
    {
        ct.ThrowIfCancellationRequested();

        using var process = Start(executablePath, arguments);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedStderrChars);
        var stdoutTask = Task.Run(() =>
        {
            var charsRead = 0L;
            string? line;
            while ((line = process.StandardOutput.ReadLine()) is not null)
            {
                charsRead += line.Length + 1;
                if (charsRead > MaxStdoutChars)
                {
                    TryKillTree(process);
                    return true;
                }

                if (!onLine(line))
                {
                    TryKillTree(process);
                    return true;
                }
            }

            return false;
        });

        WaitForExitOrThrow(process, arguments[0], timeout, ct, stdoutTask, stderrTask);

        if (!Task.WaitAll([stdoutTask, stderrTask], OutputDrainTimeout))
        {
            return (process.ExitCode, string.Empty, true);
        }

        var truncated = stdoutTask.Result;
        var (stderr, _) = stderrTask.Result;
        return (process.ExitCode, stderr, truncated);
    }

    private static Process Start(string executablePath, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {executablePath}");

        if (OperatingSystem.IsWindows())
        {
            WindowsChildJob.Assign(process);
        }

        // Close stdin immediately so 7-Zip can never block waiting for interactive prompts.
        process.StandardInput.Close();
        OnStartedForTests?.Invoke(process.Id);
        return process;
    }

    private static void WaitForExitOrThrow(
        Process process, string command, TimeSpan timeout, CancellationToken ct, Task stdoutTask, Task stderrTask)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            // A process that already ended satisfies the wait whatever the token says.
            linkedCts.Token.ThrowIfCancellationRequested();
            process.WaitForExitAsync(linkedCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            DrainQuietly(stdoutTask, stderrTask);

            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            throw new TimeoutException(
                $"7-Zip timed out after {timeout.TotalSeconds:F0} s while running '{command}'");
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buf = new char[4096];
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
        {
            if (sb.Length < maxChars)
            {
                var take = Math.Min(read, maxChars - sb.Length);
                sb.Append(buf, 0, take);
                if (take < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        return (sb.ToString(), truncated);
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(KillWaitMilliseconds);
            }
        }
        catch
        {
        }
    }

    private static void DrainQuietly(Task stdoutTask, Task stderrTask)
    {
        try
        {
            Task.WaitAll([stdoutTask, stderrTask], CancelDrainTimeout);
        }
        catch
        {
        }
    }
}

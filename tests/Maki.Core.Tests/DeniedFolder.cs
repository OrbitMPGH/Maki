using System.Diagnostics;

namespace Maki.Core.Tests;

/// <summary>Takes the right to list a folder away from the user running the tests, until disposed.</summary>
internal sealed class DeniedFolder : IDisposable
{
    private readonly string _path;
    private bool _open;

    private DeniedFolder(string path) => _path = path;

    /// <summary>Null when the host would not do it, or the user reads everything anyway (root).</summary>
    public static DeniedFolder? TryCreate(string path)
    {
        var denied = new DeniedFolder(path);
        if (OperatingSystem.IsWindows())
        {
            Icacls(path, "/deny", $"{Environment.UserName}:(OI)(CI)(RX)");
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }

        try
        {
            Directory.GetFiles(path);
            denied.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return denied;
        }
    }

    public void Dispose()
    {
        if (_open)
        {
            return;
        }

        _open = true;
        if (OperatingSystem.IsWindows())
        {
            Icacls(_path, "/remove:d", Environment.UserName);
        }
        else
        {
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void Icacls(params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo("icacls", args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
    }
}

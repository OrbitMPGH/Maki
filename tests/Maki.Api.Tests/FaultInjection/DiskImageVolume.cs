using System.Collections.Concurrent;
using System.Diagnostics;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>Skips a test on non-macOS hosts where hdiutil disk images are unavailable.</summary>
public sealed class MacOsFactAttribute : FactAttribute
{
    public MacOsFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "Requires macOS hdiutil disk images.";
        }
    }
}

/// <summary>
/// A small macOS HFS+ disk image attached via hdiutil (no sudo) to trigger real kernel ENOSPC
/// and sudden share detach/reattach. Always detaches and deletes its image on Dispose and on process exit.
/// </summary>
internal sealed class DiskImageVolume : IDisposable
{
    private static readonly ConcurrentDictionary<string, byte> ActiveMounts = new(StringComparer.Ordinal);
    private static int _exitHookRegistered;

    private readonly string _dmgPath;
    private readonly List<string> _fillerFiles = [];
    private bool _mounted;
    private bool _disposed;

    public string MountPoint { get; }
    public bool IsMounted => _mounted;

    private DiskImageVolume(string dmgPath, string mountPoint)
    {
        _dmgPath = dmgPath;
        MountPoint = mountPoint;
        _mounted = true;
        ActiveMounts[mountPoint] = 0;
        EnsureExitHook();
    }

    public static DiskImageVolume Create(string parentDir, string label, int sizeMb = 6)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("DiskImageVolume requires macOS hdiutil.");
        }

        Directory.CreateDirectory(parentDir);
        var id = Guid.NewGuid().ToString("N")[..8];
        var dmgPath = Path.Combine(parentDir, $"{label}-{id}.dmg");
        var mountPoint = Path.Combine(parentDir, $"{label}-mnt-{id}");
        Directory.CreateDirectory(mountPoint);

        RunHdiutil(["create", "-size", $"{sizeMb}m", "-fs", "HFS+", "-volname", $"Maki{id}", dmgPath]);
        try
        {
            RunHdiutil(["attach", dmgPath, "-mountpoint", mountPoint, "-nobrowse"]);
        }
        catch
        {
            TryDeleteFile(dmgPath);
            TryDeleteDir(mountPoint);
            throw;
        }

        return new DiskImageVolume(dmgPath, mountPoint);
    }

    /// <summary>
    /// Fills the mounted volume until the kernel returns ENOSPC, leaving ~0 bytes free.
    /// Returns total filler bytes written. Never throws ENOSPC itself.
    /// </summary>
    public long FillToCapacity(int reserveBytes = 0)
    {
        var fillerPath = Path.Combine(MountPoint, $".maki-fill-{Guid.NewGuid():N}.bin");
        long written = 0;

        FileStream? fs = null;
        try
        {
            fs = new FileStream(fillerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            _fillerFiles.Add(fillerPath);

            int[] chunkSizes = [262_144, 65_536, 16_384, 4096, 512, 64, 1];
            foreach (var size in chunkSizes)
            {
                var buf = new byte[size];
                while (true)
                {
                    try
                    {
                        fs.Write(buf, 0, buf.Length);
                        fs.Flush(flushToDisk: true);
                        written += buf.Length;
                    }
                    catch (IOException)
                    {
                        break;
                    }
                }
            }

            if (reserveBytes > 0 && written > reserveBytes)
            {
                fs.SetLength(written - reserveBytes);
                fs.Flush(flushToDisk: true);
                written -= reserveBytes;
            }
        }
        catch (IOException)
        {
            // Volume is already completely full.
        }
        finally
        {
            if (fs is not null)
            {
                try { fs.Dispose(); } catch (IOException) { }
            }
        }

        return written;
    }

    /// <summary>Removes all filler files so subsequent recovery/retry has disk space.</summary>
    public void FreeFiller()
    {
        for (var i = _fillerFiles.Count - 1; i >= 0; i--)
        {
            TryDeleteFile(_fillerFiles[i]);
            _fillerFiles.RemoveAt(i);
        }
    }

    /// <summary>Simulates sudden share loss by force-detaching the volume.</summary>
    public void ForceDetach()
    {
        if (!_mounted)
        {
            return;
        }

        RunHdiutil(["detach", MountPoint, "-force"]);
        _mounted = false;
        ActiveMounts.TryRemove(MountPoint, out _);
    }

    /// <summary>Brings the detached share back at the same mount point.</summary>
    public void Reattach()
    {
        if (_mounted)
        {
            return;
        }

        Directory.CreateDirectory(MountPoint);
        RunHdiutil(["attach", _dmgPath, "-mountpoint", MountPoint, "-nobrowse"]);
        _mounted = true;
        ActiveMounts[MountPoint] = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (_mounted)
            {
                FreeFiller();
                TryDetach(MountPoint);
                _mounted = false;
            }
        }
        finally
        {
            ActiveMounts.TryRemove(MountPoint, out _);
            TryDeleteFile(_dmgPath);
            TryDeleteDir(MountPoint);
        }
    }

    private static void EnsureExitHook()
    {
        if (Interlocked.Exchange(ref _exitHookRegistered, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var mount in ActiveMounts.Keys)
            {
                TryDetach(mount);
            }
        };
    }

    private static void TryDetach(string mountPoint)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("hdiutil")
            {
                ArgumentList = { "detach", mountPoint, "-force" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            proc?.WaitForExit(10_000);
        }
        catch
        {
        }
    }

    private static void RunHdiutil(string[] args)
    {
        var psi = new ProcessStartInfo("hdiutil")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start hdiutil.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(30_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"hdiutil {string.Join(' ', args)} timed out.");
        }

        if (proc.ExitCode != 0)
        {
            throw new IOException($"hdiutil {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}

using System.Runtime.InteropServices;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Lets short requests go before long computing. OpenVINO's compute threads keep every core busy for as long as
/// pages are being enhanced, and at the normal priority each short request waited in line with them.
/// </summary>
internal static class ComputeThreadPriority
{
    /// <summary>
    /// About a third of the normal share when a core is contested. Lower levels cost enhancing more of its speed
    /// next to another busy program.
    /// </summary>
    private const int Nice = 5;

    /// <summary>
    /// Lowers the calling thread, and every native thread it creates from now on, by a few steps. With nothing
    /// else to run it is as fast as before. A thread cannot be raised again without extra rights, and what it
    /// creates inherits this, so it is only for a thread that starts compute threads and then ends: never for a
    /// pool thread, nor for one that could start libvips' or the runtime's threads.
    /// Linux only; elsewhere, and where the system refuses, nothing changes.
    /// </summary>
    public static void YieldToRequests()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            // On Linux "process 0" is the calling thread alone.
            _ = SetPriority(0, 0, Nice);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [DllImport("libc", EntryPoint = "setpriority")]
    private static extern int SetPriority(int which, uint who, int nice);
}

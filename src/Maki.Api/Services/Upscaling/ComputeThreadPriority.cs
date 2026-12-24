using System.Runtime.InteropServices;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Lets short requests go before long computing. OpenVINO's compute threads keep every core busy for as long as
/// pages are being enhanced, and at the normal priority each short request waited in line with them.
/// </summary>
internal static class ComputeThreadPriority
{
    /// <summary>
    /// Steps below whatever Maki itself runs at: about a quarter of a core that one other thread wants too, where
    /// it was half. More steps cost enhancing more of its speed next to another busy program.
    /// </summary>
    private const int Steps = 5;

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
            // Relative, so it is right too where Maki was started at a lower priority. On Linux it changes the
            // calling thread alone.
            _ = Nice(Steps);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [DllImport("libc", EntryPoint = "nice")]
    private static extern int Nice(int increment);
}

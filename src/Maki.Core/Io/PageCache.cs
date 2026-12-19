namespace Maki.Core.Io;

/// <summary>Hints Linux (POSIX_FADV_DONTNEED) to drop page-cache entries after one-shot linear scans.</summary>
public static class PageCache
{
    public const string DisableVariable = "MAKI_DROP_SCAN_CACHE";
    public const long WriteWindowBytes = 64L * 1024 * 1024;
    private const int DontNeed = 4;

    [DllImport("libc", EntryPoint = "posix_fadvise")]
    private static extern int PosixFadvise(int fd, long offset, long length, int advice);

    private static readonly bool Enabled =
        OperatingSystem.IsLinux() &&
        !string.Equals(Environment.GetEnvironmentVariable(DisableVariable), "0", StringComparison.Ordinal);

    public static async Task CopyDroppingWrittenAsync(
        Stream source, FileStream destination, CancellationToken ct, long window = WriteWindowBytes)
    {
        if (!Enabled)
        {
            await source.CopyToAsync(destination, ct);
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long written = 0, dropped = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(), ct)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                written += read;
                if (written - dropped >= window)
                {
                    // Dirty pages cannot be dropped until flushed to disk.
                    destination.Flush(flushToDisk: true);
                    Advise(destination, dropped, written - dropped);
                    dropped = written;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void Advise(FileStream file, long offset, long length)
    {
        try { PosixFadvise((int)file.SafeFileHandle.DangerousGetHandle(), offset, length, DontNeed); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static void DropAfterScan(string path)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(path)) return;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            PosixFadvise((int)handle.DangerousGetHandle(), 0, 0, DontNeed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException) { }
    }
}

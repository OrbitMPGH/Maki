using System.Globalization;
using Maki.Api.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maki.Api.Logging;

/// <summary>
/// The parts of a built logging pipeline that can change while Maki runs: the level, the framework
/// floors that follow it, the request logging mode, and the main log file's size and retention.
/// The settings log card applies changes here and writes the same values to <c>config.json</c>.
/// </summary>
public sealed class LogRuntime
{
    private readonly AppPaths paths;
    private readonly Lock gate = new();
    private LoggingOptions options;

    internal LogRuntime(AppPaths paths, LoggingOptions options)
    {
        this.paths = paths;
        this.options = options;
        Level = new LoggingLevelSwitch(options.Level);
        FrameworkFloor = new LoggingLevelSwitch(FloorFor(options.Level));
        File = new SwappableSink(BuildFileLogger(paths, options));
    }

    public LoggingOptions Options => Volatile.Read(ref options);

    internal LoggingLevelSwitch Level { get; }

    /// <summary>
    /// The level the noisy framework categories run at: Warning, or the configured level when that
    /// is stricter, so raising the level to Error also quiets them.
    /// </summary>
    internal LoggingLevelSwitch FrameworkFloor { get; }

    internal SwappableSink File { get; }

    /// <summary>
    /// Applies <paramref name="next"/>. A file sink that cannot be rebuilt throws after the previous
    /// one has been restored, and nothing else changes.
    /// </summary>
    public void Apply(LoggingOptions next)
    {
        lock (gate)
        {
            var previous = options;
            if (previous.FileSizeMb != next.FileSizeMb || previous.RetainedFiles != next.RetainedFiles)
            {
                File.Swap(() => BuildFileLogger(paths, next), () => BuildFileLogger(paths, previous));
                if (next.RetainedFiles < previous.RetainedFiles)
                {
                    TrimRetained(next.RetainedFiles);
                }
            }

            Level.MinimumLevel = next.Level;
            FrameworkFloor.MinimumLevel = FloorFor(next.Level);
            Volatile.Write(ref options, next);
        }
    }

    /// <summary>
    /// Serilog applies retention when it opens a file, which it does on the next event. On a quiet
    /// instance that can be hours away, so a lowered limit is applied here as well.
    /// </summary>
    private void TrimRetained(int retained)
    {
        if (!Directory.Exists(paths.LogDir))
        {
            return;
        }

        var surplus = new DirectoryInfo(paths.LogDir)
            .EnumerateFiles(MakiLogging.MainLogPrefix + "*.log")
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(retained);
        foreach (var file in surplus)
        {
            try
            {
                file.Delete();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static LogEventLevel FloorFor(LogEventLevel level) =>
        level > LogEventLevel.Warning ? level : LogEventLevel.Warning;

    private static Logger BuildFileLogger(AppPaths paths, LoggingOptions options) =>
        new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.File(
                Path.Combine(paths.LogDir, MakiLogging.MainLogPrefix + ".log"),
                outputTemplate: MakiLogging.FileTemplate,

                // The time separator in HH:mm:ss is the culture's: a Finnish host writes 01.00.05,
                // and LogFiles parses the invariant shape back.
                formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day,

                // Rolling by day alone caps nothing. A source that starts failing, or Debug left on
                // overnight, writes until the disk is full; the size limit turns that into a rolled
                // segment that retention can then reclaim.
                fileSizeLimitBytes: options.FileSizeMb * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: options.RetainedFiles)
            .CreateLogger();
}

/// <summary>
/// Forwards to a logger that can be replaced, so a new file size or retention limit takes effect
/// without rebuilding the whole pipeline. Opening the replacement applies its retention at once.
/// </summary>
internal sealed class SwappableSink(Logger inner) : ILogEventSink, IDisposable
{
    private readonly Lock gate = new();
    private Logger current = inner;
    private bool disposed;

    public void Emit(LogEvent logEvent)
    {
        lock (gate)
        {
            if (!disposed)
            {
                current.Write(logEvent);
            }
        }
    }

    /// <summary>
    /// Closes the current file before the replacement opens it: two writers on one path would make
    /// the second roll to a new segment. If the replacement cannot be built, the fallback is opened
    /// instead and the failure rethrown.
    /// </summary>
    public void Swap(Func<Logger> next, Func<Logger> fallback)
    {
        lock (gate)
        {
            // Disposed with the pipeline at shutdown: a late save must not open a file nobody closes.
            if (disposed)
            {
                return;
            }

            current.Dispose();
            try
            {
                current = next();
            }
            catch
            {
                current = fallback();
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            current.Dispose();
        }
    }
}

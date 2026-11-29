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

    public void Apply(LoggingOptions next)
    {
        lock (gate)
        {
            var previous = options;
            Level.MinimumLevel = next.Level;
            FrameworkFloor.MinimumLevel = FloorFor(next.Level);
            if (previous.FileSizeMb != next.FileSizeMb || previous.RetainedFiles != next.RetainedFiles)
            {
                File.Swap(() => BuildFileLogger(paths, next));
            }

            Volatile.Write(ref options, next);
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

    public void Emit(LogEvent logEvent)
    {
        lock (gate)
        {
            current.Write(logEvent);
        }
    }

    /// <summary>
    /// Closes the current file before the replacement opens it: two writers on one path would make
    /// the second roll to a new segment.
    /// </summary>
    public void Swap(Func<Logger> next)
    {
        lock (gate)
        {
            current.Dispose();
            current = next();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            current.Dispose();
        }
    }
}

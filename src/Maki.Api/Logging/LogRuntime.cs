using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maki.Api.Logging;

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
    internal LoggingLevelSwitch FrameworkFloor { get; }
    internal SwappableSink File { get; }

    public void Apply(LoggingOptions next)
    {
        lock (gate)
        {
            var previous = options;
            if (previous.FileSizeMb != next.FileSizeMb || previous.RetainedFiles != next.RetainedFiles)
            {
                File.Swap(() => BuildFileLogger(paths, next), () => BuildFileLogger(paths, previous));
                if (next.RetainedFiles < previous.RetainedFiles) TrimRetained(next.RetainedFiles);
            }

            Level.MinimumLevel = next.Level;
            FrameworkFloor.MinimumLevel = FloorFor(next.Level);
            Volatile.Write(ref options, next);
        }
    }

    private void TrimRetained(int retained)
    {
        if (!Directory.Exists(paths.LogDir)) return;
        var surplus = new DirectoryInfo(paths.LogDir)
            .EnumerateFiles(MakiLogging.MainLogPrefix + "*.log")
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(retained);
        foreach (var file in surplus)
        {
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
                formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: options.FileSizeMb * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: options.RetainedFiles)
            .CreateLogger();
}

internal sealed class SwappableSink(Logger inner) : ILogEventSink, IDisposable
{
    private readonly Lock gate = new();
    private Logger current = inner;
    private bool disposed;

    public void Emit(LogEvent logEvent)
    {
        lock (gate)
        {
            if (!disposed) current.Write(logEvent);
        }
    }

    public void Swap(Func<Logger> next, Func<Logger> fallback)
    {
        lock (gate)
        {
            if (disposed) return;
            current.Dispose();
            try { current = next(); }
            catch { current = fallback(); throw; }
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

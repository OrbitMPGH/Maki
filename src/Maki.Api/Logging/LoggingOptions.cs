using Serilog.Events;

namespace Maki.Api.Logging;

public enum HttpRequestLogMode { Off, Minimal, Full }

public sealed record LoggingOptions(
    LogEventLevel Level,
    HttpRequestLogMode HttpRequests,
    int SlowRequestMs,
    int FileSizeMb,
    int RetainedFiles,
    bool AccessLog = false)
{
    public static LoggingOptions Defaults { get; } = new(
        LogEventLevel.Information, HttpRequestLogMode.Minimal, SlowRequestMs: 1000, FileSizeMb: 20, RetainedFiles: 7);

    public static LoggingOptions From(ConfigFile config) => new(
        Enum.TryParse<LogEventLevel>(config.LogLevel, ignoreCase: true, out var level) ? level : Defaults.Level,
        Enum.TryParse<HttpRequestLogMode>(config.HttpRequestLogging, ignoreCase: true, out var mode) ? mode : Defaults.HttpRequests,
        config.SlowRequestMs > 0 ? config.SlowRequestMs : Defaults.SlowRequestMs,
        Math.Clamp(config.LogFileSizeMb, 1, 1024),
        Math.Clamp(config.RetainedLogFiles, 1, 365),
        config.AccessLog);
}

using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Maki.Api.Logging;

public static class MakiLogging
{
    internal const string MainLogPrefix = "maki-";
    internal const string FileTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Component}: {Message:lj}{NewLine}{Exception}";
    private const string ConsoleTemplate = "[{Timestamp:HH:mm:ss} {Level:u3}] {Component}: {Message:lj}{NewLine}{Exception}";

    private static Logger? bootstrapLogger;
    public static LogRuntime? Current { get; private set; }

    public static void Bootstrap(AppPaths paths)
    {
        var logger = Build(new LogRuntime(paths, LoggingOptions.Defaults));
        bootstrapLogger = logger;
        Log.Logger = logger;
    }

    public static LogRuntime Configure(AppPaths paths, LoggingOptions options)
    {
        var runtime = new LogRuntime(paths, options);
        Log.Logger = Build(runtime);
        Current = runtime;
        Interlocked.Exchange(ref bootstrapLogger, null)?.Dispose();
        return runtime;
    }

    public static Microsoft.Extensions.Logging.ILogger CreateLogger(string category) =>
        new SerilogLoggerFactory(Log.Logger).CreateLogger(category);

    /// <summary>Drops OPDS request lines (token in path) and successful log-viewer polls.</summary>
    internal static bool IsDroppedRequest(LogEvent e)
    {
        if (!e.Properties.TryGetValue("SourceContext", out var source)
            || source is not ScalarValue { Value: ComponentEnricher.RequestLoggingContext }
            || !e.Properties.TryGetValue("RequestPath", out var pathValue)
            || pathValue is not ScalarValue { Value: string requestPath })
            return false;

        var path = new PathString(requestPath);
        if (path.StartsWithSegments(HttpRequestLogPolicy.OpdsPrefix, StringComparison.OrdinalIgnoreCase))
            return true;

        return path.StartsWithSegments("/api/v1/logs", StringComparison.OrdinalIgnoreCase)
            && e.Properties.TryGetValue("RequestMethod", out var method) && method is ScalarValue { Value: string verb }
            && (HttpMethods.IsGet(verb) || HttpMethods.IsHead(verb))
            && e.Properties.TryGetValue("StatusCode", out var status) && status is ScalarValue { Value: int code }
            && code < 400;
    }

    private static bool IsKnownBenign(LogEvent e)
    {
        if (e.Level != LogEventLevel.Warning
            || !e.Properties.TryGetValue("SourceContext", out var source)
            || source is not ScalarValue { Value: string category })
            return false;

        var template = e.MessageTemplate.Text;
        return category switch
        {
            "Microsoft.EntityFrameworkCore.Migrations" =>
                template.Contains("cannot be executed in a transaction", StringComparison.Ordinal) ||
                template.Contains("while a rebuild of table", StringComparison.Ordinal),
            "Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager" =>
                template.Contains("No XML encryptor configured", StringComparison.Ordinal),
            _ => false,
        };
    }

    public static Logger BuildAccessLog(AppPaths paths, LoggingOptions options) =>
        new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(paths.LogDir, "access-.log"),
                outputTemplate: "{Message:l}{NewLine}",
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: options.FileSizeMb * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: options.RetainedFiles)
            .CreateLogger();

    private static Logger Build(LogRuntime runtime) =>
        new LoggerConfiguration()
            .MinimumLevel.ControlledBy(runtime.Level)
            .MinimumLevel.Override("Microsoft.AspNetCore", runtime.FrameworkFloor)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", runtime.FrameworkFloor)
            .MinimumLevel.Override("System.Net.Http.HttpClient", runtime.FrameworkFloor)
            .MinimumLevel.Override("Quartz", runtime.FrameworkFloor)
            .Filter.ByExcluding(IsKnownBenign)
            .Filter.ByExcluding(IsDroppedRequest)
            .Enrich.With<ComponentEnricher>()
            .Enrich.With<ControlCharacterEnricher>()
            .WriteTo.Console(outputTemplate: ConsoleTemplate, formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.Sink(runtime.File)
            .WriteTo.Sink(LogBuffer.Shared)
            .CreateLogger();
}

internal sealed class ComponentEnricher : ILogEventEnricher
{
    internal const string RequestLoggingContext = "Serilog.AspNetCore.RequestLoggingMiddleware";

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory factory)
    {
        var component = "Maki";
        if (logEvent.Properties.TryGetValue("SourceContext", out var value)
            && value is ScalarValue { Value: string context } && context.Length > 0)
        {
            component = context == RequestLoggingContext
                ? "Http"
                : context.LastIndexOf('.') is >= 0 and var dot && dot < context.Length - 1
                    ? context[(dot + 1)..]
                    : context;
        }
        logEvent.AddPropertyIfAbsent(factory.CreateProperty("Component", component));
    }
}

/// <summary>Escapes control characters in string properties to prevent log line injection.</summary>
internal sealed class ControlCharacterEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory factory)
    {
        List<LogEventProperty>? replaced = null;
        foreach (var (name, value) in logEvent.Properties)
        {
            if (value is ScalarValue { Value: string text } && text.Any(c => char.IsControl(c) && c != '\t'))
                (replaced ??= []).Add(new LogEventProperty(name, new ScalarValue(Escape(text))));
        }

        if (replaced is null) return;
        foreach (var property in replaced) logEvent.AddOrUpdateProperty(property);
    }

    internal static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c == '\r') escaped.Append(@"\r");
            else if (c == '\n') escaped.Append(@"\n");
            else if (c == '\t') escaped.Append(c);
            else if (char.IsControl(c)) escaped.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else escaped.Append(c);
        }
        return escaped.ToString();
    }
}

using Maki.Api.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Maki.Api.Logging;

/// <summary>
/// Owns the logging pipeline: levels, per-category noise floors, sinks and output shape.
/// <para>
/// Everything in Maki logs through <c>ILogger&lt;T&gt;</c>. This is the one place that decides what
/// happens to those events, so tuning what the log contains never means touching a call site.
/// </para>
/// </summary>
public static class MakiLogging
{
    internal const string MainLogPrefix = "maki-";

    internal const string FileTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Component}: {Message:lj}{NewLine}{Exception}";

    private const string ConsoleTemplate =
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Component}: {Message:lj}{NewLine}{Exception}";

    /// <summary>
    /// The logger <see cref="Bootstrap"/> created, held so <see cref="Configure"/> can dispose that
    /// one specifically rather than calling <c>Log.CloseAndFlush</c>. The static <c>Log.Logger</c>
    /// is process-wide, and the host is booted more than once per process under
    /// <c>WebApplicationFactory</c>; closing whatever happens to be installed would close another
    /// boot's logger and take its file handle with it.
    /// </summary>
    private static Logger? bootstrapLogger;

    /// <summary>The live controls of the pipeline <see cref="Configure"/> built last.</summary>
    public static LogRuntime? Current { get; private set; }

    /// <summary>
    /// Brings the logger up on defaults, before <c>config.json</c> can be read.
    /// <para>
    /// A restore is applied ahead of anything reading config (see <see cref="RestoreBootstrap"/>),
    /// and it can replace config.json itself, so the configured level is not knowable yet. Rather
    /// than let that stretch of startup write to the console by hand and vanish from the file, it
    /// runs against this logger and <see cref="Configure"/> rebuilds the pipeline immediately after.
    /// </para>
    /// </summary>
    public static void Bootstrap(AppPaths paths)
    {
        var logger = Build(new LogRuntime(paths, LoggingOptions.Defaults));
        bootstrapLogger = logger;
        Log.Logger = logger;
    }

    /// <summary>Rebuilds the pipeline against the configured options, releasing the bootstrap one.</summary>
    public static LogRuntime Configure(AppPaths paths, LoggingOptions options)
    {
        // Install the replacement before releasing the old one so nothing logging concurrently
        // writes into a disposed sink.
        var runtime = new LogRuntime(paths, options);
        Log.Logger = Build(runtime);
        Current = runtime;

        var previous = Interlocked.Exchange(ref bootstrapLogger, null);
        previous?.Dispose();
        return runtime;
    }

    /// <summary>
    /// An <c>ILogger</c> for code that runs before the host, and therefore before DI, exists.
    /// Startup work logs under a real category this way instead of through Serilog's static
    /// <c>Log</c>, which produces events with no source at all.
    /// </summary>
    public static Microsoft.Extensions.Logging.ILogger CreateLogger(string category) =>
        new SerilogLoggerFactory(Log.Logger).CreateLogger(category);

    /// <summary>
    /// Request lines no level should keep. OPDS carries its token in the path, so its request line
    /// never reaches a sink, whatever the level (the policy alone only demotes it to Verbose, which
    /// the level can be set to). The settings log viewer polls every two seconds, so its successful
    /// reads are dropped too, or each poll would add a line to the log it is showing; its writes and
    /// failures still log. Only the request logging middleware's own event is matched: every event
    /// logged during a request carries <c>RequestPath</c> from the hosting scope.
    /// </summary>
    internal static bool IsDroppedRequest(LogEvent e)
    {
        if (!e.Properties.TryGetValue("SourceContext", out var source)
            || source is not ScalarValue { Value: ComponentEnricher.RequestLoggingContext }
            || !e.Properties.TryGetValue("RequestPath", out var pathValue)
            || pathValue is not ScalarValue { Value: string requestPath })
        {
            return false;
        }

        var path = new PathString(requestPath);
        if (path.StartsWithSegments(HttpRequestLogPolicy.OpdsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return path.StartsWithSegments("/api/v1/logs", StringComparison.OrdinalIgnoreCase)
            && e.Properties.TryGetValue("RequestMethod", out var method)
            && method is ScalarValue { Value: string verb }
            && (HttpMethods.IsGet(verb) || HttpMethods.IsHead(verb))
            && e.Properties.TryGetValue("StatusCode", out var status)
            && status is ScalarValue { Value: int code }
            && code < 400;
    }

    /// <summary>
    /// EF's migration warnings say how a migration was written (a PRAGMA outside a transaction, SQL
    /// after a SQLite table rebuild), which an operator can do nothing about, and a fresh install
    /// replays every migration and printed dozens. XmlKeyManager warns "no XML encryptor" on every
    /// key write, and those keys sit unencrypted in ConfigDir on purpose (see
    /// AuthServiceCollectionExtensions). Matched on the message so other warnings from the same
    /// categories still surface.
    /// </summary>
    private static bool IsKnownBenign(LogEvent e)
    {
        if (e.Level != LogEventLevel.Warning ||
            !e.Properties.TryGetValue("SourceContext", out var source) ||
            source is not ScalarValue { Value: string category })
        {
            return false;
        }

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

    /// <summary>
    /// The access log's own logger: one file, no console, no level floors and no enrichment, because
    /// every line is already finished text in a format other tools parse (see
    /// <see cref="AccessLogLine"/>). Kept apart from <c>Log.Logger</c> so turning it on never adds a
    /// line per request to the main log. Rolls and retains like the main log.
    /// </summary>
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

    private static Logger Build(LogRuntime runtime)
    {
        return new LoggerConfiguration()
            .MinimumLevel.ControlledBy(runtime.Level)

            // Framework categories carry their own idea of what is worth an Information line, and it
            // is not ours. Each of these floors exists because the category was measurably drowning
            // the log at Information:
            //
            //   Microsoft.AspNetCore    routing, model binding and authentication chatter per request
            //   Microsoft.EntityFrameworkCore  one line per command, plus the command text
            //   System.Net.Http.HttpClient     four lines per outbound call, and a full stack trace
            //                                  at Information when one fails. Replaced by
            //                                  OutboundHttpLoggingHandler, which logs one line.
            //   Quartz                  scheduler and thread pool boilerplate at every start. The
            //                           jobs themselves log under Maki.Api.Jobs.* and are unaffected.
            //
            // The floor is Warning, or the configured level when that is stricter (LogRuntime).
            // Two known-benign warnings are dropped by message below (see IsKnownBenign) rather than by
            // flooring their categories, so anything else those categories report still gets through.
            .MinimumLevel.Override("Microsoft.AspNetCore", runtime.FrameworkFloor)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", runtime.FrameworkFloor)
            .MinimumLevel.Override("System.Net.Http.HttpClient", runtime.FrameworkFloor)
            .MinimumLevel.Override("Quartz", runtime.FrameworkFloor)
            .Filter.ByExcluding(IsKnownBenign)
            .Filter.ByExcluding(IsDroppedRequest)
            .Enrich.With<ComponentEnricher>()
            .Enrich.With<ControlCharacterEnricher>()
            .WriteTo.Console(outputTemplate: ConsoleTemplate, formatProvider: System.Globalization.CultureInfo.InvariantCulture)
            .WriteTo.Sink(runtime.File)
            .WriteTo.Sink(LogBuffer.Shared)
            .CreateLogger();
    }
}

/// <summary>
/// Adds <c>Component</c>: the last segment of the logging category, or <c>Maki</c> for events with
/// no category at all.
/// <para>
/// The full <c>SourceContext</c> is a namespace-qualified type name, so a template that printed it
/// would spend forty columns on <c>Maki.Api.Services.</c> before every message and push the message
/// itself off the line. The short name is what identifies the component in practice, and the
/// namespaces here are shallow enough that the last segments do not collide.
/// </para>
/// </summary>
internal sealed class ComponentEnricher : ILogEventEnricher
{
    /// <summary>
    /// The one category whose short name reads worse than a label. Request logging is the highest
    /// volume thing in the file and naming it after the middleware class that happens to emit it
    /// tells the reader nothing.
    /// </summary>
    internal const string RequestLoggingContext = "Serilog.AspNetCore.RequestLoggingMiddleware";

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory factory)
    {
        var component = "Maki";

        if (logEvent.Properties.TryGetValue("SourceContext", out var value)
            && value is ScalarValue { Value: string context }
            && context.Length > 0)
        {
            if (context == RequestLoggingContext)
            {
                component = "Http";
            }
            else
            {
                var lastDot = context.LastIndexOf('.');
                component = lastDot >= 0 && lastDot < context.Length - 1
                    ? context[(lastDot + 1)..]
                    : context;
            }
        }

        logEvent.AddPropertyIfAbsent(factory.CreateProperty("Component", component));
    }
}

/// <summary>
/// Escapes control characters in string properties, so a value from a request (a search, a folder
/// name, a host) cannot start a fake line in the log. <c>{Message:lj}</c> writes top-level strings
/// as they are; nested values are rendered as JSON and already escaped.
/// </summary>
internal sealed class ControlCharacterEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory factory)
    {
        List<LogEventProperty>? replaced = null;
        foreach (var (name, value) in logEvent.Properties)
        {
            if (value is ScalarValue { Value: string text } && NeedsEscape(text))
            {
                (replaced ??= []).Add(new LogEventProperty(name, new ScalarValue(Escape(text))));
            }
        }

        if (replaced is null)
        {
            return;
        }

        foreach (var property in replaced)
        {
            logEvent.AddOrUpdateProperty(property);
        }
    }

    private static bool NeedsEscape(string text)
    {
        foreach (var c in text)
        {
            if (char.IsControl(c) && c != '\t')
            {
                return true;
            }
        }

        return false;
    }

    internal static string Escape(string text)
    {
        var escaped = new System.Text.StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\r': escaped.Append(@"\r"); break;
                case '\n': escaped.Append(@"\n"); break;
                case '\t': escaped.Append(c); break;
                default:
                    if (char.IsControl(c))
                    {
                        escaped.Append(@"\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        escaped.Append(c);
                    }

                    break;
            }
        }

        return escaped.ToString();
    }
}

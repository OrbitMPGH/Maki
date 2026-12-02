using System.Globalization;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace Maki.Api.Logging;

/// <summary>One log line as the viewer shows it, from the live buffer or parsed back out of a file.</summary>
public sealed record LogEntry(
    long Id,
    DateTimeOffset Time,
    string Level,
    string Component,
    string Message,
    string? Exception);

/// <summary>
/// The newest log events kept in memory for the settings log viewer's live view.
/// <para>
/// Process-wide rather than per logger, so the events written before <c>config.json</c> was read
/// (the bootstrap logger) are still there after <see cref="MakiLogging.Configure"/> rebuilds the
/// pipeline. Bounded in count, in each exception's length, and in the exception text held in
/// total, so a burst of failures cannot grow it. Over the total, the oldest entries lose their
/// exception first and keep their message; the log files still hold it.
/// </para>
/// </summary>
public sealed class LogBuffer(int exceptionBudget = LogBuffer.ExceptionBudget) : ILogEventSink
{
    public const int Capacity = 3000;
    internal const int MaxExceptionChars = 16_000;
    internal const int ExceptionBudget = 1_000_000;

    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}", CultureInfo.InvariantCulture);

    private readonly LogEntry[] ring = new LogEntry[Capacity];
    private readonly Lock gate = new();
    private long nextId = 1;
    private int start;
    private int count;
    private long exceptionChars;
    private long strippedThroughId;

    public static LogBuffer Shared { get; } = new();

    public void Emit(LogEvent logEvent)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        MessageFormatter.Format(logEvent, writer);
        var component = logEvent.Properties.TryGetValue("Component", out var value) && value is ScalarValue { Value: string c }
            ? c
            : "Maki";
        var exception = logEvent.Exception?.ToString();
        if (exception is { Length: > MaxExceptionChars })
        {
            exception = exception[..MaxExceptionChars];
        }

        lock (gate)
        {
            var entry = new LogEntry(nextId++, logEvent.Timestamp, LevelCode(logEvent.Level), component, writer.ToString(), exception);
            exceptionChars += exception?.Length ?? 0;
            if (count < Capacity)
            {
                ring[(start + count) % Capacity] = entry;
                count++;
            }
            else
            {
                exceptionChars -= ring[start].Exception?.Length ?? 0;
                ring[start] = entry;
                start = (start + 1) % Capacity;
            }

            StripOldestExceptions();
        }
    }

    /// <summary>The exception text the buffer holds now, in characters.</summary>
    internal long ExceptionChars
    {
        get
        {
            lock (gate)
            {
                return exceptionChars;
            }
        }
    }

    private void StripOldestExceptions()
    {
        if (exceptionChars <= exceptionBudget)
        {
            return;
        }

        var firstId = ring[start].Id;
        for (var i = (int)Math.Max(0, strippedThroughId - firstId + 1); i < count - 1 && exceptionChars > exceptionBudget; i++)
        {
            var index = (start + i) % Capacity;
            var entry = ring[index];
            strippedThroughId = entry.Id;
            if (entry.Exception is { } text)
            {
                exceptionChars -= text.Length;
                ring[index] = entry with { Exception = null };
            }
        }
    }

    /// <summary>
    /// Entries with an id above <paramref name="afterId"/>, oldest first, and the newest id at the
    /// same moment, so a poll never moves its cursor past an event it was not sent.
    /// </summary>
    public (List<LogEntry> Entries, long LatestId) After(long afterId)
    {
        lock (gate)
        {
            var result = new List<LogEntry>();
            for (var i = 0; i < count; i++)
            {
                var entry = ring[(start + i) % Capacity];
                if (entry.Id > afterId)
                {
                    result.Add(entry);
                }
            }

            return (result, nextId - 1);
        }
    }

    /// <summary>
    /// Ids start at 1 in every process, so a viewer polling across a restart compares this to know
    /// its cursor belongs to the previous run.
    /// </summary>
    public string RunId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>The three-letter level the file template writes (<c>{Level:u3}</c>).</summary>
    public static string LevelCode(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "VRB",
        LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        _ => "FTL",
    };

    public static int LevelRank(string code) => code switch
    {
        "VRB" => 0,
        "DBG" => 1,
        "INF" => 2,
        "WRN" => 3,
        "ERR" => 4,
        "FTL" => 5,
        _ => 2,
    };
}

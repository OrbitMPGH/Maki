using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace Maki.Api.Logging;

public sealed record LogEntry(long Id, DateTimeOffset Time, string Level, string Component, string Message, string? Exception);

/// <summary>Bounded in-memory ring buffer of recent log events for the live log viewer.</summary>
public sealed class LogBuffer(int textBudget = LogBuffer.TextBudget) : ILogEventSink
{
    public const int Capacity = 3000;
    internal const int MaxMessageChars = 4_000;
    internal const int MaxExceptionChars = 16_000;
    internal const int TextBudget = 1_500_000;
    internal const char CutMarker = '…';

    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}", CultureInfo.InvariantCulture);

    private readonly LogEntry?[] ring = new LogEntry?[Capacity];
    private readonly Lock gate = new();
    private long nextId = 1, messageChars, exceptionChars, strippedThroughId;
    private int start, count;

    public static LogBuffer Shared { get; } = new();
    public string RunId { get; } = Guid.NewGuid().ToString("N");

    internal long ExceptionChars { get { lock (gate) return exceptionChars; } }
    internal long TextChars { get { lock (gate) return messageChars + exceptionChars; } }

    public void Emit(LogEvent logEvent)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        MessageFormatter.Format(logEvent, writer);
        var component = logEvent.Properties.TryGetValue("Component", out var value) && value is ScalarValue { Value: string c } ? c : "Maki";
        var message = Cut(writer.ToString(), MaxMessageChars);
        var exception = logEvent.Exception is { } e ? Cut(e.ToString(), MaxExceptionChars) : null;

        lock (gate)
        {
            if (count == Capacity) DropOldest();
            ring[(start + count++) % Capacity] = new LogEntry(nextId++, logEvent.Timestamp, LevelCode(logEvent.Level), component, message, exception);
            messageChars += message.Length;
            exceptionChars += exception?.Length ?? 0;
            StripOldestExceptions();
            while (messageChars + exceptionChars > textBudget && count > 1) DropOldest();
        }
    }

    internal static string Cut(string text, int max) =>
        text.Length <= max ? text : string.Concat(text.AsSpan(0, max - 1), [CutMarker]);

    private void DropOldest()
    {
        var oldest = ring[start]!;
        messageChars -= oldest.Message.Length;
        exceptionChars -= oldest.Exception?.Length ?? 0;
        ring[start] = null;
        start = (start + 1) % Capacity;
        count--;
    }

    private void StripOldestExceptions()
    {
        if (messageChars + exceptionChars <= textBudget) return;
        var firstId = ring[start]!.Id;
        for (var i = (int)Math.Max(0, strippedThroughId - firstId + 1); i < count - 1 && messageChars + exceptionChars > textBudget; i++)
        {
            var index = (start + i) % Capacity;
            var entry = ring[index]!;
            strippedThroughId = entry.Id;
            if (entry.Exception is { } text)
            {
                exceptionChars -= text.Length;
                ring[index] = entry with { Exception = null };
            }
        }
    }

    public (List<LogEntry> Entries, long LatestId) After(long afterId)
    {
        lock (gate)
        {
            var result = new List<LogEntry>();
            for (var i = 0; i < count; i++)
            {
                var entry = ring[(start + i) % Capacity]!;
                if (entry.Id > afterId) result.Add(entry);
            }
            return (result, nextId - 1);
        }
    }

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

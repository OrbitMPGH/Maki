using Maki.Api.Configuration;
using Maki.Api.Logging;
using Serilog.Events;
using Serilog.Parsing;

namespace Maki.Api.Tests;

public class LogViewerTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "maki-logs-" + Guid.NewGuid().ToString("N"));

    public LogViewerTests() => Directory.CreateDirectory(Path.Combine(dir, "logs"));

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static LogEvent Event(string text, LogEventLevel level = LogEventLevel.Information, Exception? exception = null)
    {
        var template = new MessageTemplateParser().Parse(text);
        return new LogEvent(DateTimeOffset.Now, level, exception, template,
            [new LogEventProperty("Component", new ScalarValue("Test"))]);
    }

    [Fact]
    public void File_lines_parse_back_into_entries_with_their_stack_traces()
    {
        var path = Path.Combine(dir, "logs", "maki-20261130.log");
        File.WriteAllLines(path,
        [
            "2026-11-30 10:00:00.123 +01:00 [INF] Startup: Maki started: listening",
            "2026-11-30 10:00:01.000 +01:00 [ERR] DownloadWorker: Chapter failed",
            "System.IO.IOException: disk full",
            "   at Maki.Something()",
            "2026-11-30 10:00:02.000 +01:00 [WRN] Http: GET /api/v1/x responded 400 in 3 ms",
        ]);

        var entries = LogFiles.Read(path);

        Assert.Equal(3, entries.Count);
        Assert.Equal("Startup", entries[0].Component);
        Assert.Equal("Maki started: listening", entries[0].Message);
        Assert.Null(entries[0].Exception);
        Assert.Equal("ERR", entries[1].Level);
        Assert.Contains("at Maki.Something()", entries[1].Exception);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 10, 0, 2, TimeSpan.FromHours(1)), entries[2].Time);
    }

    [Fact]
    public void A_name_outside_the_listing_is_never_resolved()
    {
        File.WriteAllText(Path.Combine(dir, "logs", "maki-1.log"), "x");
        File.WriteAllText(Path.Combine(dir, "config.json"), "{}");
        var files = new LogFiles(new AppPaths(dir));

        Assert.NotNull(files.Resolve("maki-1.log"));
        Assert.Null(files.Resolve("../config.json"));
        Assert.Null(files.Resolve("config.json"));
    }

    [Fact]
    public void Filter_matches_level_component_and_text()
    {
        var entry = new LogEntry(1, DateTimeOffset.Now, "WRN", "Http", "GET /x responded 400", "Boom");

        Assert.True(new LogFilter("INF", null, null).Matches(entry));
        Assert.False(new LogFilter("ERR", null, null).Matches(entry));
        Assert.False(new LogFilter(null, "Startup", null).Matches(entry));
        Assert.True(new LogFilter(null, null, "boom").Matches(entry));
        Assert.True(new LogFilter(null, "Http", "responded").Matches(entry));
    }

    [Fact]
    public void Buffer_keeps_the_newest_entries_and_reads_after_an_id()
    {
        var buffer = new LogBuffer();
        for (var i = 0; i < LogBuffer.Capacity + 10; i++)
        {
            buffer.Emit(Event($"line {i}"));
        }

        var all = buffer.After(0);
        Assert.Equal(LogBuffer.Capacity, all.Count);
        Assert.Equal("line 10", all[0].Message);
        Assert.Equal(buffer.LatestId, all[^1].Id);
        Assert.Equal(2, buffer.After(buffer.LatestId - 2).Count);
    }

    [Theory]
    [InlineData("/api/v1/logs/live", 200, true)]
    [InlineData("/api/v1/logs/files/maki-1.log", 200, true)]
    [InlineData("/api/v1/logs/live", 500, false)]
    [InlineData("/api/v1/queue", 200, false)]
    public void The_viewer_polling_never_reaches_the_log(string path, int status, bool dropped)
    {
        var template = new MessageTemplateParser().Parse("{RequestMethod} {RequestPath} responded {StatusCode}");
        var e = new LogEvent(DateTimeOffset.Now, LogEventLevel.Debug, null, template,
        [
            new LogEventProperty("RequestMethod", new ScalarValue("GET")),
            new LogEventProperty("RequestPath", new ScalarValue(path)),
            new LogEventProperty("StatusCode", new ScalarValue(status)),
        ]);

        Assert.Equal(dropped, MakiLogging.IsLogViewerRead(e));
    }

    [Fact]
    public void Level_and_framework_floor_change_live()
    {
        var runtime = new LogRuntime(new AppPaths(dir), LoggingOptions.Defaults);
        Assert.Equal(LogEventLevel.Warning, runtime.FrameworkFloor.MinimumLevel);

        runtime.Apply(LoggingOptions.Defaults with { Level = LogEventLevel.Error });
        Assert.Equal(LogEventLevel.Error, runtime.Level.MinimumLevel);
        Assert.Equal(LogEventLevel.Error, runtime.FrameworkFloor.MinimumLevel);

        runtime.Apply(LoggingOptions.Defaults with { Level = LogEventLevel.Debug });
        Assert.Equal(LogEventLevel.Debug, runtime.Level.MinimumLevel);
        Assert.Equal(LogEventLevel.Warning, runtime.FrameworkFloor.MinimumLevel);
        runtime.File.Dispose();
    }

    [Fact]
    public void Changing_the_file_limits_keeps_writing_to_the_same_file()
    {
        var runtime = new LogRuntime(new AppPaths(dir), LoggingOptions.Defaults);
        runtime.File.Emit(Event("before"));
        runtime.Apply(LoggingOptions.Defaults with { FileSizeMb = 5, RetainedFiles = 3 });
        runtime.File.Emit(Event("after"));
        runtime.File.Dispose();

        var file = Assert.Single(Directory.GetFiles(Path.Combine(dir, "logs"), "maki-*.log"));
        var messages = LogFiles.Read(file).Select(e => e.Message).ToList();
        Assert.Equal(["before", "after"], messages);
    }
}

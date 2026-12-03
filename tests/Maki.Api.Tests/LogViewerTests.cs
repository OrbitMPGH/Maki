using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Logging;
using Microsoft.AspNetCore.Mvc;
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

    private static readonly LogFilter Everything = new(null, null, null);

    private static LogEvent Event(string text, LogEventLevel level = LogEventLevel.Information, params LogEventProperty[] properties)
    {
        var template = new MessageTemplateParser().Parse(text);
        return new LogEvent(DateTimeOffset.Now, level, null, template,
            [new LogEventProperty("Component", new ScalarValue("Test")), .. properties]);
    }

    private string WriteLog(string name, params string[] lines)
    {
        var path = Path.Combine(dir, "logs", name);
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public void File_lines_parse_back_into_entries_with_their_stack_traces()
    {
        var path = WriteLog("maki-20261130.log",
            "2026-11-30 10:00:00.123 +01:00 [INF] Startup: Maki started: listening",
            "2026-11-30 10:00:01.000 +01:00 [ERR] DownloadWorker: Chapter failed",
            "System.IO.IOException: disk full",
            "   at Maki.Something()",
            "2026-11-30 10:00:02.000 +01:00 [WRN] Http: GET /api/v1/x responded 400 in 3 ms");

        var slice = LogFiles.Read(path, Everything, 100);
        var entries = slice.Entries;

        Assert.Equal(3, entries.Count);
        Assert.Equal(3, slice.Total);
        Assert.Equal(["DownloadWorker", "Http", "Startup"], slice.Components);
        Assert.Equal("Maki started: listening", entries[0].Message);
        Assert.Null(entries[0].Exception);
        Assert.Equal("ERR", entries[1].Level);
        Assert.Contains("at Maki.Something()", entries[1].Exception);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 10, 0, 2, TimeSpan.FromHours(1)), entries[2].Time);
    }

    [Fact]
    public void A_file_read_keeps_only_the_newest_matches()
    {
        var path = WriteLog("maki-20261130.log",
        [
            .. Enumerable.Range(0, 50).Select(i =>
                $"2026-11-30 10:00:{i:00}.000 +01:00 [{(i % 2 == 0 ? "WRN" : "INF")}] Http: line {i}"),
        ]);

        var slice = LogFiles.Read(path, new LogFilter("WRN", null, null), 5);

        Assert.Equal(25, slice.Total);
        Assert.Equal(["line 40", "line 42", "line 44", "line 46", "line 48"], slice.Entries.Select(e => e.Message));
    }

    [Fact]
    public void A_name_outside_the_listing_is_never_resolved()
    {
        WriteLog("maki-1.log", "x");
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

        var (all, latest) = buffer.After(0);
        Assert.Equal(LogBuffer.Capacity, all.Count);
        Assert.Equal("line 10", all[0].Message);
        Assert.Equal(latest, all[^1].Id);
        Assert.Equal(2, buffer.After(latest - 2).Entries.Count);
    }

    private static LogEvent Failure(string text, int traceChars)
    {
        var template = new MessageTemplateParser().Parse(text);
        return new LogEvent(DateTimeOffset.Now, LogEventLevel.Error, new BigTraceException(traceChars), template,
            [new LogEventProperty("Component", new ScalarValue("Test"))]);
    }

    private sealed class BigTraceException(int chars) : Exception("boom")
    {
        public override string ToString() => new('x', chars);
    }

    [Fact]
    public void Buffer_drops_the_oldest_stack_traces_first_once_over_its_budget()
    {
        var buffer = new LogBuffer(textBudget: 25_000);
        for (var i = 0; i < 5; i++)
        {
            buffer.Emit(Failure($"failure {i}", 10_000));
        }

        var (all, _) = buffer.After(0);
        Assert.Equal(["failure 0", "failure 1", "failure 2", "failure 3", "failure 4"], all.Select(e => e.Message));
        Assert.Equal([false, false, false, true, true], all.Select(e => e.Exception is not null));
        Assert.Equal(20_000, buffer.ExceptionChars);
    }

    [Fact]
    public void Buffer_still_cuts_each_stack_trace_and_counts_what_the_ring_lets_go()
    {
        var buffer = new LogBuffer();
        buffer.Emit(Failure("huge", 50_000));
        Assert.Equal(16_000, buffer.After(0).Entries[0].Exception!.Length);
        Assert.Equal(LogBuffer.CutMarker, buffer.After(0).Entries[0].Exception![^1]);

        for (var i = 0; i < LogBuffer.Capacity; i++)
        {
            buffer.Emit(Event($"line {i}"));
        }

        Assert.Equal(0, buffer.ExceptionChars);
    }

    [Fact]
    public void Buffer_cuts_an_oversized_message_and_counts_it_toward_the_budget()
    {
        var buffer = new LogBuffer();
        buffer.Emit(Event(new string('m', 50_000)));

        var message = Assert.Single(buffer.After(0).Entries).Message;
        Assert.Equal(LogBuffer.MaxMessageChars, message.Length);
        Assert.Equal(LogBuffer.CutMarker, message[^1]);
        Assert.Equal(new string('m', LogBuffer.MaxMessageChars - 1), message[..^1]);
        Assert.Equal(LogBuffer.MaxMessageChars, buffer.TextChars);
    }

    [Fact]
    public void Polling_across_an_eviction_by_the_budget_never_repeats_or_goes_back()
    {
        var buffer = new LogBuffer(textBudget: 20_000);
        var controller = Controller(buffer);
        buffer.Emit(Event("first"));
        var cursor = Page(controller.Live());
        Assert.Equal(["first"], cursor.Entries.Select(e => e.Message));

        var seen = new List<string>();
        for (var round = 0; round < 4; round++)
        {
            for (var i = 0; i < 3; i++)
            {
                buffer.Emit(Event($"big {round}.{i} " + new string('m', 3_000)));
            }

            var page = Page(controller.Live(after: cursor.LatestId, runId: cursor.RunId));
            Assert.True(page.LatestId > cursor.LatestId);
            Assert.All(page.Entries, e => Assert.True(e.Id > cursor.LatestId));
            seen.AddRange(page.Entries.Select(e => e.Message[..e.Message.IndexOf(' ', 4)]));
            cursor = page;
        }

        Assert.True(buffer.TextChars <= 20_000);
        Assert.True(buffer.After(0).Entries.Count < 13);
        Assert.Equal(Enumerable.Range(0, 4).SelectMany(r => Enumerable.Range(0, 3).Select(i => $"big {r}.{i}")), seen);
    }

    private LogsController Controller(LogBuffer buffer)
    {
        var paths = new AppPaths(dir);
        return new LogsController(paths, buffer, new LogRuntime(paths, LoggingOptions.Defaults), new ConfigFileProvider(paths), null!, null!);
    }

    private static LogsController.LogPage Page(IActionResult result) =>
        Assert.IsType<LogsController.LogPage>(Assert.IsType<OkObjectResult>(result).Value);

    [Fact]
    public void A_poll_over_the_limit_continues_where_it_stopped()
    {
        var buffer = new LogBuffer();
        var controller = Controller(buffer);
        buffer.Emit(Event("first"));
        var start = Page(controller.Live());

        for (var i = 0; i < 5; i++)
        {
            buffer.Emit(Event($"burst {i}"));
        }

        var page = Page(controller.Live(after: start.LatestId, runId: start.RunId, take: 3));
        Assert.True(page.Truncated);
        Assert.Equal(["burst 0", "burst 1", "burst 2"], page.Entries.Select(e => e.Message));

        var rest = Page(controller.Live(after: page.LatestId, runId: page.RunId, take: 3));
        Assert.False(rest.Truncated);
        Assert.Equal(["burst 3", "burst 4"], rest.Entries.Select(e => e.Message));
    }

    [Fact]
    public void A_cursor_from_another_run_starts_over()
    {
        var buffer = new LogBuffer();
        buffer.Emit(Event("only line"));

        var page = Page(Controller(buffer).Live(after: 2500, runId: "previous-run"));

        Assert.Equal(buffer.RunId, page.RunId);
        Assert.Equal("only line", Assert.Single(page.Entries).Message);
    }

    private static LogEvent RequestLine(string method, string path, int status, string source = "Serilog.AspNetCore.RequestLoggingMiddleware") =>
        Event("{RequestMethod} {RequestPath} responded {StatusCode}", LogEventLevel.Debug,
            new LogEventProperty("SourceContext", new ScalarValue(source)),
            new LogEventProperty("RequestMethod", new ScalarValue(method)),
            new LogEventProperty("RequestPath", new ScalarValue(path)),
            new LogEventProperty("StatusCode", new ScalarValue(status)));

    [Theory]
    [InlineData("GET", "/api/v1/logs/live", 200, true)]
    [InlineData("GET", "/api/v1/logs/files/maki-1.log", 200, true)]
    [InlineData("GET", "/api/v1/logs/live", 500, false)]
    [InlineData("PUT", "/api/v1/logs/settings", 200, false)]
    [InlineData("GET", "/api/v1/logsomething", 200, false)]
    [InlineData("GET", "/api/v1/queue", 200, false)]
    [InlineData("GET", "/api/v1/opds/token123/root.xml", 200, true)]
    [InlineData("GET", "/api/v1/opds/token123/series/4", 500, true)]
    public void Request_lines_for_the_viewer_and_opds_never_reach_a_sink(string method, string path, int status, bool dropped)
    {
        Assert.Equal(dropped, MakiLogging.IsDroppedRequest(RequestLine(method, path, status)));
    }

    [Fact]
    public void Only_the_request_line_itself_is_dropped()
    {
        // Every event logged during a request carries RequestPath from the hosting scope.
        var duringOpds = RequestLine("GET", "/api/v1/opds/token123/root.xml", 200, source: "Maki.Api.Controllers.OpdsController");
        Assert.False(MakiLogging.IsDroppedRequest(duringOpds));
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
        var messages = LogFiles.Read(file, Everything, 100).Entries.Select(e => e.Message).ToList();
        Assert.Equal(["before", "after"], messages);
    }

    [Fact]
    public void A_file_written_under_any_culture_reads_back()
    {
        // fi-FI separates hours, minutes and seconds with dots.
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fi-FI");
        try
        {
            var runtime = new LogRuntime(new AppPaths(dir), LoggingOptions.Defaults);
            runtime.File.Emit(Event("hei"));
            runtime.File.Dispose();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }

        var file = Assert.Single(Directory.GetFiles(Path.Combine(dir, "logs"), "maki-*.log"));
        Assert.Equal("hei", Assert.Single(LogFiles.Read(file, Everything, 10).Entries).Message);
    }

    [Fact]
    public void Lowering_the_files_kept_deletes_the_oldest_at_once()
    {
        for (var day = 1; day <= 5; day++)
        {
            var path = WriteLog($"maki-2026110{day}.log", "x");
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 11, day, 12, 0, 0, DateTimeKind.Utc));
        }

        var runtime = new LogRuntime(new AppPaths(dir), LoggingOptions.Defaults);
        runtime.Apply(LoggingOptions.Defaults with { RetainedFiles = 2 });
        runtime.File.Dispose();

        var left = Directory.GetFiles(Path.Combine(dir, "logs"), "maki-*.log").Select(Path.GetFileName).Order();
        Assert.Equal(["maki-20261104.log", "maki-20261105.log"], left);
    }
}

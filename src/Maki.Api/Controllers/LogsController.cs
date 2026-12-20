using Maki.Api.Logging;

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/logs"), Authorize(Policy = Policies.Admin)]
public class LogsController(
    AppPaths paths, LogBuffer buffer, LogRuntime runtime, ConfigFileProvider configFile, ILocalizer localizer,
    IServiceProvider services) : ControllerBase {
    private const int DefaultTake = 1000;
    private static readonly Lock SaveGate = new();
    public sealed record LogPage(
        IReadOnlyList<LogEntry> Entries, long LatestId, int Total, IReadOnlyList<string> Components, string? RunId = null,
        bool Truncated = false);
    public sealed record LogSettings(
        string Level, string HttpRequests, int SlowRequestMs, int FileSizeMb, int RetainedFiles, bool AccessLog,
        bool? AccessLogRunning = null, string? LogDir = null);
    [HttpGet("live")]
    public IActionResult Live(long after = 0, string? runId = null, string? minLevel = null, string? component = null, string? search = null, int take = DefaultTake) {
        take = Math.Clamp(take, 1, LogBuffer.Capacity);
        if (after > 0 && runId != buffer.RunId) after = 0;
        var (all, latest) = buffer.After(after);
        var filter = new LogFilter(minLevel, component, search);
        var matching = all.Where(filter.Matches).ToList();
        var components = after == 0 ? Components(all) : [];
        if (after == 0 || matching.Count <= take) {
            var newest = matching.Count <= take ? matching : matching.GetRange(matching.Count - take, take);
            return Ok(new LogPage(newest, latest, matching.Count, components, buffer.RunId, matching.Count > take));
        }
        var sent = matching.GetRange(0, take);
        return Ok(new LogPage(sent, sent[^1].Id, take, components, buffer.RunId, Truncated: true));
    }

    [HttpGet("files")]
    public IActionResult Files() => Ok(new LogFiles(paths).List());
    [HttpGet("files/{name}")]
    public IActionResult ReadFile(string name, string? minLevel = null, string? component = null, string? search = null, int take = DefaultTake) {
        var path = new LogFiles(paths).Resolve(name);
        if (path is null) return this.NotFoundMessage(localizer, "error.logs.fileNotFound");
        LogSlice slice;
        try { slice = LogFiles.Read(path, new LogFilter(minLevel, component, search), Math.Clamp(take, 1, LogBuffer.Capacity)); } catch (FileNotFoundException) { return this.NotFoundMessage(localizer, "error.logs.fileNotFound"); }
        return Ok(new LogPage(slice.Entries, 0, slice.Total, slice.Components, Truncated: slice.Total > slice.Entries.Count));
    }

    [HttpGet("files/{name}/download")]
    public IActionResult Download(string name) {
        var path = new LogFiles(paths).Resolve(name);
        if (path is null) return this.NotFoundMessage(localizer, "error.logs.fileNotFound");
        try { return File(LogFiles.OpenShared(path), "text/plain", Path.GetFileName(path)); } catch (FileNotFoundException) { return this.NotFoundMessage(localizer, "error.logs.fileNotFound"); }
    }

    [HttpGet("download")]
    public async Task<IActionResult> DownloadAll(CancellationToken ct) {
        Directory.CreateDirectory(paths.CacheDir);
        var temp = Path.Combine(paths.CacheDir, $"logs-{Guid.NewGuid():N}.zip");
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try {
            await using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var file in new LogFiles(paths).List()) {
                    FileStream source;
                    try { source = LogFiles.OpenShared(Path.Combine(paths.LogDir, file.Name)); } catch (FileNotFoundException) { continue; }
                    await using (source) {
                        var entry = zip.CreateEntry(file.Name, CompressionLevel.Fastest);
                        entry.LastWriteTime = file.Modified;
                        await using var target = await entry.OpenAsync(ct);
                        await source.CopyToAsync(target, ct);
                    }
                }
            output.Position = 0;
            var stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmm", System.Globalization.CultureInfo.InvariantCulture);
            return File(output, "application/zip", $"maki-logs-{stamp}.zip");
        } catch {
            await output.DisposeAsync();
            throw;
        }
    }

    [HttpGet("settings")]
    public IActionResult GetSettings() => Ok(Describe(runtime.Options, configFile.ReadOnDisk().AccessLog));
    [HttpPut("settings")]
    public IActionResult SetSettings([FromBody] LogSettings request) {
        if (!Enum.TryParse<LogEventLevel>(request.Level, ignoreCase: true, out var level) || !Enum.IsDefined(level)
            || !Enum.TryParse<HttpRequestLogMode>(request.HttpRequests, ignoreCase: true, out var mode)
            || !Enum.IsDefined(mode))
            return this.Fail(localizer, "error.logs.invalidSetting");
        var options = LoggingOptions.From(
        new ConfigFile {
            LogLevel = level.ToString(), HttpRequestLogging = mode.ToString(), SlowRequestMs = request.SlowRequestMs,
            LogFileSizeMb = request.FileSizeMb, RetainedLogFiles = request.RetainedFiles, AccessLog = request.AccessLog});
        lock (SaveGate) {
            runtime.Apply(options);
            configFile.UpdateOnDisk(c => {
                c.LogLevel = options.Level.ToString();
                c.HttpRequestLogging = options.HttpRequests.ToString();
                c.SlowRequestMs = options.SlowRequestMs;
                c.LogFileSizeMb = options.FileSizeMb;
                c.RetainedLogFiles = options.RetainedFiles;
                c.AccessLog = options.AccessLog;
            });
        }
        return Ok(Describe(options, options.AccessLog));
    }

    private LogSettings Describe(LoggingOptions options, bool accessLog) =>
        new(
        options.Level.ToString(), options.HttpRequests.ToString(), options.SlowRequestMs, options.FileSizeMb,
        options.RetainedFiles, accessLog, services.GetService<AccessLogWriter>() is not null, paths.LogDir);
    private static List<string> Components(IEnumerable<LogEntry> entries) =>
        entries.Select(e => e.Component).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToList();
}

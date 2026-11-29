using System.IO.Compression;
using Maki.Api.Auth;
using Maki.Api.Configuration;
using Maki.Api.Localization;
using Maki.Api.Logging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Serilog.Events;

namespace Maki.Api.Controllers;

/// <summary>
/// The settings log viewer: the live buffer, the files on disk, and the logging half of
/// <c>config.json</c>. Admin only: log lines name paths, hosts and accounts.
/// </summary>
[ApiController]
[Route("api/v1/logs")]
[Authorize(Policy = Policies.Admin)]
public class LogsController(
    AppPaths paths,
    LogBuffer buffer,
    LogRuntime runtime,
    ConfigFileProvider configFile,
    ILocalizer localizer,
    IServiceProvider services) : ControllerBase
{
    private const int DefaultTake = 1000;

    public sealed record LogPage(IReadOnlyList<LogEntry> Entries, long LatestId, int Total, IReadOnlyList<string> Components);

    public sealed record LogSettings(
        string Level,
        string HttpRequests,
        int SlowRequestMs,
        int FileSizeMb,
        int RetainedFiles,
        bool AccessLog,
        bool? AccessLogRunning = null,
        string? LogDir = null);

    /// <summary>
    /// Live entries. With <paramref name="after"/> 0 it is the newest <paramref name="take"/> that
    /// match; with a later id it is only what arrived since, for the viewer's polling.
    /// </summary>
    [HttpGet("live")]
    public IActionResult Live(long after = 0, string? minLevel = null, string? component = null, string? search = null, int take = DefaultTake)
    {
        var all = buffer.After(after);
        var filter = new LogFilter(minLevel, component, search);
        var matching = all.Where(filter.Matches).ToList();
        var latest = all.Count > 0 ? all[^1].Id : Math.Max(after, buffer.LatestId);
        var components = after == 0 ? Components(all) : [];
        return Ok(new LogPage(Newest(matching, take), latest, matching.Count, components));
    }

    [HttpGet("files")]
    public IActionResult Files() => Ok(new LogFiles(paths).List());

    /// <summary>The newest <paramref name="take"/> matching entries of one main log file.</summary>
    [HttpGet("files/{name}")]
    public IActionResult ReadFile(string name, string? minLevel = null, string? component = null, string? search = null, int take = DefaultTake)
    {
        var path = new LogFiles(paths).Resolve(name);
        if (path is null)
        {
            return this.NotFoundMessage(localizer, "error.logs.fileNotFound");
        }

        var all = LogFiles.Read(path);
        var filter = new LogFilter(minLevel, component, search);
        var matching = all.Where(filter.Matches).ToList();
        return Ok(new LogPage(Newest(matching, take), 0, matching.Count, Components(all)));
    }

    [HttpGet("files/{name}/download")]
    public IActionResult Download(string name)
    {
        var path = new LogFiles(paths).Resolve(name);
        if (path is null)
        {
            return this.NotFoundMessage(localizer, "error.logs.fileNotFound");
        }

        return File(LogFiles.OpenShared(path), "text/plain", Path.GetFileName(path));
    }

    /// <summary>Every log file in one zip, for attaching to a bug report.</summary>
    [HttpGet("download")]
    public async Task<IActionResult> DownloadAll(CancellationToken ct)
    {
        Directory.CreateDirectory(paths.CacheDir);
        var temp = Path.Combine(paths.CacheDir, $"logs-{Guid.NewGuid():N}.zip");
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            await using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var file in new LogFiles(paths).List())
                {
                    var entry = zip.CreateEntry(file.Name, CompressionLevel.Fastest);
                    entry.LastWriteTime = file.Modified;
                    await using var target = await entry.OpenAsync(ct);
                    await using var source = LogFiles.OpenShared(Path.Combine(paths.LogDir, file.Name));
                    await source.CopyToAsync(target, ct);
                }
            }

            output.Position = 0;
            var stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmm", System.Globalization.CultureInfo.InvariantCulture);
            return File(output, "application/zip", $"maki-logs-{stamp}.zip");
        }
        catch
        {
            await output.DisposeAsync();
            throw;
        }
    }

    [HttpGet("settings")]
    public IActionResult GetSettings() => Ok(Describe(configFile.ReadOnDisk()));

    /// <summary>
    /// Writes the logging keys to <c>config.json</c> and applies them to the running logger. The
    /// access log is the exception: it is wired into the request pipeline at startup, so turning it
    /// on or off takes a restart.
    /// </summary>
    [HttpPut("settings")]
    public IActionResult SetSettings([FromBody] LogSettings request)
    {
        if (!Enum.TryParse<LogEventLevel>(request.Level, ignoreCase: true, out var level)
            || !Enum.IsDefined(level)
            || !Enum.TryParse<HttpRequestLogMode>(request.HttpRequests, ignoreCase: true, out var mode)
            || !Enum.IsDefined(mode))
        {
            return this.Fail(localizer, "error.logs.invalidSetting");
        }

        var saved = configFile.UpdateOnDisk(c =>
        {
            c.LogLevel = level.ToString();
            c.HttpRequestLogging = mode.ToString();
            c.SlowRequestMs = request.SlowRequestMs;
            c.LogFileSizeMb = request.FileSizeMb;
            c.RetainedLogFiles = request.RetainedFiles;
            c.AccessLog = request.AccessLog;
        });

        var options = LoggingOptions.From(saved);
        runtime.Apply(options);
        return Ok(Describe(saved));
    }

    private LogSettings Describe(ConfigFile onDisk)
    {
        var options = LoggingOptions.From(onDisk);
        return new LogSettings(
            options.Level.ToString(),
            options.HttpRequests.ToString(),
            options.SlowRequestMs,
            options.FileSizeMb,
            options.RetainedFiles,
            options.AccessLog,
            services.GetService<AccessLogWriter>() is not null,
            paths.LogDir);
    }

    private static List<LogEntry> Newest(List<LogEntry> matching, int take)
    {
        take = Math.Clamp(take, 1, LogBuffer.Capacity);
        return matching.Count <= take ? matching : matching.GetRange(matching.Count - take, take);
    }

    private static List<string> Components(IEnumerable<LogEntry> entries) =>
        entries.Select(e => e.Component).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToList();
}

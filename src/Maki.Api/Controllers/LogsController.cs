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

    /// <summary>Held across applying and writing, so two saves cannot leave the running logger on one and the file on the other.</summary>
    private static readonly Lock SaveGate = new();

    /// <param name="RunId">Changes when Maki restarts; ids restart at 1 with it.</param>
    /// <param name="Truncated">More entries matched than were sent. A poll continues from the last one sent.</param>
    public sealed record LogPage(
        IReadOnlyList<LogEntry> Entries,
        long LatestId,
        int Total,
        IReadOnlyList<string> Components,
        string? RunId = null,
        bool Truncated = false);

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
    /// match. With a later id it is what arrived since, oldest first; when more than
    /// <paramref name="take"/> match, the cursor stops at the last one sent so the next poll picks up
    /// the rest. A cursor from another run (<paramref name="runId"/>) starts over.
    /// </summary>
    [HttpGet("live")]
    public IActionResult Live(long after = 0, string? runId = null, string? minLevel = null, string? component = null, string? search = null, int take = DefaultTake)
    {
        take = Math.Clamp(take, 1, LogBuffer.Capacity);
        if (after > 0 && runId != buffer.RunId)
        {
            after = 0;
        }

        var (all, latest) = buffer.After(after);
        var filter = new LogFilter(minLevel, component, search);
        var matching = all.Where(filter.Matches).ToList();
        var components = after == 0 ? Components(all) : [];

        if (after == 0 || matching.Count <= take)
        {
            var newest = matching.Count <= take ? matching : matching.GetRange(matching.Count - take, take);
            return Ok(new LogPage(newest, latest, matching.Count, components, buffer.RunId, matching.Count > take));
        }

        var sent = matching.GetRange(0, take);
        return Ok(new LogPage(sent, sent[^1].Id, take, components, buffer.RunId, Truncated: true));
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

        LogSlice slice;
        try
        {
            slice = LogFiles.Read(path, new LogFilter(minLevel, component, search), Math.Clamp(take, 1, LogBuffer.Capacity));
        }
        catch (FileNotFoundException)
        {
            return this.NotFoundMessage(localizer, "error.logs.fileNotFound");
        }

        return Ok(new LogPage(slice.Entries, 0, slice.Total, slice.Components, Truncated: slice.Total > slice.Entries.Count));
    }

    [HttpGet("files/{name}/download")]
    public IActionResult Download(string name)
    {
        var path = new LogFiles(paths).Resolve(name);
        if (path is null)
        {
            return this.NotFoundMessage(localizer, "error.logs.fileNotFound");
        }

        try
        {
            return File(LogFiles.OpenShared(path), "text/plain", Path.GetFileName(path));
        }
        catch (FileNotFoundException)
        {
            return this.NotFoundMessage(localizer, "error.logs.fileNotFound");
        }
    }

    /// <summary>
    /// Every log file in one zip, for attaching to a bug report. Built in a temp file that deletes
    /// itself once sent, because a zip written straight to the response needs synchronous writes. A
    /// file retention deletes while the zip is being built is left out.
    /// </summary>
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
                    FileStream source;
                    try
                    {
                        source = LogFiles.OpenShared(Path.Combine(paths.LogDir, file.Name));
                    }
                    catch (FileNotFoundException)
                    {
                        continue;
                    }

                    await using (source)
                    {
                        var entry = zip.CreateEntry(file.Name, CompressionLevel.Fastest);
                        // What a zip can hold; a device whose clock was unset writes files dated 1970.
                        if (file.Modified.Year is >= 1980 and <= 2107)
                        {
                            entry.LastWriteTime = file.Modified;
                        }

                        await using var target = await entry.OpenAsync(ct);
                        await source.CopyToAsync(target, ct);
                    }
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

    /// <summary>What the logger is running with, plus the access log switch as saved, which waits for a restart.</summary>
    [HttpGet("settings")]
    public IActionResult GetSettings() => Ok(Describe(runtime.Options, configFile.ReadOnDisk().AccessLog));

    /// <summary>
    /// Applies the logging keys to the running logger, then writes them to <c>config.json</c>, so a
    /// failed apply leaves the file as it was. Numbers are clamped the way startup clamps them before
    /// they are written. The access log is the exception: it is wired into the request pipeline at
    /// startup, so turning it on or off takes a restart.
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

        var options = LoggingOptions.From(new ConfigFile
        {
            LogLevel = level.ToString(),
            HttpRequestLogging = mode.ToString(),
            SlowRequestMs = request.SlowRequestMs,
            LogFileSizeMb = request.FileSizeMb,
            RetainedLogFiles = request.RetainedFiles,
            AccessLog = request.AccessLog,
        });

        lock (SaveGate)
        {
            runtime.Apply(options);
            configFile.UpdateOnDisk(c =>
            {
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
            options.Level.ToString(),
            options.HttpRequests.ToString(),
            options.SlowRequestMs,
            options.FileSizeMb,
            options.RetainedFiles,
            accessLog,
            services.GetService<AccessLogWriter>() is not null,
            paths.LogDir);

    private static List<string> Components(IEnumerable<LogEntry> entries) =>
        entries.Select(e => e.Component).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToList();
}

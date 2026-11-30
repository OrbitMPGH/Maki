using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Maki.Api.Configuration;

namespace Maki.Api.Logging;

public sealed record LogFileInfo(string Name, long Size, DateTimeOffset Modified, bool Main);

public sealed record LogSlice(List<LogEntry> Entries, int Total, List<string> Components);

/// <summary>What the log viewer asks for, shared by the live buffer and file reads.</summary>
public sealed record LogFilter(string? MinLevel, string? Component, string? Search)
{
    private readonly int minRank = MinLevel is { Length: > 0 } level ? LogBuffer.LevelRank(level.ToUpperInvariant()) : 0;

    public bool Matches(LogEntry entry) =>
        LogBuffer.LevelRank(entry.Level) >= minRank
        && (string.IsNullOrEmpty(Component) || string.Equals(entry.Component, Component, StringComparison.Ordinal))
        && (string.IsNullOrEmpty(Search)
            || entry.Message.Contains(Search, StringComparison.OrdinalIgnoreCase)
            || entry.Component.Contains(Search, StringComparison.OrdinalIgnoreCase)
            || (entry.Exception?.Contains(Search, StringComparison.OrdinalIgnoreCase) ?? false));
}

/// <summary>
/// The files in <c>{ConfigDir}/logs</c>: listing, opening by name, and reading the main log back
/// into entries. Names are only ever matched against a listing, never joined onto the folder, so a
/// request cannot reach outside it.
/// </summary>
public sealed partial class LogFiles(AppPaths paths)
{
    /// <summary>
    /// The longest stretch of a file the viewer reads, counted back from its end. A file is capped at
    /// <see cref="LoggingOptions.FileSizeMb"/> anyway; this keeps a 1 GB cap from being parsed per request.
    /// </summary>
    private const long MaxReadBytes = 32L * 1024 * 1024;

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[([A-Z]{3})\] ([^:]*): (.*)$")]
    private static partial Regex LinePattern();

    public IReadOnlyList<LogFileInfo> List()
    {
        if (!Directory.Exists(paths.LogDir))
        {
            return [];
        }

        // A link could point anywhere on the host, and Download all follows what it is given.
        var files = new DirectoryInfo(paths.LogDir)
            .EnumerateFiles("*.log")
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 && f.LinkTarget is null)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        var seenPrefix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return files
            .Select(f =>
            {
                var main = f.Name.StartsWith(MakiLogging.MainLogPrefix, StringComparison.OrdinalIgnoreCase);
                var prefix = main ? MakiLogging.MainLogPrefix : f.Name.Split('-')[0];
                var size = seenPrefix.Add(prefix) ? CurrentLength(f) : f.Length;
                return new LogFileInfo(f.Name, size, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero), main);
            })
            .ToList();
    }

    /// <summary>
    /// Windows updates a file's listed size only when its writer flushes metadata, so the file Serilog
    /// holds open lists as 0 B all day. The open handle's length is current. Only the newest file of
    /// each log is still being written, so only that one is opened.
    /// </summary>
    private static long CurrentLength(FileInfo file)
    {
        try
        {
            using var stream = OpenShared(file.FullName);
            return stream.Length;
        }
        catch (IOException)
        {
            return file.Length;
        }
        catch (UnauthorizedAccessException)
        {
            return file.Length;
        }
    }

    public string? Resolve(string name)
    {
        if (!Directory.Exists(paths.LogDir))
        {
            return null;
        }

        var match = new DirectoryInfo(paths.LogDir)
            .EnumerateFiles("*.log")
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal)
                && (f.Attributes & FileAttributes.ReparsePoint) == 0 && f.LinkTarget is null);
        return match?.FullName;
    }

    /// <summary>Opened for reading while Serilog still writes to it, and so a roll can delete it.</summary>
    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// The newest <paramref name="take"/> entries of the file that match, oldest first, with how
    /// many matched and every component seen. Parsed line by line, so only the kept entries are
    /// held. A line that does not start with a timestamp belongs to the entry above it (an
    /// exception's stack trace).
    /// </summary>
    public static LogSlice Read(string path, LogFilter filter, int take)
    {
        using var stream = OpenShared(path);
        var skipped = false;
        if (stream.Length > MaxReadBytes)
        {
            stream.Seek(-MaxReadBytes, SeekOrigin.End);
            skipped = true;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (skipped)
        {
            reader.ReadLine();
        }

        var kept = new Queue<LogEntry>(Math.Min(take, 1024));
        var components = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        string? time = null, level = null, component = null, message = null;
        StringBuilder? exception = null;
        long id = 0;

        void Flush()
        {
            if (time is null)
            {
                return;
            }

            DateTimeOffset.TryParseExact(time, "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed);
            var text = exception?.ToString().TrimEnd();
            var entry = new LogEntry(++id, parsed, level!, component!, message!, string.IsNullOrEmpty(text) ? null : text);
            components.Add(entry.Component);
            if (filter.Matches(entry))
            {
                total++;
                if (kept.Count == take)
                {
                    kept.Dequeue();
                }

                kept.Enqueue(entry);
            }

            time = null;
            exception = null;
        }

        while (reader.ReadLine() is { } line)
        {
            var match = LinePattern().Match(line);
            if (match.Success)
            {
                Flush();
                time = match.Groups[1].Value;
                level = match.Groups[2].Value;
                component = match.Groups[3].Value;
                message = match.Groups[4].Value;
            }
            else if (time is not null && line.Length > 0)
            {
                (exception ??= new StringBuilder()).AppendLine(line);
            }
        }

        Flush();
        return new LogSlice([.. kept], total, components.Order(StringComparer.OrdinalIgnoreCase).ToList());
    }
}

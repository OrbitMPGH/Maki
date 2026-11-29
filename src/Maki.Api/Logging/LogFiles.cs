using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Maki.Api.Configuration;

namespace Maki.Api.Logging;

public sealed record LogFileInfo(string Name, long Size, DateTimeOffset Modified, bool Main);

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

        return new DirectoryInfo(paths.LogDir)
            .EnumerateFiles("*.log")
            .Select(f => new LogFileInfo(
                f.Name,
                CurrentLength(f),
                new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                f.Name.StartsWith(MakiLogging.MainLogPrefix, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(f => f.Modified)
            .ToList();
    }

    /// <summary>
    /// Windows updates a file's listed size only when its writer flushes metadata, so the file Serilog
    /// holds open lists as 0 B all day. The open handle's length is current.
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
        var match = List().FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
        return match is null ? null : Path.Combine(paths.LogDir, match.Name);
    }

    /// <summary>Opened for reading while Serilog still writes to it, and so a roll can delete it.</summary>
    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Every entry in the file, oldest first. A line that does not start with a timestamp belongs to
    /// the entry above it (an exception's stack trace).
    /// </summary>
    public static List<LogEntry> Read(string path)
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

        var entries = new List<LogEntry>();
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
            entries.Add(new LogEntry(++id, parsed, level!, component!, message!, string.IsNullOrEmpty(text) ? null : text));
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
        return entries;
    }
}

using System.Text.RegularExpressions;

namespace Maki.Api.Logging;

public sealed record LogFileInfo(string Name, long Size, DateTimeOffset Modified, bool Main);
public sealed record LogSlice(List<LogEntry> Entries, int Total, List<string> Components);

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

public sealed partial class LogFiles(AppPaths paths)
{
    private const long MaxReadBytes = 32L * 1024 * 1024;

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[([A-Z]{3})\] ([^:]*): (.*)$")]
    private static partial Regex LinePattern();

    private static bool IsSafeLogFile(FileInfo f) => (f.Attributes & FileAttributes.ReparsePoint) == 0 && f.LinkTarget is null;

    public IReadOnlyList<LogFileInfo> List()
    {
        if (!Directory.Exists(paths.LogDir)) return [];
        var seenPrefix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new DirectoryInfo(paths.LogDir).EnumerateFiles("*.log")
            .Where(IsSafeLogFile)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f =>
            {
                var main = f.Name.StartsWith(MakiLogging.MainLogPrefix, StringComparison.OrdinalIgnoreCase);
                var prefix = main ? MakiLogging.MainLogPrefix : f.Name.Split('-')[0];
                var size = seenPrefix.Add(prefix) ? CurrentLength(f) : f.Length;
                return new LogFileInfo(f.Name, size, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero), main);
            })
            .ToList();
    }

    // Windows directory metadata lags for open log files; opening the handle returns the live length.
    private static long CurrentLength(FileInfo file)
    {
        try
        {
            using var stream = OpenShared(file.FullName);
            return stream.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return file.Length;
        }
    }

    public string? Resolve(string name) =>
        Directory.Exists(paths.LogDir)
            ? new DirectoryInfo(paths.LogDir).EnumerateFiles("*.log")
                .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal) && IsSafeLogFile(f))?.FullName
            : null;

    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public static LogSlice Read(string path, LogFilter filter, int take)
    {
        using var stream = OpenShared(path);
        var skipped = stream.Length > MaxReadBytes;
        if (skipped) stream.Seek(-MaxReadBytes, SeekOrigin.End);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (skipped) reader.ReadLine();

        var kept = new Queue<LogEntry>(Math.Min(take, 1024));
        var components = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        string? time = null, level = null, component = null, message = null;
        StringBuilder? exception = null;
        long id = 0;

        void Flush()
        {
            if (time is null) return;
            DateTimeOffset.TryParseExact(time, "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed);
            var text = exception?.ToString().TrimEnd();
            var entry = new LogEntry(++id, parsed, level!, component!, message!, string.IsNullOrEmpty(text) ? null : text);
            components.Add(entry.Component);
            if (filter.Matches(entry))
            {
                total++;
                if (kept.Count == take) kept.Dequeue();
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
                (time, level, component, message) = (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value, match.Groups[4].Value);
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

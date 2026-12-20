namespace Maki.Metadata.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir(string prefix = "maki-meta-")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }

    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public override string ToString() => Path;

    public static implicit operator string(TempDir dir) => dir.Path;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Enqueue(formatter(state, exception));
}

internal static class TestKit
{
    public static readonly Encoding UTF8 = Encoding.UTF8;
    public static DateTime Utc(int y, int m, int d, int h = 0, int min = 0, int s = 0) =>
        new(y, m, d, h, min, s, DateTimeKind.Utc);

    public static DateTimeOffset UtcOff(int y, int m, int d, int h = 0, int min = 0, int s = 0) =>
        new(y, m, d, h, min, s, TimeSpan.Zero);

    public static TimeSpan Ms(double v) => TimeSpan.FromMilliseconds(v);
    public static TimeSpan Secs(double v) => TimeSpan.FromSeconds(v);
    public static TimeSpan Mins(double v) => TimeSpan.FromMinutes(v);
    public static TimeSpan Hours(double v) => TimeSpan.FromHours(v);
    public static TimeSpan Days(double v) => TimeSpan.FromDays(v);

    public static string ExecSqlite(string path, string sql)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;\n" + sql;
        cmd.ExecuteNonQuery();
        return path;
    }
}

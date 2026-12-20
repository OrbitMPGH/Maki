using Microsoft.Extensions.Logging;

namespace Maki.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir(string prefix = "maki-core-")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }

    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string Write(string relative, string content)
    {
        var full = File(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, content);
        return full;
    }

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

internal sealed class TestHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler, IHttpClientFactory
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public TestHttp(Func<HttpRequestMessage, HttpResponseMessage> send)
        : this((req, _) => Task.FromResult(send(req)))
    {
    }

    public static TestHttp Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        return send(request, ct);
    }
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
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

    public static string WriteCbz(string path, params string[] entries)
    {
        if (System.IO.Path.GetDirectoryName(path) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
        }
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var stream = zip.CreateEntry(entry).Open();
            stream.WriteByte(0xFF);
        }
        return path;
    }
}

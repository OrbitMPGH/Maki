using System.Security.Claims;
using Microsoft.Extensions.Logging;

namespace Maki.Api.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir(string prefix = "maki-test-")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }

    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string Sub(params string[] parts)
    {
        var dir = File(parts);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string Write(string relative, string content)
    {
        var full = File(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, content);
        return full;
    }

    public string WriteBytes(string relative, byte[] bytes)
    {
        var full = File(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllBytes(full, bytes);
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
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public static class TestCbz
{
    public static string Write(string path, params string[] entries)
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

    public static string Write(string path, params (string Name, byte[] Data)[] entries)
    {
        if (System.IO.Path.GetDirectoryName(path) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
        }
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(data);
        }
        return path;
    }
}

public sealed class TestHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler, IHttpClientFactory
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

public sealed class RecordingLogger<T> : ILogger<T>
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

public static class TestKit
{
    public static readonly Encoding UTF8 = Encoding.UTF8;
    public static readonly TestLocalizer Loc = new();
    public static readonly TestUserLocaleResolver LocaleRes = new();

    public static DateTime Utc(int y, int m, int d, int h = 0, int min = 0, int s = 0) =>
        new(y, m, d, h, min, s, DateTimeKind.Utc);

    public static DateTimeOffset UtcOff(int y, int m, int d, int h = 0, int min = 0, int s = 0) =>
        new(y, m, d, h, min, s, TimeSpan.Zero);

    public static TimeSpan Ms(double v) => TimeSpan.FromMilliseconds(v);
    public static TimeSpan Secs(double v) => TimeSpan.FromSeconds(v);
    public static TimeSpan Mins(double v) => TimeSpan.FromMinutes(v);
    public static TimeSpan Hours(double v) => TimeSpan.FromHours(v);
    public static TimeSpan Days(double v) => TimeSpan.FromDays(v);

    public static T Ok<T>(IActionResult? result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result).Value);
    public static BadRequestObjectResult BadReq(IActionResult? result) => Assert.IsType<BadRequestObjectResult>(result);
    public static NotFoundResult NotFoundRes(IActionResult? result) => Assert.IsType<NotFoundResult>(result);
    public static NoContentResult NoContentRes(IActionResult? result) => Assert.IsType<NoContentResult>(result);

    public static T WithUser<T>(T controller, int userId = 1, string name = "reader", string role = "Admin") where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                    new Claim(ClaimTypes.Name, name),
                    new Claim(ClaimTypes.Role, role),
                ], "test")),
            },
        };
        return controller;
    }

    internal static void Do(this TestDb db, Action<MakiDbContext> action, int? userId = null)
    {
        using var ctx = userId is { } uid ? db.NewContext(uid) : db.NewContext();
        action(ctx);
        ctx.SaveChanges();
    }

    internal static T Query<T>(this TestDb db, Func<MakiDbContext, T> query, int? userId = null)
    {
        using var ctx = userId is { } uid ? db.NewContext(uid) : db.NewContext();
        return query(ctx);
    }

    internal static RootFolder SeedRoot(this TestDb db, string path)
    {
        using var ctx = db.NewContext();
        var root = new RootFolder { Path = path };
        ctx.RootFolders.Add(root);
        ctx.SaveChanges();
        return root;
    }

    internal static Chapter SeedChapter(this TestDb db, int seriesId, decimal? number = 1m, int? volume = null, string language = "en", int? fileId = null, Action<Chapter>? configure = null)
    {
        using var ctx = db.NewContext();
        var ch = new Chapter
        {
            SeriesId = seriesId,
            Number = number,
            Volume = volume,
            Language = language,
            ChapterFileId = fileId,
        };
        configure?.Invoke(ch);
        ctx.Chapters.Add(ch);
        ctx.SaveChanges();
        return ch;
    }

    internal static ChapterFile SeedFile(this TestDb db, int seriesId, string relativePath, long size = 100, string sourceName = "mangadex", Action<ChapterFile>? configure = null)
    {
        using var ctx = db.NewContext();
        var file = new ChapterFile
        {
            SeriesId = seriesId,
            RelativePath = relativePath,
            Size = size,
            SourceName = sourceName,
            DateAdded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        configure?.Invoke(file);
        ctx.ChapterFiles.Add(file);
        ctx.SaveChanges();
        return file;
    }
}

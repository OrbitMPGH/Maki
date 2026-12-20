namespace Maki.Sources.Tests;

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

    public static string Fix(string name) => FakeHttpClientFactory.Fixture(name);

    public static byte[] BinFix(string name) => FakeHttpClientFactory.BinaryFixture(name);

    public static FakeHtmlFetcher Html(Dictionary<string, string> responses) => new(responses);

    public static FakeHttpClientFactory Http(Dictionary<string, string> responses, Dictionary<string, byte[]>? binary = null) => new(responses, binary);

    public static SourceChapter Chap(
        string source,
        string seriesId,
        string chapterId,
        decimal? number = 1m,
        string? raw = null,
        int? volume = null,
        string? title = null,
        string language = "en",
        DateTime? releaseDate = null,
        string? url = null) =>
        new(source, seriesId, chapterId, raw, number, volume, title, language, releaseDate, url);
}

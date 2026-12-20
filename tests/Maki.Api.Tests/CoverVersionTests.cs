namespace Maki.Api.Tests;
public class CoverVersionTests : IDisposable {
    private readonly TempDir _configDir = new();
    private readonly PngHttpFactory _http = new() { Width = 800, Height = 1200 };
    private readonly CoverService _covers;
    public CoverVersionTests() => _covers = new CoverService(_http, new AppPaths(_configDir), new FakeAppSettings(), NullLogger<CoverService>.Instance);
    public void Dispose() => _configDir.Dispose();
    private static string Version(string? url) => url!.Split("?v=")[1];
    [Fact] public async Task The_version_follows_the_cover_file_not_the_metadata_refresh() {
        var path = await _covers.DownloadCoverAsync(1, "https://cdn.test/a.png");
        NotNull(path);
        var first = Version(SeriesDto.CoverUrlFor(1, path, Utc(2026, 1, 1)));
        Equal(first, Version(SeriesDto.CoverUrlFor(1, path, Utc(2026, 2, 1))));
    }
    [Fact] public async Task Fetching_the_same_cover_again_keeps_the_version() {
        var path = (await _covers.DownloadCoverAsync(1, "https://cdn.test/a.png"))!;
        File.SetLastWriteTimeUtc(path, Utc(2026, 1, 1));
        var before = Version(SeriesDto.CoverUrlFor(1, path));
        await _covers.DownloadCoverAsync(1, "https://cdn.test/a.png");
        Equal(before, Version(SeriesDto.CoverUrlFor(1, path)));
        Empty(Directory.GetFiles(GetDirectoryName(path)!, "*.tmp"));
    }
    [Fact] public async Task A_changed_cover_gets_a_new_version() {
        var path = (await _covers.DownloadCoverAsync(1, "https://cdn.test/a.png"))!;
        File.SetLastWriteTimeUtc(path, Utc(2026, 1, 1));
        var before = Version(SeriesDto.CoverUrlFor(1, path));
        _http.Width = 600;
        await _covers.DownloadCoverAsync(1, "https://cdn.test/b.png");
        NotEqual(before, Version(SeriesDto.CoverUrlFor(1, path)));
    }
    [Fact] public void A_missing_file_falls_back_to_the_given_version() { var stamp = Utc(2026, 3, 4); var url = SeriesDto.CoverUrlFor(9, Combine(_configDir, "nope.jpg"), stamp); Equal(stamp.Ticks.ToString(), Version(url)); }
    [Fact] public async Task A_second_call_for_a_series_does_not_touch_the_file_again() {
        var path = (await _covers.DownloadCoverAsync(1, "https://cdn.test/a.png"))!;
        CoverVersionCache.Remove(path);
        var first = Version(SeriesDto.CoverUrlFor(1, path));
        File.SetLastWriteTimeUtc(path, Utc(2020, 1, 1));
        Equal(first, Version(SeriesDto.CoverUrlFor(1, path)));
    }
    [Fact] public async Task Deleting_the_cover_forgets_its_version() {
        var path = (await _covers.DownloadCoverAsync(1, "https://cdn.test/a.png"))!;
        var stamp = Utc(2026, 5, 6);
        NotEqual(stamp.Ticks.ToString(), Version(SeriesDto.CoverUrlFor(1, path, stamp)));
        _covers.DeleteCover(1);
        Equal(stamp.Ticks.ToString(), Version(SeriesDto.CoverUrlFor(1, path, stamp)));
    }
}

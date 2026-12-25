using Maki.Core.Sources;

namespace Maki.Api.Tests;

/// <summary>A source whose series folder holds volume archives, as Madokami's do.</summary>
internal sealed class FakeArchiveSource : ISource, IArchiveReleaseSource, ILoginSource
{
    public const string SourceName = "archives";

    public string Name => SourceName;
    public string DisplayName => "Archives";
    public string BaseUrl => "https://archives.test";
    public SourceCapabilities Capabilities { get; set; } = SourceCapabilities.None;
    public bool LoggedIn { get; set; }
    public Task<bool> HasLoginAsync(CancellationToken ct = default) => Task.FromResult(LoggedIn);
    public IReadOnlyList<string> SupportedLanguages => ["en"];

    public List<SourceReleaseFile> Files { get; set; } = [];
    public bool Complete { get; set; } = true;
    public List<SourceChapter> Chapters { get; } = [new(SourceName, "series", "loose", "100", 100, null, null, "en", null)];

    /// <summary>What the site's reader names an archive's pages.</summary>
    public Func<string, IReadOnlyList<string>> Pages { get; set; } = _ => [];
    public Action? WhileReading { get; set; }
    public List<string> Asked { get; } = [];

    /// <summary>Writes the archive asked for to the path given.</summary>
    public Func<string, string, CancellationToken, Task> OnDownload { get; set; } = (_, _, _) => throw new NotSupportedException();
    public List<string> Downloaded { get; } = [];

    public Task<ChapterListing> ListWithReleasesAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) =>
        Task.FromResult(new ChapterListing([.. Chapters], Complete: true, Releases: new ReleaseListing(Files, Complete)));

    public Task<IReadOnlyList<string>> ReadPageNamesAsync(string path, CancellationToken ct = default)
    {
        Asked.Add(path);
        WhileReading?.Invoke();
        return Task.FromResult(Pages(path));
    }

    public Task DownloadReleaseAsync(string path, string target, Action<long, long?>? progress = null, CancellationToken ct = default)
    {
        Downloaded.Add(path);
        progress?.Invoke(50, 100);
        return OnDownload(path, target, ct);
    }

    public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SourceChapter>>([.. Chapters]);

    public Func<IReadOnlyList<SourceSeriesResult>> OnSearch { get; set; } = () => throw new NotSupportedException();
    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) => Task.FromResult(OnSearch());
    public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) => throw new NotSupportedException();
}

using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Naming;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The library settings section's half of naming: formats validate before they're stored, and a
/// caller that leaves them out of the payload doesn't wipe them. The second one is not theoretical
/// — the setup wizard PUTs this section with two of its fields filled in.
/// </summary>
public class NamingSettingsTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly SettingsService _settings;

    public NamingSettingsTests() => _settings = new SettingsService(_db.ScopeFactory());

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// Only the settings store and the naming service are exercised by the library endpoints; the
    /// rest of this controller's dependencies belong to sections these tests never call.
    /// </summary>
    private SettingsController Controller() => new(
        localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(),
        settings: _settings,
        naming: new NamingService(_settings),
        flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!,
        sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!,
        embeddingStore: null!, embeddingStatus: null!, embeddingIndexer: null!,
        prebuiltIndex: null!, recoGraph: null!, recoGraphCache: null!, coReadInstaller: null!,
        coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!, readerCohortCache: null!,
        tasteVectorInstaller: null!, vectorIndexCache: null!, modelSwitcher: null!,
        db: _db.NewContext(), updateCheck: null!, currentUser: null!, userSettings: null!,
        kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
        logger: NullLogger<SettingsController>.Instance);

    private static SettingsController.LibrarySettings Payload(
        string? seriesFolderFormat = null, string? chapterFormat = null) =>
        new(WriteComicInfo: true,
            FolderNamingMode: FolderNamingMode.Rename,
            SeriesFolderFormat: seriesFolderFormat,
            ChapterFormat: chapterFormat);

    private static SettingsController.LibrarySettings Body(IActionResult result) =>
        Assert.IsType<SettingsController.LibrarySettings>(Assert.IsType<OkObjectResult>(result).Value);

    [Fact]
    public async Task Unset_formats_read_as_the_defaults()
    {
        var settings = Body(await Controller().GetLibrary(CancellationToken.None));

        Assert.Equal(NamingDefaults.SeriesFolderFormat, settings.SeriesFolderFormat);
        Assert.Equal(NamingDefaults.ChapterFormat, settings.ChapterFormat);
    }

    [Fact]
    public async Task Formats_round_trip()
    {
        await Controller().SetLibrary(
            Payload("{Series Title} [{MalId}]", "{Series Title} {Chapter Number:000}"),
            CancellationToken.None);

        var settings = Body(await Controller().GetLibrary(CancellationToken.None));
        Assert.Equal("{Series Title} [{MalId}]", settings.SeriesFolderFormat);
        Assert.Equal("{Series Title} {Chapter Number:000}", settings.ChapterFormat);
    }

    [Theory]
    [InlineData("{Nonsense}", null)]
    [InlineData("Literal only", null)]
    [InlineData("{Series Title}/{Series Year}", null)]
    [InlineData(null, "{Chapter Number:abc}")]
    [InlineData(null, "")]
    public async Task Invalid_formats_are_refused(string? seriesFolderFormat, string? chapterFormat)
    {
        var result = await Controller().SetLibrary(
            Payload(seriesFolderFormat, chapterFormat), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await _settings.GetAsync(SettingKeys.LibrarySeriesFolderFormat));
        Assert.Null(await _settings.GetAsync(SettingKeys.LibraryChapterFormat));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("Loud")]
    public async Task An_incognito_rule_outside_the_enum_is_refused(string mode)
    {
        var result = await Controller().SetLibrary(
            Payload() with { IncognitoByRating = new() { ["pornographic"] = mode } }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task A_payload_without_the_formats_leaves_them_alone()
    {
        await Controller().SetLibrary(
            Payload("{Series Title} ({Series Year})", "{Series Title} {Chapter Number}"),
            CancellationToken.None);

        // What the setup wizard sends: the two switches it knows about, nothing else.
        var result = await Controller().SetLibrary(Payload(), CancellationToken.None);

        var settings = Body(result);
        Assert.Equal("{Series Title} ({Series Year})", settings.SeriesFolderFormat);
        Assert.Equal("{Series Title} {Chapter Number}", settings.ChapterFormat);
    }

    [Fact]
    public async Task A_payload_without_the_cover_switch_leaves_it_alone()
    {
        await _settings.SetAsync(SettingKeys.LibraryWriteCoverToFolder, "true");

        await Controller().SetLibrary(Payload(), CancellationToken.None);
        Assert.Equal("true", await _settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder));

        await Controller().SetLibrary(Payload() with { WriteCoverToFolder = false }, CancellationToken.None);
        Assert.Equal("false", await _settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder));
    }

    [Fact]
    public async Task Preview_renders_both_formats_against_the_sample()
    {
        var result = await Controller().PreviewNaming(
            new SettingsController.NamingPreviewRequest(
                "{Series Title} ({Series Year})", "{Series Title} {Chapter Number:000}"),
            CancellationToken.None);

        var preview = Assert.IsType<SettingsController.NamingPreviewResponse>(
            Assert.IsType<OkObjectResult>(result).Value);

        var sample = NamingDefaults.SampleContext();
        Assert.Equal(NamingFormatter.Format("{Series Title} ({Series Year})", sample), preview.SeriesFolder);
        Assert.Equal(
            NamingFormatter.Format("{Series Title} {Chapter Number:000}", sample) + NamingDefaults.ChapterExtension,
            preview.ChapterFile);
        Assert.DoesNotContain("{", preview.SeriesFolder);
        Assert.DoesNotContain("{", preview.ChapterFile);
        Assert.Empty(preview.SeriesFolderErrors);
        Assert.Empty(preview.ChapterErrors);
    }

    [Fact]
    public async Task Preview_reports_what_a_save_would_refuse()
    {
        var result = await Controller().PreviewNaming(
            new SettingsController.NamingPreviewRequest("{Nope}", null), CancellationToken.None);

        var preview = Assert.IsType<SettingsController.NamingPreviewResponse>(
            Assert.IsType<OkObjectResult>(result).Value);

        Assert.NotEmpty(preview.SeriesFolderErrors);
        Assert.Empty(preview.ChapterErrors);
    }

    [Fact]
    public void Every_token_comes_back_with_an_example()
    {
        var result = Assert.IsType<OkObjectResult>(Controller().GetNamingTokens());
        var tokens = Assert.IsAssignableFrom<IEnumerable<SettingsController.NamingTokenDto>>(result.Value)
            .ToList();

        Assert.Equal(NamingTokens.All.Count, tokens.Count);
        Assert.All(tokens, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));
        Assert.Contains(tokens, t => t.Token == "{Series Title}" && t.Example == NamingDefaults.SampleContext().Series.Title);
        Assert.Contains(tokens, t => t.Category == NamingTokenCategory.SeriesId);
    }

    [Fact]
    public async Task A_stored_format_that_no_longer_validates_falls_back_to_the_default()
    {
        // Only reachable by hand-editing the database or by a token being removed in an upgrade —
        // either way, junk names are worse than the default.
        await _settings.SetAsync(SettingKeys.LibraryChapterFormat, "{Gone Away}");

        Assert.Equal(NamingDefaults.ChapterFormat,
            await new NamingService(_settings).ChapterFormatAsync());
    }

    [Fact]
    public async Task Chapter_title_format_defaults_to_blank_round_trips_and_clears_back_to_automatic()
    {
        var initial = Body(await Controller().GetLibrary(CancellationToken.None));
        Assert.Equal(string.Empty, initial.ChapterTitleFormat);

        await Controller().SetLibrary(
            Payload() with { ChapterTitleFormat = "<{Chapter Title}|Chapter {Chapter Number}>" },
            CancellationToken.None);
        var saved = Body(await Controller().GetLibrary(CancellationToken.None));
        Assert.Equal("<{Chapter Title}|Chapter {Chapter Number}>", saved.ChapterTitleFormat);

        // Omitting the field keeps the stored format untouched.
        var unchanged = Body(await Controller().SetLibrary(Payload(), CancellationToken.None));
        Assert.Equal("<{Chapter Title}|Chapter {Chapter Number}>", unchanged.ChapterTitleFormat);

        // Sending empty string resets back to Automatic.
        var cleared = Body(await Controller().SetLibrary(
            Payload() with { ChapterTitleFormat = "" }, CancellationToken.None));
        Assert.Equal(string.Empty, cleared.ChapterTitleFormat);
        Assert.Null(await new NamingService(_settings).ChapterTitleFormatAsync());
    }

    [Theory]
    [InlineData("{Series Title}")]
    [InlineData("Chapter {Chapter Number} [{Chapter Group}]")]
    [InlineData("<{Chapter Title}|>")]
    public async Task Invalid_chapter_title_format_is_refused(string badFormat)
    {
        var result = await Controller().SetLibrary(
            Payload() with { ChapterTitleFormat = badFormat }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await _settings.GetAsync(SettingKeys.LibraryChapterTitleFormat));
    }

    [Fact]
    public async Task Preview_renders_titled_untitled_and_oneshot_chapter_titles()
    {
        var result = await Controller().PreviewNaming(
            new SettingsController.NamingPreviewRequest(
                null, null, "<Volume {Chapter Volume}, >Chapter {Chapter Number}<: {Chapter Title}>"),
            CancellationToken.None);

        var preview = Assert.IsType<SettingsController.NamingPreviewResponse>(
            Assert.IsType<OkObjectResult>(result).Value);

        Assert.Empty(preview.ChapterTitleErrors!);
        Assert.Equal("Volume 3, Chapter 24: The Chapter Title", preview.ChapterTitleTitled);
        Assert.Equal("Chapter 24", preview.ChapterTitleUntitled);
        Assert.Equal("The One-Shot", preview.ChapterTitleOneShot);
    }

    [Fact]
    public void Token_list_marks_display_allowed_tokens_and_unsanitized_examples()
    {
        var result = Assert.IsType<OkObjectResult>(Controller().GetNamingTokens());
        var tokens = Assert.IsAssignableFrom<IEnumerable<SettingsController.NamingTokenDto>>(result.Value).ToList();

        Assert.Contains(tokens, t => t.Token == "{Chapter Number}" && t.AllowInDisplay);
        Assert.Contains(tokens, t => t.Token == "{Series Title}" && t.AllowInDisplay && t.DisplayExample == "The Series Title's!");
        Assert.Contains(tokens, t => t.Token == "{Chapter Group}" && !t.AllowInDisplay);
        Assert.Contains(tokens, t => t.Token == "{MalId}" && !t.AllowInDisplay);
    }
}

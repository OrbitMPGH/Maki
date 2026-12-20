using Maki.Core.Naming;
namespace Maki.Api.Tests;
public class NamingSettingsTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly SettingsService _settings;
    public NamingSettingsTests() => _settings = new SettingsService(_db.ScopeFactory());
    public void Dispose() => _db.Dispose();
    private SettingsController Controller() => new(localizer: Loc, userLocales: LocaleRes, settings: _settings, naming: new NamingService(_settings), flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!,
        embeddingStore: null!, embeddingStatus: null!, embeddingIndexer: null!,
        prebuiltIndex: null!, recoGraph: null!, recoGraphCache: null!, coReadInstaller: null!,
        coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!, readerCohortCache: null!,
        tasteVectorInstaller: null!, vectorIndexCache: null!, modelSwitcher: null!,
        db: _db.NewContext(), updateCheck: null!, currentUser: null!, userSettings: null!,
        kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
        logger: NullLogger<SettingsController>.Instance);
    private static SettingsController.LibrarySettings Payload(string? seriesFolderFormat = null, string? chapterFormat = null) => new(WriteComicInfo: true, FolderNamingMode: FolderNamingMode.Rename, SeriesFolderFormat: seriesFolderFormat, ChapterFormat: chapterFormat);
    private static SettingsController.LibrarySettings Body(IActionResult result) => IsType<SettingsController.LibrarySettings>(IsType<OkObjectResult>(result).Value);
    [Fact] public async Task Unset_formats_read_as_the_defaults() { var settings = Body(await Controller().GetLibrary(default)); Equal(NamingDefaults.SeriesFolderFormat, settings.SeriesFolderFormat); Equal(NamingDefaults.ChapterFormat, settings.ChapterFormat); }
    [Fact] public async Task Formats_round_trip() {
        await Controller().SetLibrary(Payload("{Series Title} [{MalId}]", "{Series Title} {Chapter Number:000}"), default);
        var settings = Body(await Controller().GetLibrary(default));
        Equal("{Series Title} [{MalId}]", settings.SeriesFolderFormat);
        Equal("{Series Title} {Chapter Number:000}", settings.ChapterFormat);
    }
    [Theory] [InlineData("{Nonsense}", null)]
    [InlineData("Literal only", null)]
    [InlineData("{Series Title}/{Series Year}", null)]
    [InlineData(null, "{Chapter Number:abc}")]
    [InlineData(null, "")]
    public async Task Invalid_formats_are_refused(string? seriesFolderFormat, string? chapterFormat) {
        BadReq(await Controller().SetLibrary(Payload(seriesFolderFormat, chapterFormat), default));
        Null(await _settings.GetAsync(SettingKeys.LibrarySeriesFolderFormat));
        Null(await _settings.GetAsync(SettingKeys.LibraryChapterFormat));
    }
    [Theory] [InlineData("7")]
    [InlineData("Loud")]
    public async Task An_incognito_rule_outside_the_enum_is_refused(string mode) {
        var result = await Controller().SetLibrary(Payload() with { IncognitoByRating = new() { ["pornographic"] = mode } }, default);
        BadReq(result);
    }
    [Fact] public async Task A_payload_without_the_formats_leaves_them_alone() {
        await Controller().SetLibrary(Payload("{Series Title} ({Series Year})", "{Series Title} {Chapter Number}"), default);
        var result = await Controller().SetLibrary(Payload(), default);
        var settings = Body(result);
        Equal("{Series Title} ({Series Year})", settings.SeriesFolderFormat);
        Equal("{Series Title} {Chapter Number}", settings.ChapterFormat);
    }
    [Fact] public async Task A_payload_without_the_cover_switch_leaves_it_alone() {
        await _settings.SetAsync(SettingKeys.LibraryWriteCoverToFolder, "true");
        await Controller().SetLibrary(Payload(), default);
        Equal("true", await _settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder));
        await Controller().SetLibrary(Payload() with { WriteCoverToFolder = false }, default);
        Equal("false", await _settings.GetAsync(SettingKeys.LibraryWriteCoverToFolder));
    }
    [Fact] public async Task Preview_renders_both_formats_against_the_sample() {
        var result = await Controller().PreviewNaming(new SettingsController.NamingPreviewRequest("{Series Title} ({Series Year})", "{Series Title} {Chapter Number:000}"), default);
        var preview = IsType<SettingsController.NamingPreviewResponse>(IsType<OkObjectResult>(result).Value);
        var sample = NamingDefaults.SampleContext();
        Equal(NamingFormatter.Format("{Series Title} ({Series Year})", sample), preview.SeriesFolder);
        Equal(NamingFormatter.Format("{Series Title} {Chapter Number:000}", sample) + NamingDefaults.ChapterExtension, preview.ChapterFile);
        DoesNotContain("{", preview.SeriesFolder);
        DoesNotContain("{", preview.ChapterFile);
        Empty(preview.SeriesFolderErrors);
        Empty(preview.ChapterErrors);
    }
    [Fact] public async Task Preview_reports_what_a_save_would_refuse() {
        var result = await Controller().PreviewNaming(new SettingsController.NamingPreviewRequest("{Nope}", null), default);
        var preview = IsType<SettingsController.NamingPreviewResponse>(IsType<OkObjectResult>(result).Value);
        NotEmpty(preview.SeriesFolderErrors);
        Empty(preview.ChapterErrors);
    }
    [Fact] public void Every_token_comes_back_with_an_example() {
        var result = IsType<OkObjectResult>(Controller().GetNamingTokens());
        var tokens = IsAssignableFrom<IEnumerable<SettingsController.NamingTokenDto>>(result.Value).ToList();
        Equal(NamingTokens.All.Count, tokens.Count);
        All(tokens, t => False(string.IsNullOrWhiteSpace(t.Description)));
        Contains(tokens, t => t.Token == "{Series Title}" && t.Example == NamingDefaults.SampleContext().Series.Title);
        Contains(tokens, t => t.Category == NamingTokenCategory.SeriesId);
    }
    [Fact] public async Task A_stored_format_that_no_longer_validates_falls_back_to_the_default() {
        await _settings.SetAsync(SettingKeys.LibraryChapterFormat, "{Gone Away}");
        Equal(NamingDefaults.ChapterFormat, await new NamingService(_settings).ChapterFormatAsync());
    }
    [Fact] public async Task Chapter_title_format_defaults_to_blank_round_trips_and_clears_back_to_automatic() {
        var initial = Body(await Controller().GetLibrary(default));
        Equal(string.Empty, initial.ChapterTitleFormat);
        await Controller().SetLibrary(Payload() with { ChapterTitleFormat = "<{Chapter Title}|Chapter {Chapter Number}>" }, default);
        var saved = Body(await Controller().GetLibrary(default));
        Equal("<{Chapter Title}|Chapter {Chapter Number}>", saved.ChapterTitleFormat);
        var unchanged = Body(await Controller().SetLibrary(Payload(), default));
        Equal("<{Chapter Title}|Chapter {Chapter Number}>", unchanged.ChapterTitleFormat);
        var cleared = Body(await Controller().SetLibrary(Payload() with { ChapterTitleFormat = "" }, default));
        Equal(string.Empty, cleared.ChapterTitleFormat);
        Null(await new NamingService(_settings).ChapterTitleFormatAsync());
    }
    [Theory] [InlineData("{Series Title}")]
    [InlineData("Chapter {Chapter Number} [{Chapter Group}]")]
    [InlineData("<{Chapter Title}|>")]
    public async Task Invalid_chapter_title_format_is_refused(string badFormat) {
        var result = await Controller().SetLibrary(Payload() with { ChapterTitleFormat = badFormat }, default);
        BadReq(result);
        Null(await _settings.GetAsync(SettingKeys.LibraryChapterTitleFormat));
    }
    [Fact] public async Task Preview_renders_titled_untitled_and_oneshot_chapter_titles() {
        var result = await Controller().PreviewNaming(new SettingsController.NamingPreviewRequest(null, null, "<Volume {Chapter Volume}, >Chapter {Chapter Number}<: {Chapter Title}>"), default);
        var preview = IsType<SettingsController.NamingPreviewResponse>(IsType<OkObjectResult>(result).Value);
        Empty(preview.ChapterTitleErrors!);
        Equal("Volume 3, Chapter 24: The Chapter Title", preview.ChapterTitleTitled);
        Equal("Chapter 24", preview.ChapterTitleUntitled);
        Equal("The One-Shot", preview.ChapterTitleOneShot);
    }
    [Fact] public void Token_list_marks_display_allowed_tokens_and_unsanitized_examples() {
        var result = IsType<OkObjectResult>(Controller().GetNamingTokens());
        var tokens = IsAssignableFrom<IEnumerable<SettingsController.NamingTokenDto>>(result.Value).ToList();
        Contains(tokens, t => t.Token == "{Chapter Number}" && t.AllowInDisplay);
        Contains(tokens, t => t.Token == "{Series Title}" && t.AllowInDisplay && t.DisplayExample == "The Series Title's!");
        Contains(tokens, t => t.Token == "{Chapter Group}" && !t.AllowInDisplay);
        Contains(tokens, t => t.Token == "{MalId}" && !t.AllowInDisplay);
    }
}

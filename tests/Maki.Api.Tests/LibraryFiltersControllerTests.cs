using System.Text.Json;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Saved Library filter presets — round-tripping the spec and surviving a bad one.</summary>
public class LibraryFiltersControllerTests : IDisposable
{
    /// <summary>Presets are private to a user now, so the controller under test needs one.</summary>
    private const int TestUser = 1;

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private LibraryFiltersController Controller() =>
        new(new TestLocalizer(), _db.NewContext(TestUser), NullLogger<LibraryFiltersController>.Instance);

    private static T Body<T>(IActionResult result) => (T)((OkObjectResult)result).Value!;

    /// <summary>Whether a series with this status, carrying tag 3 and behind, passes the filter.</summary>
    private static bool Matches(LibraryFilterSpec spec, string status)
    {
        var row = new SeriesDto(
            Id: 1, Title: "Row", DisplayTitle: "Row", SortTitle: "row", OriginalTitle: null,
            AltTitles: null, Status: status, Type: "manga", Overview: null, Year: 2020, Genres: [],
            MetadataTags: [], ContentRating: "safe", TagIds: [3], Monitored: true, MonitorNewItems: "All",
            RootFolderId: 1, FolderName: "Row", RootFolderPath: null, CoverUrl: null, TotalChapters: null,
            TotalVolumes: null, AuthorStory: null, AuthorArt: null, Publisher: null, Rating: null, MangaBakaId: null,
            AniListId: null, MalId: null, KitsuId: null, Links: null, NumberingClash: null,
            Added: DateTime.UtcNow, WantedChapterCount: 10, ChapterFileCount: 5, KnownChapterCount: 10,
            QueuedCount: 0, DownloadingCount: 0, HasAnime: false, AnimeName: null, AnimeStart: null, AnimeEnd: null);
        return LibraryFilterEvaluator.Matches(row, spec, new LibraryFilterContext(false, "erotica", DateTime.UtcNow));
    }

    [Fact]
    public async Task Create_rejects_a_blank_name()
    {
        var result = await Controller().Create(
            new SaveFilterRequest("  ", new LibraryFilterSpec()), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Create_round_trips_every_field_of_the_spec()
    {
        var spec = new LibraryFilterSpec(
            Query: "berserk", Status: "Ongoing", TagIds: [1, 2], TagMatch: "all",
            Monitored: "monitored", Completeness: "behind", Sort: "read",
            Genres: ["Action", "Drama"], GenreMatch: "all",
            MetadataTags: ["Revenge"], MetadataTagMatch: "all",
            ReadMin: 10, ReadMax: 90,
            ChapterMin: 1, ChapterMax: 20, ChapterMode: "total",
            ContentRatings: ["safe"],
            Sources: ["mangadex", "asura"], SourceMatch: "all", SourceState: "hasDisabled",
            FileSources: ["mangapill"], FileSourceMatch: "all", QualityProfile: "7",
            Types: [SeriesTypes.Manhwa, SeriesTypes.Manhua],
            ExcludeTagIds: [4, 5], ExcludeGenres: ["Horror"], UntaggedOnly: true,
            SortDir: "asc",
            RatingState: "rated", RatingMin: 7, RatingMax: 9, CommunityRatingMin: 7.5, CommunityRatingMax: 9.5,
            YearMin: 1995, YearMax: 2005, Credits: ["Kentaro Miura"], Publishers: ["Hakusensha"],
            RootFolderIds: [2, 3], Incognito: "on", Muted: "muted", Anime: "has", NumberingClash: "clash",
            Overrides: ["readCleanup", "pageConversion"], AddedWithinDays: 30, GroupBy: "tag",
            Statuses: ["Ongoing", "Hiatus"]);

        var created = Body<SavedFilterDto>(
            await Controller().Create(new SaveFilterRequest("Ongoing & behind", spec), CancellationToken.None));
        var listed = Body<IEnumerable<SavedFilterDto>>(await Controller().List(CancellationToken.None)).Single();

        Assert.Equal("Ongoing & behind", created.Name);
        // Compared as JSON: the record's generated equality compares its lists by reference.
        Assert.Equal(JsonSerializer.Serialize(spec), JsonSerializer.Serialize(listed.Spec));
    }

    [Theory]
    // camelCase is what current builds store; PascalCase is what the first release of saved
    // filters wrote, and it has to keep applying rather than silently reading as "no filter".
    [InlineData("""{"query":"","status":"Ongoing","tagIds":[3],"tagMatch":"any","monitored":"all","completeness":"behind","sort":"added"}""")]
    [InlineData("""{"Query":"","Status":"Ongoing","TagIds":[3],"TagMatch":"any","Monitored":"all","Completeness":"behind","Sort":"added"}""")]
    public async Task A_spec_saved_before_the_newer_fields_existed_reads_back_with_defaults(string stored)
    {
        using (var db = _db.NewContext())
        {
            db.SavedFilters.Add(new SavedFilter { UserId = 1, Name = "Old preset", Spec = stored, Created = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var listed = Body<IEnumerable<SavedFilterDto>>(await Controller().List(CancellationToken.None)).Single();

        Assert.Equal("Ongoing", listed.Spec.Status);
        Assert.Equal([3], listed.Spec.TagIds);
        Assert.Null(listed.Spec.Genres);
        Assert.Equal("any", listed.Spec.GenreMatch);
        Assert.Equal(0, listed.Spec.ReadMin);
        Assert.Equal("all", listed.Spec.RatingState);
        Assert.Equal(10, listed.Spec.CommunityRatingMax);
        Assert.Equal(100, listed.Spec.ReadMax);
        // Absent source filters have to read as "unfiltered", not as an empty list — the grid
        // treats an empty selection as "don't filter" but a present-and-empty one is the same
        // shape, so the defaults are what keep an old preset from matching nothing.
        Assert.Null(listed.Spec.Sources);
        Assert.Null(listed.Spec.FileSources);
        Assert.Equal("all", listed.Spec.SourceState);
        Assert.Equal("any", listed.Spec.SourceMatch);
        Assert.Equal("all", listed.Spec.QualityProfile);
        // Same reasoning for the chapter window: null ends mean "unbounded", and a 0 would
        // silently turn an old preset into a filter with a real lower bound.
        Assert.Null(listed.Spec.ChapterMin);
        Assert.Null(listed.Spec.ChapterMax);
        Assert.Equal("downloaded", listed.Spec.ChapterMode);
        Assert.Equal("", listed.Spec.SortDir);
        Assert.Null(listed.Spec.ExcludeTagIds);
        Assert.Null(listed.Spec.ExcludeGenres);
        Assert.False(listed.Spec.UntaggedOnly);
        Assert.Null(listed.Spec.YearMin);
        Assert.Null(listed.Spec.YearMax);
        Assert.Null(listed.Spec.Credits);
        Assert.Null(listed.Spec.Publishers);
        Assert.Null(listed.Spec.RootFolderIds);
        Assert.Equal("all", listed.Spec.Incognito);
        Assert.Equal("all", listed.Spec.Muted);
        Assert.Equal("all", listed.Spec.Anime);
        Assert.Equal("all", listed.Spec.NumberingClash);
        Assert.Null(listed.Spec.Overrides);
        Assert.Null(listed.Spec.AddedWithinDays);
        Assert.Equal("none", listed.Spec.GroupBy);
        // Null, so the one status above still decides.
        Assert.Null(listed.Spec.Statuses);
        Assert.True(Matches(listed.Spec, "Ongoing"));
        Assert.False(Matches(listed.Spec, "Hiatus"));
    }

    [Fact]
    public async Task Update_replaces_the_spec()
    {
        var created = Body<SavedFilterDto>(await Controller().Create(
            new SaveFilterRequest("Preset", new LibraryFilterSpec(Status: "Ongoing")), CancellationToken.None));

        var updated = Body<SavedFilterDto>(await Controller().Update(
            created.Id, new SaveFilterRequest("Preset", new LibraryFilterSpec(Status: "Completed")),
            CancellationToken.None));

        Assert.Equal("Completed", updated.Spec.Status);
    }

    [Fact]
    public async Task An_unreadable_spec_serves_an_empty_one_rather_than_failing_the_list()
    {
        using (var db = _db.NewContext())
        {
            db.SavedFilters.Add(new SavedFilter { UserId = 1, Name = "Broken", Spec = "not json", Created = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var listed = Body<IEnumerable<SavedFilterDto>>(await Controller().List(CancellationToken.None)).Single();

        Assert.Equal("Broken", listed.Name);
        Assert.Equal("all", listed.Spec.Status);
    }

    private async Task<SavedFilterDto> Make(LibraryFiltersController controller, string name) =>
        Body<SavedFilterDto>(await controller.Create(
            new SaveFilterRequest(name, new LibraryFilterSpec()), CancellationToken.None));

    private async Task<List<SavedFilterDto>> Listed(LibraryFiltersController controller) =>
        Body<IEnumerable<SavedFilterDto>>(await controller.List(CancellationToken.None)).ToList();

    [Fact]
    public async Task Setting_a_default_clears_the_previous_one_and_clearing_leaves_none()
    {
        var first = await Make(Controller(), "One");
        var second = await Make(Controller(), "Two");

        await Controller().SetDefault(first.Id, new SetDefaultFilterRequest(true), CancellationToken.None);
        await Controller().SetDefault(second.Id, new SetDefaultFilterRequest(true), CancellationToken.None);
        var listed = await Listed(Controller());
        Assert.Equal(["Two"], listed.Where(f => f.IsDefault).Select(f => f.Name));

        await Controller().SetDefault(second.Id, new SetDefaultFilterRequest(false), CancellationToken.None);
        Assert.DoesNotContain(await Listed(Controller()), f => f.IsDefault);
    }

    [Fact]
    public async Task Reorder_applies_the_given_order_and_keeps_unlisted_presets_after_it()
    {
        var a = await Make(Controller(), "A");
        var b = await Make(Controller(), "B");
        var c = await Make(Controller(), "C");

        await Controller().Reorder(new ReorderFiltersRequest([c.Id, a.Id]), CancellationToken.None);

        Assert.Equal(["C", "A", "B"], (await Listed(Controller())).Select(f => f.Name));
        Assert.Equal(b.Id, (await Listed(Controller()))[2].Id);
    }

    [Fact]
    public async Task Another_users_presets_cannot_be_reordered_or_made_default()
    {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        LibraryFiltersController As(int user) =>
            new(new TestLocalizer(), _db.NewContext(user), NullLogger<LibraryFiltersController>.Instance);
        var theirs = await Make(As(alice), "Alice's");
        var mine = await Make(As(bob), "Bob's");

        Assert.IsType<NotFoundResult>(
            await As(bob).Reorder(new ReorderFiltersRequest([mine.Id, theirs.Id]), CancellationToken.None));
        Assert.IsType<NotFoundResult>(
            await As(bob).SetDefault(theirs.Id, new SetDefaultFilterRequest(true), CancellationToken.None));
        Assert.DoesNotContain(await Listed(As(alice)), f => f.IsDefault);
    }

    [Fact]
    public async Task Another_user_cannot_rename_or_delete_a_preset()
    {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        LibraryFiltersController As(int user) =>
            new(new TestLocalizer(), _db.NewContext(user), NullLogger<LibraryFiltersController>.Instance);
        var theirs = await Make(As(alice), "Alice's");

        Assert.IsType<NotFoundResult>(await As(bob).Update(
            theirs.Id, new SaveFilterRequest("Hijacked", new LibraryFilterSpec()), CancellationToken.None));
        Assert.IsType<NotFoundResult>(await As(bob).Delete(theirs.Id, CancellationToken.None));
        Assert.Equal(["Alice's"], (await Listed(As(alice))).Select(f => f.Name));
    }

    [Fact]
    public async Task Delete_removes_the_preset()
    {
        var created = Body<SavedFilterDto>(await Controller().Create(
            new SaveFilterRequest("Preset", new LibraryFilterSpec()), CancellationToken.None));

        await Controller().Delete(created.Id, CancellationToken.None);

        Assert.Empty(Body<IEnumerable<SavedFilterDto>>(await Controller().List(CancellationToken.None)));
    }

    [Fact]
    public async Task Restore_brings_a_deleted_preset_back_under_its_id_place_and_default()
    {
        var spec = new LibraryFilterSpec(Status: "Ongoing");
        var first = Body<SavedFilterDto>(await Controller().Create(new SaveFilterRequest("First", spec), CancellationToken.None));
        var second = Body<SavedFilterDto>(await Controller().Create(new SaveFilterRequest("Second", spec), CancellationToken.None));
        await Controller().Create(new SaveFilterRequest("Third", spec), CancellationToken.None);
        await Controller().SetDefault(second.Id, new SetDefaultFilterRequest(true), CancellationToken.None);
        await Controller().Delete(second.Id, CancellationToken.None);
        await Controller().SetDefault(first.Id, new SetDefaultFilterRequest(true), CancellationToken.None);

        var restored = Body<SavedFilterDto>(await Controller().Restore(
            new RestoreFilterRequest(second.Id, "Second", spec, 1, IsDefault: true), CancellationToken.None));
        var listed = Body<IEnumerable<SavedFilterDto>>(await Controller().List(CancellationToken.None)).ToList();

        Assert.Equal(second.Id, restored.Id);
        Assert.Equal(["First", "Second", "Third"], listed.Select(f => f.Name));
        Assert.Equal([false, true, false], listed.Select(f => f.IsDefault));
    }

    // An id the table never issued moved the AUTOINCREMENT sequence; at int.MaxValue every later preset
    // insert by anyone failed (bug hunt L11-01).
    [Fact]
    public async Task Restore_takes_a_new_id_for_one_the_table_never_issued()
    {
        var restored = Body<SavedFilterDto>(await Controller().Restore(
            new RestoreFilterRequest(int.MaxValue, "Back", new LibraryFilterSpec(), 0, IsDefault: false), CancellationToken.None));
        var next = Body<SavedFilterDto>(await Controller().Create(
            new SaveFilterRequest("Next", new LibraryFilterSpec()), CancellationToken.None));

        Assert.NotEqual(int.MaxValue, restored.Id);
        Assert.True(next.Id > restored.Id);
    }

    [Fact]
    public async Task Restore_takes_a_new_id_when_the_old_one_is_in_use()
    {
        var kept = Body<SavedFilterDto>(await Controller().Create(
            new SaveFilterRequest("Kept", new LibraryFilterSpec()), CancellationToken.None));

        var restored = Body<SavedFilterDto>(await Controller().Restore(
            new RestoreFilterRequest(kept.Id, "Back", new LibraryFilterSpec(), 0, IsDefault: false), CancellationToken.None));

        Assert.NotEqual(kept.Id, restored.Id);
        Assert.Equal(2, Body<IEnumerable<SavedFilterDto>>(await Controller().List(CancellationToken.None)).Count());
    }
}

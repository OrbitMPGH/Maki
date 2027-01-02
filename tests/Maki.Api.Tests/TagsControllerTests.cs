using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Data;
using Maki.Core.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>
/// User tag CRUD and bulk assignment. Runs against real SQLite, which is the point for the list
/// queries: reading the many-to-many through the skip navigation compiles to a SQL APPLY that
/// SQLite rejects at runtime, and only a real provider catches that.
/// </summary>
public class TagsControllerTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private TagsController Controller() => NewController(_db.NewContext());

    private static TagsController NewController(MakiDbContext db) => new(new TestLocalizer(), db, new TagService(db));

    private static T Body<T>(IActionResult result) => (T)((OkObjectResult)result).Value!;

    private async Task<TagDto> CreateTag(string label)
    {
        var result = await Controller().Create(new CreateTagRequest(label), CancellationToken.None);
        return Body<TagDto>(result);
    }

    [Fact]
    public async Task A_tag_can_be_renamed_to_other_capitals_but_not_onto_another_tag()
    {
        var tag = await CreateTag("action");
        await CreateTag("Drama");

        var renamed = await Controller().Update(tag.Id, new UpdateTagRequest("Action", null), CancellationToken.None);
        Assert.Equal("Action", Body<TagDto>(renamed).Label);

        Assert.IsType<BadRequestObjectResult>(
            await Controller().Update(tag.Id, new UpdateTagRequest("drama", null), CancellationToken.None));
    }

    [Fact]
    public async Task A_link_another_save_added_first_is_kept_instead_of_failing()
    {
        var tag = await CreateTag("Action");
        int seriesId;
        using (var db = _db.NewContext())
        {
            var series = new Series { Title = "Frieren", SortTitle = "frieren", RootFolder = new RootFolder { Path = "/library" } };
            db.Series.Add(series);
            await db.SaveChangesAsync();
            seriesId = series.Id;
        }

        using var saving = _db.NewContext();
        var attempts = 0;
        var linked = await TagService.SaveLinksAsync(saving, async () =>
        {
            attempts++;
            var series = await saving.Series.Include(s => s.UserTags).SingleAsync(s => s.Id == seriesId);
            series.UserTags.Clear();
            series.UserTags.Add(await saving.Tags.SingleAsync(t => t.Id == tag.Id));
            if (attempts == 1)
            {
                using var other = _db.NewContext();
                other.SeriesTags.Add(new SeriesTag { SeriesId = seriesId, TagId = tag.Id });
                await other.SaveChangesAsync();
            }

            await saving.SaveChangesAsync();
            return series.UserTags.Count;
        });

        Assert.Equal((2, 1), (attempts, linked));
        using var check = _db.NewContext();
        Assert.Equal(1, await check.SeriesTags.CountAsync());
    }

    [Fact]
    public async Task Create_rejects_a_blank_label()
    {
        var result = await Controller().Create(new CreateTagRequest("  "), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Create_returns_the_existing_tag_for_a_duplicate_label()
    {
        var first = await CreateTag("Action");
        var second = await CreateTag("action");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("Action", second.Label);
        using var db = _db.NewContext();
        Assert.Equal(1, await db.Tags.CountAsync());
    }

    // A label used only in folders the caller cannot open can name one of their series (bug hunt L20-07).
    [Fact]
    public async Task List_leaves_out_a_tag_used_only_on_series_the_caller_cannot_see()
    {
        var tag = await CreateTag("Action");
        var unused = await CreateTag("Unused");
        var seriesId = _db.SeedSeries("Berserk");
        var restricted = _db.SeedUser("restricted", allRootFolders: false);

        using (var db = _db.NewContext())
        {
            db.SeriesTags.Add(new SeriesTag { SeriesId = seriesId, TagId = tag.Id });
            await db.SaveChangesAsync();
        }

        var controller = NewController(_db.NewContext(restricted, allRootFolders: false));
        var tags = Body<IEnumerable<TagDto>>(await controller.List(CancellationToken.None)).ToList();

        Assert.DoesNotContain(tags, t => t.Id == tag.Id);
        Assert.Equal(0, tags.Single(t => t.Id == unused.Id).SeriesCount);
    }

    [Fact]
    public async Task List_reports_how_many_series_carry_each_tag()
    {
        var tag = await CreateTag("Action");
        var other = await CreateTag("Hiatus");
        var seriesId = _db.SeedSeries("Berserk");
        _db.SeedSeries("Vagabond");

        using (var db = _db.NewContext())
        {
            db.SeriesTags.Add(new SeriesTag { SeriesId = seriesId, TagId = tag.Id });
            await db.SaveChangesAsync();
        }

        var tags = Body<IEnumerable<TagDto>>(await Controller().List(CancellationToken.None)).ToList();

        Assert.Equal(1, tags.Single(t => t.Id == tag.Id).SeriesCount);
        Assert.Equal(0, tags.Single(t => t.Id == other.Id).SeriesCount);
    }

    [Fact]
    public async Task Update_rejects_a_label_another_tag_already_uses()
    {
        await CreateTag("Action");
        var second = await CreateTag("Drama");

        var result = await Controller().Update(second.Id, new UpdateTagRequest(Label: "action"), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Update_renames_and_recolours()
    {
        var tag = await CreateTag("Action");

        var updated = Body<TagDto>(
            await Controller().Update(tag.Id, new UpdateTagRequest("Shounen", "teal"), CancellationToken.None));

        Assert.Equal("Shounen", updated.Label);
        Assert.Equal("teal", updated.Color);
    }

    [Fact]
    public async Task Bulk_adds_and_removes_in_one_pass()
    {
        var keep = await CreateTag("Keep");
        var drop = await CreateTag("Drop");
        var first = _db.SeedSeries("Berserk");
        var second = _db.SeedSeries("Vagabond");

        using (var db = _db.NewContext())
        {
            db.SeriesTags.Add(new SeriesTag { SeriesId = first, TagId = drop.Id });
            await db.SaveChangesAsync();
        }

        await Controller().Bulk(
            new BulkTagRequest([first, second], Add: [keep.Id], Remove: [drop.Id]), CancellationToken.None);

        using var check = _db.NewContext();
        var links = await check.SeriesTags.ToListAsync();
        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Equal(keep.Id, l.TagId));
    }

    [Fact]
    public async Task Bulk_is_idempotent_for_a_tag_the_series_already_has()
    {
        var tag = await CreateTag("Action");
        var seriesId = _db.SeedSeries("Berserk");

        await Controller().Bulk(new BulkTagRequest([seriesId], Add: [tag.Id]), CancellationToken.None);
        await Controller().Bulk(new BulkTagRequest([seriesId], Add: [tag.Id]), CancellationToken.None);

        using var db = _db.NewContext();
        Assert.Equal(1, await db.SeriesTags.CountAsync());
    }

    [Fact]
    public async Task Bulk_rejects_unknown_tag_ids()
    {
        var seriesId = _db.SeedSeries("Berserk");

        var result = await Controller().Bulk(new BulkTagRequest([seriesId], Add: [404]), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Delete_unlinks_the_tag_from_every_series()
    {
        var tag = await CreateTag("Action");
        var seriesId = _db.SeedSeries("Berserk");
        await Controller().Bulk(new BulkTagRequest([seriesId], Add: [tag.Id]), CancellationToken.None);

        await Controller().Delete(tag.Id, CancellationToken.None);

        using var db = _db.NewContext();
        Assert.Empty(await db.Tags.ToListAsync());
        Assert.Empty(await db.SeriesTags.ToListAsync());
        Assert.NotNull(await db.Series.FindAsync(seriesId));
    }

    // A connection without tags covers every series, so losing its only one would widen it.
    [Fact]
    public async Task The_only_tag_of_a_notification_connection_cannot_be_deleted()
    {
        var only = await CreateTag("Kids");
        var other = await CreateTag("Action");
        using (var db = _db.NewContext())
        {
            db.Notifications.Add(new Notification { Name = "Family chat", Tags = [new NotificationTag { TagId = only.Id }] });
            db.Notifications.Add(new Notification
            {
                Name = "Both", Tags = [new NotificationTag { TagId = only.Id }, new NotificationTag { TagId = other.Id }],
            });
            await db.SaveChangesAsync();
        }

        Assert.IsType<BadRequestObjectResult>(await Controller().Delete(only.Id, CancellationToken.None));
        Assert.IsType<NoContentResult>(await Controller().Delete(other.Id, CancellationToken.None));

        using var check = _db.NewContext();
        Assert.Equal([1, 1], check.Notifications.Include(n => n.Tags).OrderBy(n => n.Name).Select(n => n.Tags.Count).ToList());
    }

    [Theory]
    [InlineData("\u00c9cole", "\u00e9cole")]
    [InlineData("\u00c9cole", "E\u0301cole")]
    [InlineData("\u0415\u0434\u0430", "\u0435\u0434\u0430")]
    public async Task Capitals_and_split_accents_outside_ascii_are_the_same_tag(string first, string second)
    {
        var tag = await CreateTag(first);
        var other = await CreateTag("Drama");

        Assert.Equal(tag.Id, (await CreateTag(second)).Id);
        Assert.IsType<BadRequestObjectResult>(
            await Controller().Update(other.Id, new UpdateTagRequest(second, null), CancellationToken.None));
    }

    // SQLite's NOCASE leaves É and é apart, so an older version could store both. The search for one tag
    // with the new label found the tag being renamed and never saw the twin.
    [Fact]
    public async Task A_tag_cannot_be_renamed_onto_a_twin_that_differs_only_in_capitals()
    {
        int lower, upper;
        using (var db = _db.NewContext())
        {
            var first = new Tag { Label = "École", Color = "blue" };
            var second = new Tag { Label = "école", Color = "red" };
            db.Tags.AddRange(first, second);
            await db.SaveChangesAsync();
            (lower, upper) = (first.Id, second.Id);
        }

        foreach (var id in new[] { lower, upper })
        {
            Assert.IsType<BadRequestObjectResult>(
                await Controller().Update(id, new UpdateTagRequest("ÉCOLE", null), CancellationToken.None));
        }

        using var read = _db.NewContext();
        Assert.Equal(["École", "école"], (await read.Tags.Select(t => t.Label).ToListAsync()).Order(StringComparer.Ordinal));
    }
}

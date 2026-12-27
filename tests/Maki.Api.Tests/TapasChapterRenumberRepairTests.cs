using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Sources.Tapas;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Tapas chapters titled "3. Name" were stored under their place in the site's list, extras counted in.
/// The repair moves each row to the number in its title, so the next sync finds every file where it left it.
/// </summary>
public sealed class TapasChapterRenumberRepairTests : IDisposable
{
    private static readonly string[] Titles = ["1. The Tunnel", "2. My Life", "Fan Art Contest!", "3. Beast", "Side Story Ep. 1", "4. Home"];
    private static readonly decimal?[] Fixed = [1, 2, null, 3, null, 4];

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private TapasChapterRenumberRepairService Service() =>
        new(_db.NewContext(), NullLogger<TapasChapterRenumberRepairService>.Instance);

    private static SourceMapping Mapping(string source) => new()
    {
        SourceName = source, SourceSeriesId = "1", Url = $"https://{source}.test/1", Enabled = true
    };

    /// <summary>A series as it was synced before: numbered by place, each chapter downloaded from Tapas.</summary>
    private int SeedOld(string[]? titles = null, string fileSource = "tapas", params string[] otherSources)
    {
        var seriesId = _db.SeedSeries("Test", mappings: [Mapping("tapas"), .. otherSources.Select(Mapping)]);
        using var db = _db.NewContext();
        var mappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId && m.SourceName == "tapas").Id;
        foreach (var (title, i) in (titles ?? Titles).Select((t, i) => (t, i)))
        {
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId, Number = i + 1, NumberRaw = title, Title = title, Language = "en",
                ChapterFile = new ChapterFile { SeriesId = seriesId, RelativePath = $"{i + 1}.cbz", SourceName = fileSource },
                SourceLinks = [new ChapterSourceLink { SourceMappingId = mappingId, SourceChapterId = $"{100 + i}", NumberRaw = title, Title = title }]
            });
        }

        db.SaveChanges();
        return seriesId;
    }

    /// <summary>Number and title of each chapter that has a file, in the order the episodes came out.</summary>
    private List<(decimal? Number, string? Title, string File)> Rows(int seriesId)
    {
        using var db = _db.NewContext();
        return [.. db.Chapters.Include(c => c.ChapterFile).Where(c => c.SeriesId == seriesId).OrderBy(c => c.Id).AsEnumerable()
            .Select(c => (c.Number, c.Title, c.ChapterFile?.RelativePath ?? ""))];
    }

    private void Change(Action<Maki.Data.MakiDbContext> change)
    {
        using var db = _db.NewContext();
        change(db);
        db.SaveChanges();
    }

    [Fact]
    public async Task Rows_take_the_number_in_their_title_and_keep_their_file()
    {
        var series = SeedOld();

        Assert.Equal((4, 1, 0), await Service().RepairAsync());

        var rows = Rows(series);
        Assert.Equal(Fixed, rows.Select(r => r.Number));
        Assert.Equal(Titles, rows.Select(r => r.Title));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"{i}.cbz"), rows.Select(r => r.File));
        using var db = _db.NewContext();
        Assert.Equal(2, db.Chapters.Count(c => c.IsOneShot));
    }

    [Fact]
    public async Task The_next_sync_finds_every_repaired_row_and_adds_only_the_new_chapter()
    {
        var series = SeedOld();
        await Service().RepairAsync();

        string[] now = [.. Titles, "5. New"];
        var numbers = TapasSource.DottedNumbers(now)!;
        var source = new FakeSource
        {
            Name = "tapas",
            OnListChapters = _ =>
            [
                .. now.Select((title, i) => new SourceChapter(
                    "tapas", "1", $"{100 + i}", title, numbers[i], null, title, "en", null))
            ]
        };
        var sync = new ChapterSyncService(
            _db.NewContext(), new SourceRegistry([source]),
            new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
            Sources.AllEnabled,
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            new FakeAppSettings(), NullLogger<ChapterSyncService>.Instance);
        await sync.SyncSeriesAsync(series);

        var rows = Rows(series);
        Assert.Equal([.. Fixed, 5], rows.Select(r => r.Number));
        Assert.Equal([.. Enumerable.Range(1, 6).Select(i => $"{i}.cbz"), ""], rows.Select(r => r.File));
        using var db = _db.NewContext();
        Assert.Equal(0, db.Chapters.Count(c => c.DelistedAt != null));
    }

    [Fact]
    public async Task A_prologue_that_never_had_a_number_stays_first()
    {
        var series = SeedOld(["Prologue", "1. A", "Notice", "2. B"]);
        Change(db =>
        {
            var rows = db.Chapters.OrderBy(c => c.Id).ToList();
            rows[0].IsOneShot = true;
            foreach (var row in rows)
            {
                row.Number = row.Number == 1 ? null : row.Number - 1;
            }
        });

        await Service().RepairAsync();

        Assert.Equal([null, 1m, null, 2m], Rows(series).Select(r => r.Number));
    }

    [Theory]
    [InlineData("Episode 1", "Episode 2")]
    [InlineData("The Beginning", "A Storm")]
    [InlineData("1. A", "2. B")]
    public async Task Series_whose_numbers_are_right_are_untouched(string first, string second)
    {
        var series = SeedOld([first, second]);

        Assert.Equal((0, 0, 0), await Service().RepairAsync());
        Assert.Equal([1m, 2m], Rows(series).Select(r => r.Number));
    }

    [Fact]
    public async Task A_series_with_another_source_is_untouched()
    {
        var series = SeedOld(otherSources: "mangadex");

        Assert.Equal((0, 0, 0), await Service().RepairAsync());
        Assert.Equal(Enumerable.Range(1, 6).Select(i => (decimal?)i), Rows(series).Select(r => r.Number));
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("file")]
    [InlineData("taken")]
    [InlineData("fold")]
    public async Task A_series_the_repair_could_get_wrong_is_skipped_whole(string why)
    {
        var series = SeedOld(fileSource: why == "file" ? "manual" : "tapas");
        Change(db =>
        {
            var rows = db.Chapters.OrderBy(c => c.Id).ToList();
            switch (why)
            {
                case "edited":
                    rows[0].EditedAt = DateTime.UtcNow;
                    break;
                case "taken":
                    // Chapter 4 exists without Tapas behind it.
                    db.ChapterSourceLinks.Remove(db.ChapterSourceLinks.Single(l => l.ChapterId == rows[3].Id));
                    break;
                case "fold":
                    db.ChapterFolds.Add(new ChapterFold
                    {
                        SeriesId = series, SourceMappingId = db.SourceMappings.Single().Id, Floor = 1
                    });
                    break;
            }
        });

        Assert.Equal((0, 0, 1), await Service().RepairAsync());
        Assert.Equal(Enumerable.Range(1, 6).Select(i => (decimal?)i), Rows(series).Select(r => r.Number));
    }

    [Fact]
    public async Task It_runs_once()
    {
        await Service().RunOnceAsync();
        var series = SeedOld();

        await Service().RunOnceAsync();

        Assert.Equal(6m, Rows(series)[^1].Number);
        using var db = _db.NewContext();
        Assert.Equal(1, db.AppConfig.Count(c => c.Key == TapasChapterRenumberRepairService.MarkerKey));
    }
}

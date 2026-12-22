using Maki.Api.Services;
using Maki.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>
/// The library list's counts are worked out from what a chapter is not, over a few narrow queries.
/// This spells every count out over the loaded rows instead and expects the same numbers.
/// </summary>
public sealed class ChapterTalliesTests : IDisposable
{
    private const int Owner = 1;
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Counts_match_the_rows_they_stand_for(bool wholeLibrary)
    {
        var random = new Random(7);
        int[] seriesIds = [_db.SeedSeries(), _db.SeedSeries(), _db.SeedSeries(), _db.SeedSeries()];
        var unmonitored = seriesIds[2];
        using (var db = _db.NewContext())
        {
            // The last series stays empty.
            foreach (var seriesId in seriesIds.Take(3))
            {
                for (var i = 0; i < 80; i++)
                {
                    var chapter = new Chapter
                    {
                        SeriesId = seriesId,
                        Number = random.Next(5) switch { 0 => null, 1 => random.Next(40) + 0.5m, _ => random.Next(40) },
                        Wanted = random.Next(2) == 0,
                        FileRemovedAt = random.Next(4) == 0 ? DateTime.UtcNow : null,
                        ReleaseDate = random.Next(3) == 0 ? null : new DateTime(2024, 1, 1).AddDays(random.Next(300)),
                        ChapterFile = random.Next(3) == 0
                            ? new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{i}.cbz", DateAdded = DateTime.UtcNow }
                            : null,
                    };
                    db.Chapters.Add(chapter);
                    db.SaveChanges();
                    if (random.Next(3) == 0)
                    {
                        db.ChapterProgress.Add(new ChapterProgress
                        {
                            UserId = Owner, SeriesId = seriesId, ChapterId = chapter.Id, Completed = random.Next(4) != 0,
                            StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                        });
                    }
                }
            }

            db.SaveChanges();
        }

        using var scoped = _db.NewContext(Owner);
        var tallies = await LibraryListRows.ChapterTalliesAsync(
            scoped.Chapters, ReadCounts.Read(scoped), id => id == unmonitored, CancellationToken.None, wholeLibrary, length: true);

        var read = scoped.ChapterProgress.Where(p => p.Completed).Select(p => p.ChapterId).ToHashSet();
        var rows = await scoped.Chapters.AsNoTracking().ToListAsync();
        Assert.Equal(3, tallies.Count);
        foreach (var group in rows.GroupBy(c => c.SeriesId))
        {
            bool Had(Chapter c) => c.ChapterFileId != null || c.FileRemovedAt != null;
            bool Read(Chapter c) => read.Contains(c.Id);
            bool Off(Chapter c) => !c.Wanted && !Had(c);
            bool Special(Chapter c) => Chapter.IsSpecial(c.Number);
            double? Highest(Func<Chapter, bool> which) => (double?)group.Where(c => c.Number != null && which(c)).Max(c => c.Number);

            Assert.Equal(new LibraryListRows.ChapterTallies(
                group.Key,
                Wanted: group.Count(c => !Off(c) || Read(c)),
                WithFile: group.Count(c => c.ChapterFileId != null),
                Known: group.Count(),
                Removed: group.Count(c => c.ChapterFileId == null && c.FileRemovedAt != null),
                Specials: group.Count(Special),
                SpecialsHad: group.Count(c => Special(c) && Had(c)),
                HighestMain: Highest(c => !Special(c)),
                HighestKeptMain: Highest(c => !Special(c) && (!Off(c) || Read(c))),
                SwitchedOff: group.Count(c => Off(c) && !Read(c)),
                SwitchedOffSpecials: group.Count(c => Special(c) && Off(c) && !Read(c)),
                HighestSpecial: Highest(Special),
                UnwantedHad: group.Key == unmonitored ? 0 : group.Count(c => !c.Wanted && Had(c) && c.Number != null && !Read(c)),
                LatestReleaseAt: group.Max(c => c.ReleaseDate),
                ReadHad: group.Count(c => Read(c) && Had(c)),
                ReadOff: group.Count(c => Read(c) && Off(c)),
                ReadOffSpecials: group.Count(c => Read(c) && Off(c) && Special(c))), tallies[group.Key]);
        }
    }
}

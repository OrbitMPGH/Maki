using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Tests;

/// <summary>
/// The series child tables skip their EXISTS over Series for an all-folders scope. These pin that
/// the skip changes nothing about who sees what: a caller limited to some root folders still sees
/// only those folders' rows, an all-folders caller sees every row, and nobody sees none.
/// </summary>
public class SeriesChildFilterScopeTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly int _visible;
    private readonly int _hidden;
    private readonly int _limited;
    private readonly int _everything;

    public SeriesChildFilterScopeTests()
    {
        _visible = _db.SeedSeries("Visible");
        _hidden = _db.SeedSeries("Hidden");
        foreach (var seriesId in new[] { _visible, _hidden })
        {
            Seed(seriesId);
        }

        _limited = _db.SeedUser("limited", MakiPermission.None, allRootFolders: false);
        _everything = _db.SeedUser("everything", MakiPermission.None, allRootFolders: true);
        using var db = _db.NewContext();
        var folder = db.Series.IgnoreQueryFilters().Where(s => s.Id == _visible).Select(s => s.RootFolderId).Single();
        db.UserRootFolders.Add(new UserRootFolder { UserId = _limited, RootFolderId = folder });
        db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private void Seed(int seriesId)
    {
        using var db = _db.NewContext();
        var mapping = new SourceMapping { SeriesId = seriesId, SourceName = "src", SourceSeriesId = "x" + seriesId };
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"s{seriesId}/c1.cbz", DateAdded = DateTime.UtcNow };
        db.SourceMappings.Add(mapping);
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        var tag = new Tag { Label = "tag" + seriesId };
        db.Tags.Add(tag);
        db.SaveChanges();
        db.ChapterSourceLinks.Add(new ChapterSourceLink { ChapterId = chapter.Id, SourceMappingId = mapping.Id });
        db.SourceReleases.Add(new SourceRelease { SourceMappingId = mapping.Id, Path = "v01.cbz" });
        db.SeriesTags.Add(new SeriesTag { SeriesId = seriesId, TagId = tag.Id });
        db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapter.Id, Status = QueueStatus.Queued });
        db.SourceNearMisses.Add(new SourceNearMiss { SeriesId = seriesId, SourceName = "near", SourceSeriesId = "n" + seriesId });
        db.KoreaderDocuments.Add(new KoreaderDocument { ChapterFileId = file.Id, Digest = "d" + seriesId, CreatedAt = DateTime.UtcNow });
        db.ChapterNotes.Add(new ChapterNote
        {
            SeriesId = seriesId, ChapterId = chapter.Id, AuthorId = 1, Body = "note",
            Visibility = NoteVisibility.Shared, CreatedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    /// <summary>Series ids of the rows each child table shows through <paramref name="db"/>.</summary>
    private Dictionary<string, int[]> SeriesSeen(MakiDbContext db)
    {
        // Mapped outside the query: IgnoreQueryFilters anywhere in one query turns off every filter in it.
        using var all = _db.NewContext();
        var seriesOfFile = all.ChapterFiles.ToDictionary(f => f.Id, f => f.SeriesId);
        var seriesOfMapping = all.SourceMappings.ToDictionary(m => m.Id, m => m.SeriesId);
        return new()
        {
        ["SourceReleases"] = [.. db.SourceReleases.Select(r => r.SourceMappingId).AsEnumerable().Select(id => seriesOfMapping[id]).Order()],
        ["Chapters"] = [.. db.Chapters.Select(c => c.SeriesId).Distinct().Order()],
        ["ChapterFiles"] = [.. db.ChapterFiles.Select(f => f.SeriesId).Distinct().Order()],
        ["SourceMappings"] = [.. db.SourceMappings.Select(m => m.SeriesId).Distinct().Order()],
        ["DownloadQueue"] = [.. db.DownloadQueue.Select(q => q.SeriesId).Distinct().Order()],
        ["SeriesTags"] = [.. db.SeriesTags.Select(t => t.SeriesId).Distinct().Order()],
        ["SourceNearMisses"] = [.. db.SourceNearMisses.Select(m => m.SeriesId).Distinct().Order()],
        ["ChapterSourceLinks"] = [.. db.ChapterSourceLinks.Select(l => l.Chapter!.SeriesId).Distinct().Order()],
        ["ChapterNotes"] = [.. db.ChapterNotes.Select(n => n.SeriesId).Distinct().Order()],
        ["KoreaderDocuments"] = [.. db.KoreaderDocuments.Select(d => d.ChapterFileId).ToList()
            .Select(id => seriesOfFile[id]).Distinct().Order()],
        };
    }

    [Fact]
    public void A_caller_limited_to_some_root_folders_sees_only_their_rows_in_every_child_table()
    {
        using var db = _db.NewContext(_limited, allRootFolders: false);

        Assert.All(SeriesSeen(db), table => Assert.True(table.Value.SequenceEqual([_visible]), table.Key));
    }

    [Fact]
    public void An_all_folders_caller_sees_every_row_in_every_child_table()
    {
        using var db = _db.NewContext(_everything, allRootFolders: true);

        Assert.All(SeriesSeen(db), table => Assert.True(table.Value.SequenceEqual([_visible, _hidden]), table.Key));
    }

    [Fact]
    public void Nobody_sees_no_row_in_any_child_table()
    {
        var scope = new DataScope();
        scope.SetNobody();
        using var db = new MakiDbContext(_db.Options, scope);

        Assert.All(SeriesSeen(db), table => Assert.True(table.Value.Length == 0, table.Key));
    }

    [Fact]
    public void A_revoked_grant_hides_the_rows_at_once()
    {
        using (var db = _db.NewContext())
        {
            db.UserRootFolders.RemoveRange(db.UserRootFolders.Where(g => g.UserId == _limited));
            db.SaveChanges();
        }

        using var scoped = _db.NewContext(_limited, allRootFolders: false);
        Assert.All(SeriesSeen(scoped), table => Assert.True(table.Value.Length == 0, table.Key));
    }

    [Fact]
    public void A_private_note_stays_private_for_an_all_folders_caller()
    {
        using (var db = _db.NewContext())
        {
            var chapter = db.Chapters.First(c => c.SeriesId == _visible);
            db.ChapterNotes.Add(new ChapterNote
            {
                SeriesId = _visible, ChapterId = chapter.Id, AuthorId = 1, Body = "mine",
                Visibility = NoteVisibility.Private, CreatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        using var other = _db.NewContext(_everything, allRootFolders: true);
        Assert.DoesNotContain(other.ChapterNotes, n => n.Body == "mine");
        using var author = _db.NewContext(1, allRootFolders: true);
        Assert.Contains(author.ChapterNotes, n => n.Body == "mine");
    }

    /// <summary>
    /// The skip is only sound where the row cannot outlive its series: a required foreign key that
    /// cascades from Series, directly or through Chapter or ChapterFile.
    /// </summary>
    [Fact]
    public void Only_tables_that_cascade_from_their_series_skip_the_series_check()
    {
        using var db = _db.NewContext();
        var parents = new[] { typeof(Series), typeof(Chapter), typeof(ChapterFile) };
        var unsound = db.Model.GetEntityTypes()
            .Where(t => t.ClrType != typeof(Series) && t.ClrType != typeof(RecycleBinEntry))
            .Where(t => t.GetDeclaredQueryFilters().Any(f => f.Expression!.ToString().Contains("AllRootFolders")))
            .Where(t => !t.GetForeignKeys().Any(fk =>
                fk.IsRequired && fk.DeleteBehavior == DeleteBehavior.Cascade && parents.Contains(fk.PrincipalEntityType.ClrType)))
            .Select(t => t.ClrType.Name)
            .ToList();

        Assert.True(unsound.Count == 0, "Skips the series check without a cascading key: " + string.Join(", ", unsound));
    }
}

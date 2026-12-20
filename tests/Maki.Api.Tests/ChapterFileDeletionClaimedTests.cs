namespace Maki.Api.Tests;
public class ChapterFileDeletionClaimedTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly string _root = Combine(GetTempPath(), "maki-claimed-" + Guid.NewGuid().ToString("N"));
    public void Dispose() => _db.Dispose();
    private int AddFile(MakiDbContext db, int rootId, string title, string relativePath) {
        var series = new Series { Title = title, SortTitle = title.ToLowerInvariant(), FolderName = title, RootFolderId = rootId };
        db.Series.Add(series);
        db.SaveChanges();
        var file = new ChapterFile { SeriesId = series.Id, RelativePath = relativePath, DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        return file.Id;
    }
    [Fact] public async Task A_nested_root_row_spelling_the_name_in_another_case_still_claims_the_file() {
        int leaving;
        using (var db = _db.NewContext()) {
            var outer = new RootFolder { Path = _root };
            var inner = new RootFolder { Path = Combine(_root, "shonen") };
            db.RootFolders.AddRange(outer, inner);
            db.SaveChanges();
            leaving = AddFile(db, outer.Id, "Mine", Combine("shonen", "One", "Ch_1 [100%] Ü.cbz"));
            AddFile(db, inner.Id, "Theirs", "One/ch_1 [100%] ü.cbz");
            AddFile(db, inner.Id, "Decoy", "One/Chx1 [100%] ü.cbz");
        }
        var wanted = Combine(_root, "shonen", "One", "Ch_1 [100%] Ü.cbz");
        using (var db = _db.NewContext()) {
            var claimed = await TestDeletion.For(db).ClaimedAsync([wanted], new HashSet<int> { leaving }, default);
            Contains(wanted, claimed);
        }
        using (var db = _db.NewContext()) { var other = Combine(_root, "shonen", "One", "Ch_2.cbz"); Empty(await TestDeletion.For(db).ClaimedAsync([other], new HashSet<int>(), default)); }
    }
    [Theory] [InlineData(ChapterFileDeletion.NamePrefilterLimit)]
    [InlineData(ChapterFileDeletion.NamePrefilterLimit + 1)]
    public async Task Any_number_of_names_finds_exactly_the_claimed_files(int count) {
        var paths = Enumerable.Range(1, count).Select(i => Combine(_root, "One", $"Ch_{i}.cbz")).ToList();
        using (var db = _db.NewContext()) {
            var root = new RootFolder { Path = _root };
            db.RootFolders.Add(root);
            db.SaveChanges();
            AddFile(db, root.Id, "Theirs", "One/ch_1.cbz");
            AddFile(db, root.Id, "Decoy", "One/Chx2.cbz");
        }
        using (var db = _db.NewContext()) { var claimed = await TestDeletion.For(db).ClaimedAsync(paths, new HashSet<int>(), default); Equal(paths[0], Single(claimed), ignoreCase: true); }
    }
}

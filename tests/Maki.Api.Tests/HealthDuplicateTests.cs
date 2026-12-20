using Maki.Core.Io;
using Maki.Core.Reading;
namespace Maki.Api.Tests;
public sealed class HealthDuplicateTests : IDisposable {
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-dupes-").FullName;
    public void Dispose() { fixture.Dispose(); Directory.Delete(root, true); }
    private HealthOperationService Operations(MakiDbContext db) => new(db, null!, null!, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new EventBroadcaster(new NoopHubContext(), fixture.ScopeFactory()), new KavitaScanService(null!, null!, fixture.ScopeFactory(), NullLogger<KavitaScanService>.Instance), TestQuality.Create());
    private HealthController Controller(MakiDbContext db) => new(db, null!, Operations(db), new HealthMatchService(db), new TestCurrentUser(1), null!, Loc, null!, null!, NullLogger<HealthController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
    private sealed record Seeded(HealthFile Linked, HealthFile Spare, ChapterFile ChapterFile, List<Chapter> Chapters);
    private async Task<Seeded> Seed(MakiDbContext db, string spareFolder = "Series") {
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var series = new Series { Title = "Series", SortTitle = "series", FolderName = "Series", RootFolderId = folder.Id };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        Directory.CreateDirectory(Combine(root, "Series"));
        Directory.CreateDirectory(Combine(root, spareFolder));
        var linkedPath = Combine("Series", "Series v10.cbz");
        var sparePath = Combine(spareFolder, "Series Vol. 10.cbz");
        using (var zip = ZipFile.Open(Combine(root, linkedPath), ZipArchiveMode.Create))
        { using var stream = zip.CreateEntry("ComicInfo.xml").Open(); stream.Write("<ComicInfo/>"u8); }
        File.Copy(Combine(root, linkedPath), Combine(root, sparePath));
        var cf = new ChapterFile { SeriesId = series.Id, RelativePath = linkedPath, Size = new FileInfo(Combine(root, linkedPath)).Length };
        db.ChapterFiles.Add(cf);
        await db.SaveChangesAsync();
        var chapters = new List<Chapter> {
            new() { SeriesId = series.Id, ChapterFileId = cf.Id, Number = 77 },
            new() { SeriesId = series.Id, ChapterFileId = cf.Id, Number = 78 },
        };
        db.Chapters.AddRange(chapters);
        await db.SaveChangesAsync();
        var linked = new HealthFile { RootFolderId = folder.Id, RelativePath = linkedPath, ChapterFileId = cf.Id, SeriesId = series.Id };
        var spare = new HealthFile { RootFolderId = folder.Id, RelativePath = sparePath };
        db.HealthFiles.AddRange(linked, spare);
        await db.SaveChangesAsync();
        var scan = new HealthScanService(db);
        await scan.AnalyzeAsync(linked, root, true, default, 0, true);
        await scan.AnalyzeAsync(spare, root, true, default, 0, true);
        return new(linked, spare, cf, chapters);
    }
    [Fact] public async Task Both_copies_carry_the_finding_and_the_linked_one_is_kept() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        True(db.HealthFindings.Any(f => f.FileId == s.Linked.Id && f.Kind == "duplicate" && f.State == "open"));
        True(db.HealthFindings.Any(f => f.FileId == s.Spare.Id && f.Kind == "duplicate" && f.State == "open"));
        var group = (await HealthDuplicates.GroupsAsync(db, db.HealthFiles.Select(f => f.ContentHash!), default)).Single().Value;
        Equal([s.Linked.Id, s.Spare.Id], group.Select(c => c.Id));
        True(group[0].Kept);
        True(group[1].Spare);
    }
    [Fact] public async Task Nothing_is_a_spare_while_every_kept_copy_is_missing() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        await db.HealthFiles.Where(f => f.Id == s.Linked.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Size, -1L));
        var group = (await HealthDuplicates.GroupsAsync(db, db.HealthFiles.Select(f => f.ContentHash!), default)).Single().Value;
        True(group.Single(c => c.Id == s.Linked.Id).Kept);
        DoesNotContain(group, c => c.Spare);
    }
    [Fact] public async Task Deleting_the_spare_leaves_the_chapters_alone_and_closes_both_findings() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var op = await Operations(db).DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default);
        Equal("completed", op.Status);
        Null(op.RelinkFileId);
        False(File.Exists(Combine(root, s.Spare.RelativePath)));
        True(File.Exists(Combine(root, s.Linked.RelativePath)));
        All(db.Chapters.AsNoTracking(), c => Equal(s.ChapterFile.Id, c.ChapterFileId));
        False(db.HealthFindings.AsNoTracking().Any(f => f.Kind == "duplicate" && f.State != "resolved"));
    }
    [Fact] public async Task Deleting_the_linked_copy_moves_its_chapters_onto_the_spare() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var service = Operations(db);
        var preview = await service.PreviewDeleteAsync(s.Linked.Id, s.Linked.Version, 1, default);
        Equal(s.Spare.Id, preview.RelinkFileId);
        await service.ApplyAsync(preview.Id, s.Linked.Version, true, false, default);
        False(File.Exists(Combine(root, s.Linked.RelativePath)));
        var cf = db.ChapterFiles.AsNoTracking().Single();
        Equal(s.ChapterFile.Id, cf.Id);
        Equal(s.Spare.RelativePath, cf.RelativePath);
        All(db.Chapters.AsNoTracking(), c => Equal(cf.Id, c.ChapterFileId));
        var spare = db.HealthFiles.AsNoTracking().Single(f => f.Id == s.Spare.Id);
        Equal(cf.Id, spare.ChapterFileId);
        False(db.HealthFindings.AsNoTracking().Any(f => f.FileId == s.Spare.Id && f.State != "resolved" && (f.Kind == "unlinked" || f.Kind == "duplicate")));
        Equal("health.history.deletedRelinked", db.HealthHistory.Single(h => h.FileId == s.Linked.Id).MessageKey);
    }
    [Fact] public async Task A_spare_that_changed_since_the_preview_refuses_the_delete() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var service = Operations(db);
        var preview = await service.PreviewDeleteAsync(s.Linked.Id, s.Linked.Version, 1, default);
        File.Delete(Combine(root, s.Spare.RelativePath));
        var refused = await ThrowsAsync<HealthRefusedException>(() => service.ApplyAsync(preview.Id, s.Linked.Version, true, false, default));
        Equal("error.health.relinkTargetChanged", refused.Key);
        True(File.Exists(Combine(root, s.Linked.RelativePath)));
        All(db.Chapters.AsNoTracking(), c => Equal(s.ChapterFile.Id, c.ChapterFileId));
    }
    [Fact] public async Task A_record_stored_with_the_other_separator_still_moves_with_the_delete() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var stored = s.ChapterFile.RelativePath;
        var other = stored.Contains('/') ? stored.Replace('/', '\\') : stored.Replace('\\', '/');
        await db.ChapterFiles.Where(f => f.Id == s.ChapterFile.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.RelativePath, other));
        var op = await Operations(db).DeleteNowAsync(s.Linked.Id, s.Linked.Version, 1, default);
        Equal(s.Spare.Id, op.RelinkFileId);
        Equal(s.Spare.RelativePath, db.ChapterFiles.AsNoTracking().Single().RelativePath);
        All(db.Chapters.AsNoTracking(), c => Equal(s.ChapterFile.Id, c.ChapterFileId));
    }
    [Fact] public async Task A_copy_in_another_folder_is_never_a_relink_target() {
        using var db = fixture.NewContext();
        var s = await Seed(db, spareFolder: "Elsewhere");
        var op = await Operations(db).DeleteNowAsync(s.Linked.Id, s.Linked.Version, 1, default);
        Null(op.RelinkFileId);
        Empty(db.ChapterFiles.AsNoTracking());
        All(db.Chapters.AsNoTracking(), c => Null(c.ChapterFileId));
    }
    [Fact] public async Task A_refused_delete_does_not_leave_an_operation_in_review() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var path = Combine(root, s.Spare.RelativePath);
        var written = File.GetLastWriteTimeUtc(path);
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes);
        File.SetLastWriteTimeUtc(path, written);
        var service = Operations(db);
        await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default));
        True(File.Exists(path));
        Equal("failed", db.HealthOperations.AsNoTracking().Single().Status);
        var again = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default));
        Equal("error.health.fileContentChanged", again.Key);
    }
    [Fact] public async Task A_file_that_cannot_be_read_at_apply_fails_the_delete_instead_of_blocking_the_file() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var path = Combine(root, s.Spare.RelativePath);
        var service = Operations(db);
        FileStream? held = null;
        if (OperatingSystem.IsWindows()) held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        else File.SetUnixFileMode(path, UnixFileMode.None);
        try {
            try { await File.ReadAllBytesAsync(path); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            await ThrowsAnyAsync<Exception>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default));
        } finally { held?.Dispose(); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        var op = db.HealthOperations.AsNoTracking().Single();
        Equal("failed", op.Status);
        Equal("health.operation.error.deleteFailed", op.ErrorKey);
        True(File.Exists(path));
        Equal("completed", (await service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default)).Status);
    }
    [Fact] public async Task A_spare_given_chapters_since_the_list_was_read_is_refused() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var service = Operations(db);
        await service.DeleteNowAsync(s.Linked.Id, s.Linked.Version, 1, default);
        var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default, spare: true));
        Equal("error.health.spareInUse", refused.Key);
        True(File.Exists(Combine(root, s.Spare.RelativePath)));
        All(db.Chapters.AsNoTracking(), c => Equal(s.ChapterFile.Id, c.ChapterFileId));
    }
    [Fact] public async Task A_spare_whose_only_twin_is_gone_from_disk_is_refused() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        File.Delete(Combine(root, s.Linked.RelativePath));
        var refused = await ThrowsAsync<HealthRefusedException>(() => Operations(db).DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default, spare: true));
        Equal("error.health.spareLastCopy", refused.Key);
        True(File.Exists(Combine(root, s.Spare.RelativePath)));
        Equal("failed", db.HealthOperations.AsNoTracking().Single().Status);
    }
    [Fact] public async Task A_spare_that_is_the_kept_file_under_another_case_is_refused_and_a_real_second_file_is_not() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        File.Delete(Combine(root, s.Spare.RelativePath));
        await db.HealthFiles.Where(f => f.Id == s.Spare.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, true));
        var aliasPath = Combine("SERIES", "series V10.cbz");
        var alias = Combine(root, aliasPath);
        var secondFile = !File.Exists(alias);
        if (secondFile) { Directory.CreateDirectory(GetDirectoryName(alias)!); File.Copy(Combine(root, s.Linked.RelativePath), alias); }
        var row = new HealthFile { RootFolderId = s.Linked.RootFolderId, RelativePath = aliasPath };
        db.HealthFiles.Add(row);
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(row, root, true, default, 0, true);
        if (secondFile) { Equal("completed", (await Operations(db).DeleteNowAsync(row.Id, row.Version, 1, default, spare: true)).Status); }
        else {
            var refused = await ThrowsAsync<HealthRefusedException>(() => Operations(db).DeleteNowAsync(row.Id, row.Version, 1, default, spare: true));
            Contains(refused.Key, new[] { "error.health.spareInUse", "error.health.spareNotDistinct" });
        }
        True(File.Exists(Combine(root, s.Linked.RelativePath)));
    }
    [Fact] public async Task A_spare_whose_twin_cannot_be_told_apart_from_it_is_refused() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var service = Operations(db);
        service.SameFile = (_, _) => FileSameness.Unknown;
        var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default, spare: true));
        Equal("error.health.spareNotDistinct", refused.Key);
        True(File.Exists(Combine(root, s.Spare.RelativePath)));
    }
    [Fact] public async Task A_spare_in_a_second_root_naming_the_same_folder_is_refused() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        File.Delete(Combine(root, s.Spare.RelativePath));
        await db.HealthFiles.Where(f => f.Id == s.Spare.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, true));
        var link = root + "-link";
        if (!MakeDirectoryLink(link, root)) return;
        try {
            var second = new RootFolder { Path = link };
            db.RootFolders.Add(second);
            await db.SaveChangesAsync();
            var row = new HealthFile { RootFolderId = second.Id, RelativePath = s.Linked.RelativePath };
            db.HealthFiles.Add(row);
            await db.SaveChangesAsync();
            await new HealthScanService(db).AnalyzeAsync(row, link, true, default, 0, true);
            var refused = await ThrowsAsync<HealthRefusedException>(() => Operations(db).DeleteNowAsync(row.Id, row.Version, 1, default, spare: true));
            Equal("error.health.spareNotDistinct", refused.Key);
            True(File.Exists(Combine(root, s.Linked.RelativePath)));
        } finally { Directory.Delete(link); }
    }
    private async Task<HealthFile> SecondRootCopy(MakiDbContext db, Seeded s, string secondRoot, bool copy) {
        if (copy) { Directory.CreateDirectory(Combine(secondRoot, "Series")); File.Copy(Combine(root, s.Linked.RelativePath), Combine(secondRoot, s.Linked.RelativePath)); }
        var second = new RootFolder { Path = secondRoot };
        db.RootFolders.Add(second);
        await db.SaveChangesAsync();
        var row = new HealthFile { RootFolderId = second.Id, RelativePath = s.Linked.RelativePath };
        db.HealthFiles.Add(row);
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(row, secondRoot, true, default, 0, true);
        return row;
    }
    [Fact] public async Task A_second_root_that_is_the_first_under_another_name_is_caught_by_the_probe() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var link = root + "-probe-link";
        if (!MakeDirectoryLink(link, root)) return;
        try {
            var row = await SecondRootCopy(db, s, link, copy: false);
            var service = Operations(db);
            service.SameFile = (_, _) => FileSameness.Different;
            var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(row.Id, row.Version, 1, default, spare: true));
            Equal("error.health.spareNotDistinct", refused.Key);
            True(File.Exists(Combine(root, s.Linked.RelativePath)));
            False(Directory.Exists(Combine(root, ".maki")));
        } finally { Directory.Delete(link); }
    }
    [Fact] public async Task A_second_root_that_is_a_folder_of_the_first_is_caught_by_the_probe_either_way_round() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var link = root + "-sub-link";
        if (!MakeDirectoryLink(link, Combine(root, "Series"))) return;
        try {
            var second = new RootFolder { Path = link };
            db.RootFolders.Add(second);
            await db.SaveChangesAsync();
            var scan = new HealthScanService(db);
            var linkedThere = new HealthFile { RootFolderId = second.Id, RelativePath = GetFileName(s.Linked.RelativePath) };
            var spareThere = new HealthFile { RootFolderId = second.Id, RelativePath = GetFileName(s.Spare.RelativePath) };
            db.HealthFiles.AddRange(linkedThere, spareThere);
            await db.SaveChangesAsync();
            await scan.AnalyzeAsync(linkedThere, link, true, default, 0, true);
            await scan.AnalyzeAsync(spareThere, link, true, default, 0, true);
            FileSameness Apart(string a, string b) => FileSameness.Different;
            await db.HealthFiles.Where(f => f.Id == s.Spare.Id || f.Id == spareThere.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, true));
            var service = Operations(db);
            service.SameFile = Apart;
            var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(linkedThere.Id, linkedThere.Version, 1, default, spare: true));
            Equal("error.health.spareNotDistinct", refused.Key);
            await db.HealthFiles.Where(f => f.Id == spareThere.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, false));
            await db.HealthFiles.Where(f => f.Id == s.Linked.Id || f.Id == linkedThere.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, true));
            await db.HealthFiles.Where(f => f.Id == s.Spare.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, false));
            service = Operations(db);
            service.SameFile = Apart;
            refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default, spare: true));
            Equal("error.health.spareNotDistinct", refused.Key);
            True(File.Exists(Combine(root, s.Linked.RelativePath)));
            True(File.Exists(Combine(root, s.Spare.RelativePath)));
            False(Directory.Exists(Combine(root, "Series", ".maki")));
        } finally { Directory.Delete(link); }
    }
    [Fact] public async Task A_spare_in_a_separate_root_is_deleted_and_one_whose_probe_fails_is_refused() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var separate = Directory.CreateTempSubdirectory("maki-health-second-").FullName;
        var blocked = Directory.CreateTempSubdirectory("maki-health-blocked-").FullName;
        try {
            var row = await SecondRootCopy(db, s, separate, copy: true);
            Equal("completed", (await Operations(db).DeleteNowAsync(row.Id, row.Version, 1, default, spare: true)).Status);
            False(File.Exists(Combine(separate, s.Linked.RelativePath)));
            File.WriteAllText(Combine(blocked, ".maki"), "");
            var stuck = await SecondRootCopy(db, s, blocked, copy: true);
            var refused = await ThrowsAsync<HealthRefusedException>(() => Operations(db).DeleteNowAsync(stuck.Id, stuck.Version, 1, default, spare: true));
            Equal("error.health.spareNotDistinct", refused.Key);
            True(File.Exists(Combine(blocked, s.Linked.RelativePath)));
        } finally { Directory.Delete(separate, true); Directory.Delete(blocked, true); }
    }
    [Fact] public async Task A_plain_delete_of_a_file_a_linked_twin_may_be_is_refused() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var service = Operations(db);
        service.SameFile = (_, _) => FileSameness.Same;
        var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default));
        Equal("error.health.fileBacksChapters", refused.Key);
        True(File.Exists(Combine(root, s.Spare.RelativePath)));
        Equal("failed", db.HealthOperations.AsNoTracking().Single().Status);
    }
    [Fact] public async Task A_plain_delete_is_refused_while_a_linked_twin_reads_as_missing() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var service = Operations(db);
        var linkedPath = Combine(root, s.Linked.RelativePath);
        var bytes = await File.ReadAllBytesAsync(linkedPath);
        File.Delete(linkedPath);
        var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default));
        Equal("error.health.fileBacksChapters", refused.Key);
        await File.WriteAllBytesAsync(linkedPath, bytes);
        True(db.HealthFileVersions.Any(v => v.FileId == s.Linked.Id && v.ContentHash == s.Linked.ContentHash));
        await db.HealthFiles.Where(f => f.Id == s.Linked.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Size, -1L).SetProperty(f => f.ContentHash, (string?)null));
        refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default));
        Equal("error.health.fileBacksChapters", refused.Key);
        True(File.Exists(Combine(root, s.Spare.RelativePath)));
    }
    [Fact] public async Task An_unverified_linked_file_with_the_same_name_and_size_that_may_be_this_one_refuses_the_delete() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        await db.HealthFiles.Where(f => f.Id == s.Linked.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Removed, true));
        var series = db.Series.AsNoTracking().Single();
        var otherPath = Combine("Other", GetFileName(s.Spare.RelativePath).ToUpperInvariant());
        Directory.CreateDirectory(Combine(root, "Other"));
        File.Copy(Combine(root, s.Spare.RelativePath), Combine(root, otherPath));
        var record = new ChapterFile { SeriesId = series.Id, RelativePath = otherPath, Size = s.Spare.Size };
        db.ChapterFiles.Add(record);
        await db.SaveChangesAsync();
        db.HealthFiles.Add(new HealthFile { RootFolderId = s.Spare.RootFolderId, RelativePath = otherPath, ChapterFileId = record.Id, SeriesId = series.Id, Size = s.Spare.Size, });
        await db.SaveChangesAsync();
        var service = Operations(db);
        service.SameFile = (_, _) => FileSameness.Unknown;
        var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(s.Spare.Id, s.Spare.Version, 1, default));
        Equal("error.health.fileBacksChapters", refused.Key);
        True(File.Exists(Combine(root, s.Spare.RelativePath)));
    }
    [Fact] public async Task A_plain_delete_through_a_second_root_naming_the_first_is_refused() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var link = root + "-plain-link";
        if (!MakeDirectoryLink(link, root)) return;
        try {
            var row = await SecondRootCopy(db, s, link, copy: false);
            var service = Operations(db);
            service.SameFile = (_, _) => FileSameness.Different;
            var refused = await ThrowsAsync<HealthRefusedException>(() => service.DeleteNowAsync(row.Id, row.Version, 1, default));
            Equal("error.health.fileBacksChapters", refused.Key);
            True(File.Exists(Combine(root, s.Linked.RelativePath)));
            All(db.Chapters.AsNoTracking(), c => Equal(s.ChapterFile.Id, c.ChapterFileId));
        } finally { Directory.Delete(link); }
    }
    [Fact] public async Task A_plain_delete_of_a_copy_whose_linked_twin_is_in_a_separate_root_goes_ahead() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var separate = Directory.CreateTempSubdirectory("maki-health-plain-").FullName;
        try { var row = await SecondRootCopy(db, s, separate, copy: true); Equal("completed", (await Operations(db).DeleteNowAsync(row.Id, row.Version, 1, default)).Status); False(File.Exists(Combine(separate, s.Linked.RelativePath))); True(File.Exists(Combine(root, s.Linked.RelativePath))); }
        finally { Directory.Delete(separate, true); }
    }
    [Fact] public async Task A_name_repeated_in_another_series_folder_does_not_block_a_delete_where_identity_is_unknown() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var series = db.Series.AsNoTracking().Single();
        void Write(string relative, string text) { Directory.CreateDirectory(GetDirectoryName(Combine(root, relative))!); using var zip = ZipFile.Open(Combine(root, relative), ZipArchiveMode.Create); using var stream = zip.CreateEntry("ComicInfo.xml").Open(); stream.Write(UTF8.GetBytes(text)); }
        var mine = Combine("Series", "Chapter 001.cbz");
        var theirs = Combine("Other", "Chapter 001.cbz");
        Write(mine, "<ComicInfo><Title>mine</Title></ComicInfo>");
        Write(theirs, "<ComicInfo><Title>theirs</Title></ComicInfo>");
        var record = new ChapterFile { SeriesId = series.Id, RelativePath = theirs, Size = new FileInfo(Combine(root, theirs)).Length };
        db.ChapterFiles.Add(record);
        await db.SaveChangesAsync();
        var row = new HealthFile { RootFolderId = s.Linked.RootFolderId, RelativePath = mine };
        var linked = new HealthFile { RootFolderId = s.Linked.RootFolderId, RelativePath = theirs, ChapterFileId = record.Id, SeriesId = series.Id };
        db.HealthFiles.AddRange(row, linked);
        await db.SaveChangesAsync();
        var scan = new HealthScanService(db);
        await scan.AnalyzeAsync(row, root, true, default, 0, true);
        await scan.AnalyzeAsync(linked, root, true, default, 0, true);
        var service = Operations(db);
        service.SameFile = (_, _) => FileSameness.Unknown;
        Equal("completed", (await service.DeleteNowAsync(row.Id, row.Version, 1, default)).Status);
        True(File.Exists(Combine(root, theirs)));
    }
    private static bool MakeDirectoryLink(string link, string target) {
        try {
            if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return true; }
            using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, target }, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, })!;
            mklink.WaitForExit();
            return mklink.ExitCode == 0 && Directory.Exists(link);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }
    [Fact] public async Task The_duplicate_filter_lists_one_row_per_set_with_its_spares() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var result = await Controller(db).Files(kind: "duplicate", state: "open", ct: default);
        var body = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value);
        Equal(1, body.GetProperty("total").GetInt32());
        var row = body.GetProperty("items").EnumerateArray().Single();
        Equal(s.Linked.Id, row.GetProperty("Id").GetInt32());
        Equal(2, row.GetProperty("copies").GetArrayLength());
        var spares = body.GetProperty("spares");
        Equal(1, spares.GetProperty("total").GetInt32());
        Equal(s.Spare.Id, spares.GetProperty("items").EnumerateArray().Single().GetProperty("Id").GetInt32());
    }
    [Fact] public async Task The_duplicate_filter_offers_only_spares_inside_the_search() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var kept = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(await Controller(db).Files(kind: "duplicate", search: "v10", ct: default)).Value);
        var spare = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(await Controller(db).Files(kind: "duplicate", search: "Vol.", ct: default)).Value);
        Equal(0, kept.GetProperty("spares").GetProperty("total").GetInt32());
        Equal(1, kept.GetProperty("items").EnumerateArray().Single().GetProperty("copies").GetArrayLength());
        Equal(s.Spare.Id, spare.GetProperty("spares").GetProperty("items").EnumerateArray().Single().GetProperty("Id").GetInt32());
        var row = spare.GetProperty("items").EnumerateArray().Single();
        Equal(s.Spare.Id, row.GetProperty("copies").EnumerateArray().Single().GetProperty("Id").GetInt32());
    }
    [Fact] public async Task File_detail_names_the_copies_and_where_the_chapters_would_go() {
        using var db = fixture.NewContext();
        var s = await Seed(db);
        var result = await Controller(db).FileDetail(s.Linked.Id, default);
        var body = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(result).Value);
        var copies = body.GetProperty("copies").EnumerateArray().ToList();
        Equal(2, copies.Count);
        Equal(2, copies[0].GetProperty("Chapters").GetArrayLength());
        Equal(s.Spare.Id, body.GetProperty("relinkTo").GetProperty("Id").GetInt32());
    }
    [Fact] public async Task A_series_scan_retires_the_row_a_rename_left_behind() {
        using var db = fixture.NewContext();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var series = new Series { Title = "Series", SortTitle = "series", FolderName = "Series", RootFolderId = folder.Id };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        Directory.CreateDirectory(Combine(root, "Series"));
        var renamed = Combine("Series", "Series Ch.1.cbz");
        using (var zip = ZipFile.Open(Combine(root, renamed), ZipArchiveMode.Create))
        { using var stream = zip.CreateEntry("ComicInfo.xml").Open(); stream.Write("<ComicInfo/>"u8); }
        var bytes = await File.ReadAllBytesAsync(Combine(root, renamed));
        var cf = new ChapterFile { SeriesId = series.Id, RelativePath = renamed, Size = bytes.Length };
        db.ChapterFiles.Add(cf);
        await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter { SeriesId = series.Id, ChapterFileId = cf.Id, Number = 1 });
        var old = new HealthFile { RootFolderId = folder.Id, SeriesId = series.Id, ChapterFileId = cf.Id, RelativePath = Combine("Series", "old name.cbz"), ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), Size = bytes.Length, Status = "complete", };
        db.HealthFiles.Add(old);
        var scan = new HealthScan { SeriesId = series.Id, Verify = true };
        db.HealthScans.Add(scan);
        await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan, default);
        using var check = fixture.NewContext();
        True(check.HealthFiles.Single(f => f.Id == old.Id).Removed);
        var live = check.HealthFiles.Single(f => !f.Removed);
        Equal(cf.Id, live.ChapterFileId);
        DoesNotContain(check.HealthFindings, f => f.Kind == "duplicate" && f.State != "resolved");
    }
}

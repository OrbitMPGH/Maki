using Microsoft.AspNetCore.Authorization;
using System.Reflection;
using Maki.Core.Reading;
using Maki.Core.Tests;
namespace Maki.Api.Tests;
public class HealthWorkspaceTests : IDisposable {
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-workspace-").FullName;
    public void Dispose() { fixture.Dispose(); Directory.Delete(root,true); }
    private HealthOperationService Operations(MakiDbContext db) => new(db,null!,null!,new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new EventBroadcaster(new NoopHubContext(), fixture.ScopeFactory()), new KavitaScanService(null!,null!,fixture.ScopeFactory(),NullLogger<KavitaScanService>.Instance), TestQuality.Create());
    private async Task<HealthFile> Seed(MakiDbContext db, bool tracked = false) {
        var folder = new RootFolder { Path=root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var path = Combine(root,"one.cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) { using var stream=zip.CreateEntry("ComicInfo.xml").Open(); stream.Write("<ComicInfo/>"u8); }
        var file = new HealthFile { RootFolderId=folder.Id,RelativePath="one.cbz" };
        db.HealthFiles.Add(file);
        if(tracked) {
            var series=new Series {Title="Health test",SortTitle="health test",RootFolderId=folder.Id,FolderName="Test"};
            db.Series.Add(series);
            await db.SaveChangesAsync();
            var cf=new ChapterFile { SeriesId=series.Id,RelativePath="one.cbz",Size=new FileInfo(path).Length };
            db.ChapterFiles.Add(cf);
            await db.SaveChangesAsync();
            file.ChapterFileId=cf.Id;
            file.SeriesId=series.Id;
            db.Chapters.AddRange(new Chapter {SeriesId=series.Id,ChapterFileId=cf.Id,Number=1,Wanted=true},new Chapter {SeriesId=series.Id,ChapterFileId=cf.Id,Number=2,Wanted=false});
        }
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true);
        return file;
    }
    private async Task<(RootFolder Folder, Series Series)> SeedSeries(MakiDbContext db) {
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var series = new Series { Title = "Match test", SortTitle = "match test", RootFolderId = folder.Id, FolderName = "Match test" };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        return (folder, series);
    }
    [Fact] public async Task Unlinked_archive_names_the_rival_file_holding_its_chapter()
    {
        using var db = fixture.NewContext();
        var (folder, series) = await SeedSeries(db);
        var linked = new ChapterFile { SeriesId = series.Id, RelativePath = Combine("Match test", "Match test 003.cbz"), Size = 10, SourceName = "MangaDex" };
        db.ChapterFiles.Add(linked);
        await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 3, ChapterFileId = linked.Id });
        var rival = new HealthFile { RootFolderId = folder.Id, RelativePath = Combine("Match test", "Match test 003 [dup].cbz") };
        db.HealthFiles.Add(rival);
        await db.SaveChangesAsync();
        var match = await new HealthMatchService(db).MatchAsync(rival, default);
        Equal(series.Id, match!.SeriesId);
        Equal("chapter", match.LabelKind);
        Equal(3m, match.Number);
        Equal(linked.Id, Single(match.Counterparts).ChapterFileId);
    }
    [Fact] public async Task Unlinked_archive_for_a_chapter_with_no_file_offers_no_comparison()
    {
        using var db = fixture.NewContext();
        var (folder, series) = await SeedSeries(db);
        db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 4 });
        var free = new HealthFile { RootFolderId = folder.Id, RelativePath = Combine("Match test", "Match test 004.cbz") };
        db.HealthFiles.Add(free);
        await db.SaveChangesAsync();
        var match = await new HealthMatchService(db).MatchAsync(free, default);
        Single(match!.Chapters);
        Empty(match.Counterparts);
    }
    [Fact] public async Task Archive_outside_every_series_folder_has_no_owner()
    {
        using var db = fixture.NewContext();
        var (folder, _) = await SeedSeries(db);
        var loose = new HealthFile { RootFolderId = folder.Id, RelativePath = Combine("Loose", "Something 001.cbz") };
        db.HealthFiles.Add(loose);
        await db.SaveChangesAsync();
        var match = await new HealthMatchService(db).MatchAsync(loose, default);
        Null(match!.SeriesId);
        Empty(match.Counterparts);
    }
    [Fact] public async Task A_linked_archive_is_never_offered_a_match()
    { using var db = fixture.NewContext(); var file = await Seed(db, true); Null(await new HealthMatchService(db).MatchAsync(file, default)); }
    private async Task<HealthFile> SeedPages(MakiDbContext db, int pages, int copies, bool verify = false) {
        var folder = new RootFolder { Path=root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var name = $"{Guid.NewGuid():N}.cbz";
        var path = Combine(root,name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) {
            for (var i = 0; i < pages; i++) {
                using var stream = zip.CreateEntry($"{i:000}.png").Open();
                var image = new Raster(16, 16);
                var seed = i >= pages - copies ? 99 : i + 1;
                for (var y = 0; y < 16; y++)
                for (var x = 0; x < 16; x++) image[x,y] = new Rgba((byte)(x*seed), (byte)(y*seed), (byte)(seed*9)); stream.Write(image.EncodePng());
            }
        }
        var file = new HealthFile { RootFolderId=folder.Id, RelativePath=name };
        db.HealthFiles.Add(file);
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,verify);
        return file;
    }
    [Fact] public async Task Partial_analysis_is_a_hint_not_a_finding()
    {
        using var db=fixture.NewContext();
        var folder=new RootFolder { Path=root };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync();
        var name=$"{Guid.NewGuid():N}.cbz";
        using (var zip=ZipFile.Open(Combine(root,name),ZipArchiveMode.Create)) { using var stream=zip.CreateEntry("1.avif").Open(); stream.Write(new byte[256]); }
        var file=new HealthFile { RootFolderId=folder.Id,RelativePath=name };
        db.HealthFiles.Add(file);
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true);
        Equal("partial",file.Status);
        Contains(HealthScanService.Analysis(file).Problems,p=>p.Kind=="incomplete");
        DoesNotContain(db.HealthFindings,f=>f.FileId==file.Id&&f.Kind=="incomplete");
    }
    [Fact] public async Task A_replacement_needs_a_source_whether_or_not_one_was_named()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true); var service=Operations(db);
        var automatic=await ThrowsAnyAsync<InvalidOperationException>(() => service.RequestAsync(file.Id,file.Version,null,1,default));
        Equal("error.download.noEnabledMapping",IsType<HealthRefusedException>(automatic).Key);
        var named=await ThrowsAnyAsync<InvalidOperationException>(() => service.RequestAsync(file.Id,file.Version,999,1,default));
        Equal("error.health.mappingNotEnabled",IsType<HealthRefusedException>(named).Key);
    }
    [Fact] public async Task A_scan_does_not_accumulate_tracked_entities()
    {
        using var db=fixture.NewContext(); await Seed(db,true); await SeedPages(db,6,2);
        var scan=new HealthScan();
        db.HealthScans.Add(scan);
        await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        Equal("completed",scan.Status);
        True(scan.Completed > 0);
        True(db.ChangeTracker.Entries().Count() <= 4, $"{db.ChangeTracker.Entries().Count()} entities still tracked");
    }
    [Fact] public async Task A_scan_counts_files_it_skips_for_an_active_download()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var chapter=db.Chapters.First(c=>c.SeriesId==file.SeriesId);
        db.DownloadQueue.Add(new DownloadQueueItem { SeriesId=file.SeriesId!.Value, ChapterId=chapter.Id, Status=QueueStatus.Queued });
        var scan=new HealthScan();
        db.HealthScans.Add(scan);
        await db.SaveChangesAsync();
        var analysedAt=file.AnalyzedAt;
        await new HealthScanService(db).RunAsync(scan,default);
        Equal("completed",scan.Status);
        True(scan.Total > 0);
        Equal(scan.Total,scan.Completed);
        Equal(analysedAt,db.HealthFiles.AsNoTracking().Single(f=>f.Id==file.Id).AnalyzedAt);
    }
    [Fact] public async Task The_incremental_baseline_stops_at_the_oldest_unanalysed_file_then_follows_the_newest()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var settings=new FakeAppSettings();
        var start=Utc(2026, 1, 1);
        var analysed=db.ChapterFiles.Single(f=>f.Id==file.ChapterFileId);
        analysed.DateAdded=start.AddDays(1);
        file.AnalyzedAt=start.AddDays(2);
        var waiting=new ChapterFile { SeriesId=analysed.SeriesId,RelativePath="two.cbz",Size=1,DateAdded=start.AddDays(3) };
        db.ChapterFiles.Add(waiting);
        await db.SaveChangesAsync();
        var first=await HealthWorker.AdvanceBaselineAsync(db,settings,start,start.AddDays(30),default);
        Equal(start.AddDays(3),first);
        Equal(start.AddDays(3).ToString("O"),await settings.GetAsync(SettingKeys.HealthIncrementalSince));
        db.HealthFiles.Add(new HealthFile { RootFolderId=file.RootFolderId,RelativePath="two.cbz",ChapterFileId=waiting.Id,AnalyzedAt=start.AddDays(4) });
        await db.SaveChangesAsync();
        Equal(first,await HealthWorker.AdvanceBaselineAsync(db,settings,first,start.AddDays(30),default));
        Equal(start.AddDays(3),await HealthWorker.AdvanceBaselineAsync(db,settings,start,start.AddDays(30),default));
    }
    [Fact] public async Task The_incremental_baseline_never_passes_the_margin_behind_now()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var settings=new FakeAppSettings();
        var start=Utc(2026, 1, 1);
        var now=start.AddDays(10);
        db.ChapterFiles.Single(f=>f.Id==file.ChapterFileId).DateAdded=now.AddMinutes(-10);
        file.AnalyzedAt=now;
        await db.SaveChangesAsync();
        var moved=await HealthWorker.AdvanceBaselineAsync(db,settings,start,now,default);
        Equal(now-HealthWorker.BaselineMargin,moved);
        Equal(moved.ToString("O"),await settings.GetAsync(SettingKeys.HealthIncrementalSince));
        db.ChapterFiles.Add(new ChapterFile { SeriesId=file.SeriesId!.Value,RelativePath="late.cbz",Size=1,DateAdded=now.AddMinutes(-30) });
        await db.SaveChangesAsync();
        Equal(moved,await HealthWorker.AdvanceBaselineAsync(db,settings,moved,now,default));
        Contains("late.cbz",await HealthWorker.UnanalysedSince(db,moved).Select(f=>f.RelativePath).ToListAsync());
    }
    [Fact] public async Task A_verified_file_is_not_downgraded_by_a_later_index_pass()
    {
        using var db=fixture.NewContext();
        var file=await SeedPages(db,4,2,verify:true);
        True(HealthScanService.Analysis(file).Verified);
        Equal(ArchiveHealthAnalyzer.VerifyVersion,file.VerifiedVersion);
        var hash=file.ContentHash;
        NotNull(hash);
        file.AnalyzerVersion=0;
        await new HealthScanService(db).AnalyzeAsync(file,root,false,default);
        Equal(ArchiveHealthAnalyzer.IndexVersion,file.AnalyzerVersion);
        Equal(ArchiveHealthAnalyzer.VerifyVersion,file.VerifiedVersion);
        True(HealthScanService.Analysis(file).Verified);
        Equal(hash,file.ContentHash);
    }
    [Fact] public async Task Bumping_the_verify_analyzer_costs_an_indexed_library_nothing()
    { using var db=fixture.NewContext(); var file=await SeedPages(db,4,2); False(HealthScanService.Analysis(file).Verified); Equal(0,file.VerifiedVersion); var analysis=file.AnalysisJson; await new HealthScanService(db).AnalyzeAsync(file,root,false,default); Equal(analysis,file.AnalysisJson); Equal(0,file.VerifiedVersion); }
    [Fact] public void Every_health_action_and_preview_is_admin_only()
    { Equal(Policies.Admin,typeof(HealthController).GetCustomAttribute<AuthorizeAttribute>()?.Policy); DoesNotContain(typeof(HealthController).GetMethods(),m=>m.GetCustomAttribute<AllowAnonymousAttribute>()!=null); Equal(Policies.Admin,typeof(SystemController).GetMethod("Health")!.GetCustomAttribute<AuthorizeAttribute>()?.Policy); }
    [Fact] public async Task Bulk_acknowledge_touches_only_the_named_checks_and_can_reopen_them()
    {
        using var db=fixture.NewContext();
        db.HealthChecks.AddRange(new HealthCheckRecord{Id="legacy:series:1",Category="library",Status="warning"}, new HealthCheckRecord{Id="legacy:series:2",Category="library",Status="warning"}, new HealthCheckRecord{Id="legacy:series:3",Category="library",Status="warning"});
        await db.SaveChangesAsync();
        var controller=new HealthController(db,null!,null!,null!,null!,null!,null!,null!,null!,null!);
        var done=IsType<OkObjectResult>(await controller.AcknowledgeMany(new HealthController.CheckReviewMany(["legacy:series:1","legacy:series:2","missing"],true),default));
        Equal(2,done.Value!.GetType().GetProperty("updated")!.GetValue(done.Value));
        Equal(["legacy:series:1","legacy:series:2"],db.HealthChecks.Where(c=>c.Acknowledged).OrderBy(c=>c.Id).Select(c=>c.Id).ToList());
        await controller.AcknowledgeMany(new HealthController.CheckReviewMany(["legacy:series:1","legacy:series:2"],false),default);
        DoesNotContain(db.HealthChecks,c=>c.Acknowledged);
    }
    [Fact] public async Task Ignores_survive_rescan_but_new_content_reopens()
    {
        using var db=fixture.NewContext(); var file=await Seed(db);
        var finding=await db.HealthFindings.FirstAsync(f=>f.Kind=="noPages");
        finding.State="ignored";
        await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default);
        Equal("ignored",finding.State);
        using(var zip=ZipFile.Open(Combine(root,"one.cbz"),ZipArchiveMode.Update)) { using var stream=zip.CreateEntry("new.txt").Open(); stream.WriteByte(42); }
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default);
        Equal("resolved",finding.State);
        Contains(db.HealthFindings,f=>f.Version==file.Version && f.Kind=="noPages" && f.State=="open");
    }
    [Fact] public async Task Shared_file_deletion_preserves_chapters_history_and_wanted()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var chapters=await db.Chapters.OrderBy(c=>c.Id).ToListAsync();
        db.ReaderBookmarks.Add(new(){UserId=1,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=2});
        await db.SaveChangesAsync();
        var service=Operations(db);
        var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        await service.ApplyAsync(op.Id,file.Version,true,false,default);
        False(File.Exists(Combine(root,"one.cbz")));
        Empty(db.ChapterFiles);
        Equal(2,await db.Chapters.CountAsync());
        True(chapters[0].Wanted);
        False(chapters[1].Wanted);
        All(chapters,c=>Null(c.ChapterFileId));
        Single(db.ReaderBookmarks);
        Equal("completed",op.Status);
    }
    [Fact] public async Task Deleting_a_missing_archive_frees_its_chapters()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        File.Delete(Combine(root,"one.cbz"));
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default);
        Equal(-1,file.Size);
        Contains(db.HealthFindings,f=>f.Kind=="missing");
        var service=Operations(db);
        var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        await service.ApplyAsync(op.Id,file.Version,true,false,default);
        Equal("completed",op.Status);
        Empty(db.ChapterFiles);
        True(file.Removed);
        All(await db.Chapters.ToListAsync(),c=>Null(c.ChapterFileId));
        Equal(2,await db.Chapters.CountAsync());
    }
    [Fact] public async Task Stale_review_cannot_delete_changed_bytes()
    {
        using var db=fixture.NewContext(); var file=await Seed(db);
        var service=Operations(db);var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        await File.AppendAllTextAsync(Combine(root,"one.cbz"),"changed");
        await ThrowsAnyAsync<InvalidOperationException>(()=>service.ApplyAsync(op.Id,file.Version,true,false,default));
        True(File.Exists(Combine(root,"one.cbz")));
    }
    [Fact] public async Task Confirmation_is_required_and_path_escape_is_rejected()
    {
        using var db=fixture.NewContext();var file=await Seed(db);var service=Operations(db);
        var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        await ThrowsAnyAsync<InvalidOperationException>(()=>service.ApplyAsync(op.Id,file.Version,false,false,default));
        Throws<InvalidOperationException>(()=>HealthPaths.Resolve(root,"../outside.cbz"));
    }
    [Fact] public void A_library_root_that_is_itself_a_link_resolves_but_links_inside_it_do_not()
    {
        var real=Directory.CreateTempSubdirectory("maki-health-real-").FullName;
        var outside=Directory.CreateTempSubdirectory("maki-health-outside-").FullName;
        var linkedRoot=Combine(root,"library");
        try {
            Directory.CreateDirectory(Combine(real,"Series"));
            True(TestLinks.TryLinkDirectory(linkedRoot,real));
            Equal(Combine(linkedRoot,"one.cbz"),HealthPaths.Resolve(linkedRoot,"one.cbz"));
            True(TestLinks.TryLinkDirectory(Combine(real,"escape"),outside));
            Throws<InvalidOperationException>(()=>HealthPaths.Resolve(linkedRoot,"escape/one.cbz"));
        } finally { TestLinks.UnlinkDirectory(Combine(real,"escape")); TestLinks.UnlinkDirectory(linkedRoot); Directory.Delete(real,true);Directory.Delete(outside,true); }
    }
    [Fact] public async Task Interrupted_deletion_finishes_links_only_when_file_is_gone()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var service=Operations(db);
        var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);op.Status="deleting";await db.SaveChangesAsync();
        File.Delete(Combine(root,"one.cbz"));await service.RecoverAsync(default);
        Equal("completed",op.Status);Empty(db.ChapterFiles);Equal(2,await db.Chapters.CountAsync());
    }
    [Fact] public async Task A_scan_retires_an_unlinked_archive_that_is_gone_from_disk()
    {
        using var db=fixture.NewContext();var file=await Seed(db);
        File.Delete(Combine(root,"one.cbz"));
        var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        db.ChangeTracker.Clear();
        True((await db.HealthFiles.SingleAsync()).Removed);
        DoesNotContain(db.HealthFindings,f=>f.State=="open");
        DoesNotContain(db.HealthFindings,f=>f.Kind=="missing");
    }
    [Fact] public async Task A_full_scan_retires_rows_of_a_root_that_no_longer_exists_and_clears_the_duplicate_on_the_twin()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);
        var stranded=new HealthFile{RootFolderId=file.RootFolderId+100,RelativePath="one.cbz",Status="complete",ContentHash=file.ContentHash,VerifiedVersion=file.VerifiedVersion,AnalyzerVersion=file.AnalyzerVersion};
        db.HealthFiles.Add(stranded);await db.SaveChangesAsync();
        db.HealthFindings.Add(new HealthFinding{FileId=stranded.Id,Version=stranded.Version,Kind="duplicate",MessageKey="health.finding.duplicate"});
        db.HealthFindings.Add(new HealthFinding{FileId=file.Id,Version=file.Version,Kind="duplicate",MessageKey="health.finding.duplicate"});
        var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        db.ChangeTracker.Clear();
        Equal("completed",scan.Status);
        True((await db.HealthFiles.SingleAsync(f=>f.Id==stranded.Id)).Removed);
        False((await db.HealthFiles.SingleAsync(f=>f.Id==file.Id)).Removed);
        DoesNotContain(db.HealthFindings,f=>f.FileId==stranded.Id&&f.State=="open");
        DoesNotContain(db.HealthFindings,f=>f.Kind=="duplicate"&&f.State=="open");
    }
    [Fact] public async Task A_scan_still_reports_a_linked_archive_that_is_gone_from_disk()
    {
        using var db=fixture.NewContext();await Seed(db,true);
        File.Delete(Combine(root,"one.cbz"));
        var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        db.ChangeTracker.Clear();
        False((await db.HealthFiles.SingleAsync()).Removed);
        Contains(db.HealthFindings,f=>f.Kind=="missing"&&f.State=="open");
    }
    [Fact] public async Task A_scan_that_only_skipped_series_with_active_downloads_leaves_no_history_row()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);
        db.DownloadQueue.Add(new DownloadQueueItem{SeriesId=file.SeriesId!.Value,Status=QueueStatus.Queued});
        var scan=new HealthScan{Verify=true};db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        Equal("completed",scan.Status);
        DoesNotContain(db.HealthHistory,h=>h.Kind=="scan");
    }
    [Fact] public async Task A_verify_of_a_file_that_cannot_be_opened_records_a_finding_and_stamps_it_analysed()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);
        file.AnalyzedAt=null;await db.SaveChangesAsync();
        await using(new FileStream(Combine(root,"one.cbz"),FileMode.Open,FileAccess.Read,FileShare.None))
            await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true);
        NotNull(file.AnalyzedAt);
        Contains(db.HealthFindings.Local,f=>f.Kind=="unreadable"&&f.State=="open");
    }
    [Fact] public async Task An_unchanged_verified_file_is_still_stamped_analysed()
    { using var db=fixture.NewContext();var file=await Seed(db,true); file.AnalyzedAt=null;await db.SaveChangesAsync(); await new HealthScanService(db).AnalyzeAsync(file,root,false,default,0,true); NotNull(file.AnalyzedAt); }
    [Fact] public async Task Unavailable_root_does_not_resolve_prior_findings()
    {
        using var db=fixture.NewContext();var file=await Seed(db); var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        var folder=await db.RootFolders.SingleAsync();folder.Path=Combine(root,"unavailable");await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);Equal("partial",scan.Status);Contains(db.HealthFindings,f=>f.State=="open");
    }
    private async Task<HealthOperation> Stage(MakiDbContext db, HealthFile file) {
        var op = new HealthOperation { FileId=file.Id,Version=file.Version,Status="review",UserId=1 };
        db.HealthOperations.Add(op);await db.SaveChangesAsync();
        var candidates=new List<RepairCandidate>();
        foreach(var chapter in await db.Chapters.ToListAsync()) {
            var relative=$".maki/health/{op.Id}/chapter-{chapter.Id}.cbz";
            var path=Combine(root,relative);Directory.CreateDirectory(GetDirectoryName(path)!);
            using(var zip=ZipFile.Open(path,ZipArchiveMode.Create))
            { using var stream=zip.CreateEntry("001.png").Open(); stream.Write(new Raster(8,8).EncodePng()); }
            var analysis=await ArchiveHealthAnalyzer.AnalyzeAsync(path,default,null,null,verify:true);
            candidates.Add(new(chapter.Id,relative,analysis.Hash!,analysis));
        }
        op.JournalJson=JsonSerializer.Serialize(candidates,HealthScanService.Json);await db.SaveChangesAsync();return op;
    }
    [Fact] public async Task Shared_volume_repair_preserves_read_history_and_resets_all_users_positions()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var chapters=await db.Chapters.OrderBy(c=>c.Id).ToListAsync();
        var other=fixture.SeedUser("other");
        foreach(var userId in new[]{1,other}) {
            db.ReaderBookmarks.Add(new(){UserId=userId,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=4});
            db.ChapterProgress.Add(new(){UserId=userId,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=4,PageCount=5,Completed=true,ReadSeconds=120});
        }
        db.ChapterNotes.Add(new(){AuthorId=other,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=4,Body="page four"});
        await db.SaveChangesAsync();SeedKoreaderId(chapters[0].ChapterFileId!.Value);var op=await Stage(db,file);var service=Operations(db);
        await ThrowsAnyAsync<InvalidOperationException>(()=>service.ApplyAsync(op.Id,file.Version,true,false,default));
        True(File.Exists(Combine(root,"one.cbz")));
        await service.ApplyAsync(op.Id,file.Version,true,true,default);
        Equal("completed",op.Status);Equal(2,await db.ChapterFiles.CountAsync());Empty(db.ReaderBookmarks);
        All(db.ChapterProgress,p=>{Equal(0,p.PageIndex);True(p.Completed);Equal(120,p.ReadSeconds);});
        True(chapters[0].Wanted);False(chapters[1].Wanted);Empty(db.StatsEvents);
        var note=Single(db.ChapterNotes.AsNoTracking());Equal(chapters[0].Id,note.ChapterId);Null(note.PageIndex);
        Empty(db.KoreaderDocuments.AsNoTracking());
    }
    private void SeedKoreaderId(int chapterFileId) {
        using var db=fixture.NewContext();
        db.KoreaderDocuments.Add(new(){ChapterFileId=chapterFileId,Kind=KoreaderDigestKind.Binary,Digest=new string('d',32),CreatedAt=DateTime.UtcNow});
        db.SaveChanges();
    }
    [Fact] public async Task A_repair_that_keeps_every_page_in_place_moves_the_koreader_ids_to_the_replacement()
    {
        using var db=fixture.NewContext();
        var folder=new RootFolder{Path=root};db.RootFolders.Add(folder);await db.SaveChangesAsync();
        var path=Combine(root,"one.cbz");
        using(var zip=ZipFile.Open(path,ZipArchiveMode.Create)) { using(var info=zip.CreateEntry("ComicInfo.xml").Open()) info.Write("<ComicInfo/>"u8); using var page=zip.CreateEntry("001.png").Open(); page.Write(new Raster(8,8).EncodePng()); }
        var series=new Series{Title="Kept pages",SortTitle="kept pages",RootFolderId=folder.Id,FolderName="Test"};db.Series.Add(series);await db.SaveChangesAsync();
        var cf=new ChapterFile{SeriesId=series.Id,RelativePath="one.cbz",Size=new FileInfo(path).Length};db.ChapterFiles.Add(cf);await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter{SeriesId=series.Id,ChapterFileId=cf.Id,Number=1});
        var file=new HealthFile{RootFolderId=folder.Id,RelativePath="one.cbz",ChapterFileId=cf.Id,SeriesId=series.Id};db.HealthFiles.Add(file);
        await db.SaveChangesAsync();await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true);
        SeedKoreaderId(cf.Id);var op=await Stage(db,file);
        await Operations(db).ApplyAsync(op.Id,file.Version,true,false,default);
        Equal("completed",op.Status);
        var replacement=await db.ChapterFiles.SingleAsync();
        NotEqual(cf.Id,replacement.Id);
        Equal(replacement.Id,(await db.KoreaderDocuments.AsNoTracking().SingleAsync()).ChapterFileId);
    }
    [Fact] public async Task Changed_candidate_is_rejected_before_original_is_moved()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var op=await Stage(db,file);
        await File.AppendAllTextAsync(Combine(root,HealthOperationService.Candidates(op)[0].RelativePath),"changed");
        await ThrowsAnyAsync<InvalidOperationException>(()=>Operations(db).ApplyAsync(op.Id,file.Version,true,true,default));
        True(File.Exists(Combine(root,"one.cbz")));Single(db.ChapterFiles);
    }
    [Fact] public async Task Interrupted_replacement_restores_original_and_keeps_links()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var op=await Stage(db,file);
        var rollback=Combine(root,$".maki/health/{op.Id}/original.cbz");File.Move(Combine(root,"one.cbz"),rollback);
        op.Status="applying";await db.SaveChangesAsync();await Operations(db).RecoverAsync(default);
        True(File.Exists(Combine(root,"one.cbz")));Equal("failed",op.Status);Single(db.ChapterFiles);All(db.Chapters,c=>NotNull(c.ChapterFileId));
    }
}

using Maki.Api.Configuration;
using System.IO.Compression;
using Maki.Api.Auth;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Core.Reading;
using Maki.Core.Tests;
using Microsoft.Extensions.DependencyInjection;
using Maki.Core.Images;
namespace Maki.Api.Tests;
public class HealthWorkspaceTests : IDisposable
{
    private readonly TestDb fixture = new();
    private readonly string root = Directory.CreateTempSubdirectory("maki-health-workspace-").FullName;
    public void Dispose() { fixture.Dispose(); Directory.Delete(root,true); }
    private HealthOperationService Operations(MakiDbContext db) => new(db,null!,null!,new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
        new EventBroadcaster(new NoopHubContext(), fixture.ScopeFactory()), new KavitaScanService(null!,null!,fixture.ScopeFactory(),NullLogger<KavitaScanService>.Instance),
        TestQuality.Create());
    private async Task<HealthFile> Seed(MakiDbContext db, bool tracked = false)
    {
        var folder = new RootFolder { Path=root }; db.RootFolders.Add(folder); await db.SaveChangesAsync();
        var path = Path.Combine(root,"one.cbz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) { using var stream=zip.CreateEntry("ComicInfo.xml").Open(); stream.Write("<ComicInfo/>"u8); }
        var file = new HealthFile { RootFolderId=folder.Id,RelativePath="one.cbz" }; db.HealthFiles.Add(file);
        if(tracked)
        {
            var series=new Series {Title="Health test",SortTitle="health test",RootFolderId=folder.Id,FolderName="Test"}; db.Series.Add(series); await db.SaveChangesAsync();
            var cf=new ChapterFile { SeriesId=series.Id,RelativePath="one.cbz",Size=new FileInfo(path).Length }; db.ChapterFiles.Add(cf); await db.SaveChangesAsync();
            file.ChapterFileId=cf.Id; file.SeriesId=series.Id;
            db.Chapters.AddRange(new Chapter {SeriesId=series.Id,ChapterFileId=cf.Id,Number=1,Wanted=true},new Chapter {SeriesId=series.Id,ChapterFileId=cf.Id,Number=2,Wanted=false});
        }
        // Verified, as a file that arrived through import or download is: replacing or deleting one
        // checks its content hash, and only reading the bytes produces that.
        await db.SaveChangesAsync(); await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true); return file;
    }
    private async Task<(RootFolder Folder, Series Series)> SeedSeries(MakiDbContext db)
    {
        var folder = new RootFolder { Path = root }; db.RootFolders.Add(folder); await db.SaveChangesAsync();
        var series = new Series { Title = "Match test", SortTitle = "match test", RootFolderId = folder.Id, FolderName = "Match test" };
        db.Series.Add(series); await db.SaveChangesAsync();
        return (folder, series);
    }
    [Fact] public async Task Unlinked_archive_names_the_rival_file_holding_its_chapter()
    {
        using var db = fixture.NewContext();
        var (folder, series) = await SeedSeries(db);
        var linked = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Match test", "Match test 003.cbz"), Size = 10, SourceName = "MangaDex" };
        db.ChapterFiles.Add(linked); await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 3, ChapterFileId = linked.Id });
        var rival = new HealthFile { RootFolderId = folder.Id, RelativePath = Path.Combine("Match test", "Match test 003 [dup].cbz") };
        db.HealthFiles.Add(rival); await db.SaveChangesAsync();
        var match = await new HealthMatchService(db).MatchAsync(rival, default);
        Assert.Equal(series.Id, match!.SeriesId);
        Assert.Equal("chapter", match.LabelKind);
        Assert.Equal(3m, match.Number);
        Assert.Equal(linked.Id, Assert.Single(match.Counterparts).ChapterFileId);
    }
    [Fact] public async Task Unlinked_archive_for_a_chapter_with_no_file_offers_no_comparison()
    {
        using var db = fixture.NewContext();
        var (folder, series) = await SeedSeries(db);
        db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 4 });
        var free = new HealthFile { RootFolderId = folder.Id, RelativePath = Path.Combine("Match test", "Match test 004.cbz") };
        db.HealthFiles.Add(free); await db.SaveChangesAsync();
        var match = await new HealthMatchService(db).MatchAsync(free, default);
        Assert.Single(match!.Chapters);
        Assert.Empty(match.Counterparts);
    }
    [Fact] public async Task Unlinked_archive_named_for_a_range_matches_every_chapter_in_it()
    {
        using var db = fixture.NewContext();
        var (folder, series) = await SeedSeries(db);
        var linked = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Match test", "Match test 004.cbz"), Size = 10, SourceName = "MangaDex" };
        db.ChapterFiles.Add(linked); await db.SaveChangesAsync();
        db.Chapters.AddRange(Enumerable.Range(1, 6).Select(n => new Chapter
        {
            SeriesId = series.Id, Number = n, Volume = 2, ChapterFileId = n == 4 ? linked.Id : null
        }));
        var range = new HealthFile { RootFolderId = folder.Id, RelativePath = Path.Combine("Match test", "Match test c003-005 (v02).cbz") };
        db.HealthFiles.Add(range); await db.SaveChangesAsync();
        var match = await new HealthMatchService(db).MatchAsync(range, default);
        Assert.Equal(3, match!.Chapters.Count);
        Assert.Equal(linked.Id, Assert.Single(match.Counterparts).ChapterFileId);
    }
    [Fact] public async Task Archive_outside_every_series_folder_has_no_owner()
    {
        using var db = fixture.NewContext();
        var (folder, _) = await SeedSeries(db);
        var loose = new HealthFile { RootFolderId = folder.Id, RelativePath = Path.Combine("Loose", "Something 001.cbz") };
        db.HealthFiles.Add(loose); await db.SaveChangesAsync();
        var match = await new HealthMatchService(db).MatchAsync(loose, default);
        Assert.Null(match!.SeriesId);
        Assert.Empty(match.Counterparts);
    }
    [Fact] public async Task A_linked_archive_is_never_offered_a_match()
    {
        using var db = fixture.NewContext();
        var file = await Seed(db, true);
        Assert.Null(await new HealthMatchService(db).MatchAsync(file, default));
    }
    /// <summary>An archive of `pages` pages, the last `copies` of them identical to each other.</summary>
    private async Task<HealthFile> SeedPages(MakiDbContext db, int pages, int copies, bool verify = false)
    {
        var folder = new RootFolder { Path=root }; db.RootFolders.Add(folder); await db.SaveChangesAsync();
        var name = $"{Guid.NewGuid():N}.cbz";
        var path = Path.Combine(root,name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            for (var i = 0; i < pages; i++)
            {
                using var stream = zip.CreateEntry($"{i:000}.png").Open();
                var image = new Raster(16, 16);
                // Distinct pages get their own gradient; the copies share one. 99 is outside the
                // range the distinct pages use.
                var seed = i >= pages - copies ? 99 : i + 1;
                for (var y = 0; y < 16; y++)
                for (var x = 0; x < 16; x++) image[x,y] = new Rgba((byte)(x*seed), (byte)(y*seed), (byte)(seed*9));
                stream.Write(image.EncodePng());
            }
        }
        var file = new HealthFile { RootFolderId=folder.Id, RelativePath=name };
        db.HealthFiles.Add(file); await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,verify);
        return file;
    }
    [Fact] public async Task Partial_analysis_is_a_hint_not_a_finding()
    {
        using var db=fixture.NewContext();
        var folder=new RootFolder { Path=root }; db.RootFolders.Add(folder); await db.SaveChangesAsync();
        var name=$"{Guid.NewGuid():N}.cbz";
        using (var zip=ZipFile.Open(Path.Combine(root,name),ZipArchiveMode.Create)) { using var stream=zip.CreateEntry("1.avif").Open(); stream.Write(new byte[256]); }
        var file=new HealthFile { RootFolderId=folder.Id,RelativePath=name }; db.HealthFiles.Add(file); await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true);
        Assert.Equal("partial",file.Status);
        Assert.Contains(HealthScanService.Analysis(file).Problems,p=>p.Kind=="incomplete");
        Assert.DoesNotContain(db.HealthFindings,f=>f.FileId==file.Id&&f.Kind=="incomplete");
    }
    [Fact] public async Task A_replacement_needs_a_source_whether_or_not_one_was_named()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true); var service=Operations(db);
        // Automatic is not a way past having nothing mapped; it only means "you pick which".
        var automatic=await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.RequestAsync(file.Id,file.Version,null,1,default));
        Assert.Equal("error.download.noEnabledMapping",Assert.IsType<HealthRefusedException>(automatic).Key);
        var named=await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.RequestAsync(file.Id,file.Version,999,1,default));
        Assert.Equal("error.health.mappingNotEnabled",Assert.IsType<HealthRefusedException>(named).Key);
    }
    [Fact] public async Task A_scan_does_not_accumulate_tracked_entities()
    {
        using var db=fixture.NewContext(); await Seed(db,true); await SeedPages(db,6,2);
        var scan=new HealthScan(); db.HealthScans.Add(scan); await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        Assert.Equal("completed",scan.Status);
        Assert.True(scan.Completed > 0);
        // Every analysis is tens of KB of page fingerprints; holding them for the length of a scan
        // is what made a real library climb for the whole run.
        Assert.True(db.ChangeTracker.Entries().Count() <= 4, $"{db.ChangeTracker.Entries().Count()} entities still tracked");
    }
    [Fact] public async Task A_scan_counts_files_it_skips_for_an_active_download()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var chapter=db.Chapters.First(c=>c.SeriesId==file.SeriesId);
        db.DownloadQueue.Add(new DownloadQueueItem { SeriesId=file.SeriesId!.Value, ChapterId=chapter.Id, Status=QueueStatus.Queued });
        var scan=new HealthScan(); db.HealthScans.Add(scan); await db.SaveChangesAsync();
        var analysedAt=file.AnalyzedAt;
        await new HealthScanService(db).RunAsync(scan,default);
        Assert.Equal("completed",scan.Status);
        Assert.True(scan.Total > 0);
        Assert.Equal(scan.Total,scan.Completed);
        Assert.Equal(analysedAt,db.HealthFiles.AsNoTracking().Single(f=>f.Id==file.Id).AnalyzedAt);
    }
    [Fact] public async Task The_incremental_baseline_stops_at_the_oldest_unanalysed_file_then_follows_the_newest()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var settings=new FakeAppSettings();
        var start=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        var analysed=db.ChapterFiles.Single(f=>f.Id==file.ChapterFileId);
        analysed.DateAdded=start.AddDays(1);
        file.AnalyzedAt=start.AddDays(2);
        var waiting=new ChapterFile { SeriesId=analysed.SeriesId,RelativePath="two.cbz",Size=1,DateAdded=start.AddDays(3) };
        db.ChapterFiles.Add(waiting); await db.SaveChangesAsync();

        var first=await HealthWorker.AdvanceBaselineAsync(db,settings,start,start.AddDays(30),default);
        Assert.Equal(start.AddDays(3),first);
        Assert.Equal(start.AddDays(3).ToString("O"),await settings.GetAsync(Maki.Core.Configuration.SettingKeys.HealthIncrementalSince));

        db.HealthFiles.Add(new HealthFile { RootFolderId=file.RootFolderId,RelativePath="two.cbz",ChapterFileId=waiting.Id,AnalyzedAt=start.AddDays(4) });
        await db.SaveChangesAsync();
        Assert.Equal(first,await HealthWorker.AdvanceBaselineAsync(db,settings,first,start.AddDays(30),default));
        var older=await HealthWorker.AdvanceBaselineAsync(db,settings,start,start.AddDays(30),default);
        Assert.Equal(start.AddDays(3),older);
    }
    [Fact] public async Task The_incremental_baseline_never_passes_the_margin_behind_now()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var settings=new FakeAppSettings();
        var start=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        var now=start.AddDays(10);
        db.ChapterFiles.Single(f=>f.Id==file.ChapterFileId).DateAdded=now.AddMinutes(-10);
        file.AnalyzedAt=now;
        await db.SaveChangesAsync();

        var moved=await HealthWorker.AdvanceBaselineAsync(db,settings,start,now,default);
        Assert.Equal(now-HealthWorker.BaselineMargin,moved);
        Assert.Equal(moved.ToString("O"),await settings.GetAsync(Maki.Core.Configuration.SettingKeys.HealthIncrementalSince));

        db.ChapterFiles.Add(new ChapterFile { SeriesId=file.SeriesId!.Value,RelativePath="late.cbz",Size=1,DateAdded=now.AddMinutes(-30) });
        await db.SaveChangesAsync();
        Assert.Equal(moved,await HealthWorker.AdvanceBaselineAsync(db,settings,moved,now,default));
        Assert.Contains("late.cbz",await HealthWorker.UnanalysedSince(db,moved).Select(f=>f.RelativePath).ToListAsync());
    }
    [Fact] public async Task A_verified_file_is_not_downgraded_by_a_later_index_pass()
    {
        using var db=fixture.NewContext();
        var file=await SeedPages(db,4,2,verify:true);
        Assert.True(HealthScanService.Analysis(file).Verified);
        Assert.Equal(ArchiveHealthAnalyzer.VerifyVersion,file.VerifiedVersion);
        var hash=file.ContentHash;
        Assert.NotNull(hash);
        // Pretend the index layer changed underneath it: the file re-analyses, and stays verified.
        // Losing the content hash here would quietly break replacing and deleting it.
        file.AnalyzerVersion=0;
        await new HealthScanService(db).AnalyzeAsync(file,root,false,default);
        Assert.Equal(ArchiveHealthAnalyzer.IndexVersion,file.AnalyzerVersion);
        Assert.Equal(ArchiveHealthAnalyzer.VerifyVersion,file.VerifiedVersion);
        Assert.True(HealthScanService.Analysis(file).Verified);
        Assert.Equal(hash,file.ContentHash);
    }
    [Fact] public async Task Bumping_the_verify_analyzer_costs_an_indexed_library_nothing()
    {
        using var db=fixture.NewContext();
        var file=await SeedPages(db,4,2);
        Assert.False(HealthScanService.Analysis(file).Verified);
        Assert.Equal(0,file.VerifiedVersion);
        var analysis=file.AnalysisJson;
        // A file nobody asked to read is current at the index version, whatever the verify one is.
        await new HealthScanService(db).AnalyzeAsync(file,root,false,default);
        Assert.Equal(analysis,file.AnalysisJson);
        Assert.Equal(0,file.VerifiedVersion);
    }
    [Fact] public void Every_health_action_and_preview_is_admin_only()
    {
        Assert.Equal(Policies.Admin,typeof(HealthController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.DoesNotContain(typeof(HealthController).GetMethods(),m=>m.GetCustomAttribute<AllowAnonymousAttribute>()!=null);
        Assert.Equal(Policies.Admin,typeof(SystemController).GetMethod("Health")!.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
    }
    [Fact] public async Task Bulk_acknowledge_touches_only_the_named_checks_and_can_reopen_them()
    {
        using var db=fixture.NewContext();
        db.HealthChecks.AddRange(
            new HealthCheckRecord{Id="legacy:series:1",Category="library",Status="warning"},
            new HealthCheckRecord{Id="legacy:series:2",Category="library",Status="warning"},
            new HealthCheckRecord{Id="legacy:series:3",Category="library",Status="warning"});
        await db.SaveChangesAsync();
        var controller=new HealthController(db,null!,null!,null!,null!,null!,null!,null!,null!,null!);
        var done=Assert.IsType<OkObjectResult>(await controller.AcknowledgeMany(new HealthController.CheckReviewMany(["legacy:series:1","legacy:series:2","missing"],true),default));
        Assert.Equal(2,done.Value!.GetType().GetProperty("updated")!.GetValue(done.Value));
        Assert.Equal(["legacy:series:1","legacy:series:2"],db.HealthChecks.Where(c=>c.Acknowledged).OrderBy(c=>c.Id).Select(c=>c.Id).ToList());
        await controller.AcknowledgeMany(new HealthController.CheckReviewMany(["legacy:series:1","legacy:series:2"],false),default);
        Assert.DoesNotContain(db.HealthChecks,c=>c.Acknowledged);
    }
    [Fact] public async Task Ignores_survive_rescan_but_new_content_reopens()
    {
        using var db=fixture.NewContext(); var file=await Seed(db);
        var finding=await db.HealthFindings.FirstAsync(f=>f.Kind=="noPages"); finding.State="ignored"; await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default);
        Assert.Equal("ignored",finding.State);
        using(var zip=ZipFile.Open(Path.Combine(root,"one.cbz"),ZipArchiveMode.Update)) { using var stream=zip.CreateEntry("new.txt").Open(); stream.WriteByte(42); }
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default);
        Assert.Equal("resolved",finding.State);
        Assert.Contains(db.HealthFindings,f=>f.Version==file.Version && f.Kind=="noPages" && f.State=="open");
    }
    [Fact] public async Task Shared_file_deletion_preserves_chapters_history_and_wanted()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        var chapters=await db.Chapters.OrderBy(c=>c.Id).ToListAsync();
        db.ReaderBookmarks.Add(new(){UserId=1,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=2}); await db.SaveChangesAsync();
        var service=Operations(db); var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        await service.ApplyAsync(op.Id,file.Version,true,false,default);
        Assert.False(File.Exists(Path.Combine(root,"one.cbz"))); Assert.Empty(db.ChapterFiles);
        Assert.Equal(2,await db.Chapters.CountAsync()); Assert.True(chapters[0].Wanted); Assert.False(chapters[1].Wanted);
        Assert.All(chapters,c=>Assert.Null(c.ChapterFileId)); Assert.Single(db.ReaderBookmarks); Assert.Equal("completed",op.Status);
    }
    [Fact] public async Task Deleting_a_missing_archive_frees_its_chapters()
    {
        using var db=fixture.NewContext(); var file=await Seed(db,true);
        File.Delete(Path.Combine(root,"one.cbz"));
        await new HealthScanService(db).AnalyzeAsync(file,root,true,default);
        Assert.Equal(-1,file.Size); Assert.Contains(db.HealthFindings,f=>f.Kind=="missing");
        var service=Operations(db); var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        // Nothing to unlink is the whole point: the chapters read as downloaded until the record goes.
        await service.ApplyAsync(op.Id,file.Version,true,false,default);
        Assert.Equal("completed",op.Status); Assert.Empty(db.ChapterFiles); Assert.True(file.Removed);
        Assert.All(await db.Chapters.ToListAsync(),c=>Assert.Null(c.ChapterFileId));
        Assert.Equal(2,await db.Chapters.CountAsync());
    }
    [Fact] public async Task Stale_review_cannot_delete_changed_bytes()
    {
        using var db=fixture.NewContext(); var file=await Seed(db);
        var service=Operations(db);var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        await File.AppendAllTextAsync(Path.Combine(root,"one.cbz"),"changed");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>service.ApplyAsync(op.Id,file.Version,true,false,default)); Assert.True(File.Exists(Path.Combine(root,"one.cbz")));
    }
    [Fact] public async Task Confirmation_is_required_and_path_escape_is_rejected()
    {
        using var db=fixture.NewContext();var file=await Seed(db);var service=Operations(db);
        var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>service.ApplyAsync(op.Id,file.Version,false,false,default));
        Assert.Throws<InvalidOperationException>(()=>HealthPaths.Resolve(root,"../outside.cbz"));
    }
    [Fact] public void A_library_root_that_is_itself_a_link_resolves_but_links_inside_it_do_not()
    {
        var real=Directory.CreateTempSubdirectory("maki-health-real-").FullName;
        var outside=Directory.CreateTempSubdirectory("maki-health-outside-").FullName;
        var linkedRoot=Path.Combine(root,"library");
        try
        {
            Directory.CreateDirectory(Path.Combine(real,"Series"));
            Assert.True(TestLinks.TryLinkDirectory(linkedRoot,real));
            Assert.Equal(Path.Combine(linkedRoot,"one.cbz"),HealthPaths.Resolve(linkedRoot,"one.cbz"));
            var inner=Path.Combine(real,"escape");
            Assert.True(TestLinks.TryLinkDirectory(inner,outside));
            Assert.Throws<InvalidOperationException>(()=>HealthPaths.Resolve(linkedRoot,"escape/one.cbz"));
        }
        finally
        {
            TestLinks.UnlinkDirectory(Path.Combine(real,"escape"));
            TestLinks.UnlinkDirectory(linkedRoot);
            Directory.Delete(real,true);Directory.Delete(outside,true);
        }
    }
    [Fact] public async Task Interrupted_deletion_finishes_links_only_when_file_is_gone()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var service=Operations(db);
        var op=await service.PreviewDeleteAsync(file.Id,file.Version,1,default);op.Status="deleting";await db.SaveChangesAsync();
        File.Delete(Path.Combine(root,"one.cbz"));await service.RecoverAsync(default);
        Assert.Equal("completed",op.Status);Assert.Empty(db.ChapterFiles);Assert.Equal(2,await db.Chapters.CountAsync());
    }
    [Fact] public async Task A_scan_retires_an_unlinked_archive_that_is_gone_from_disk()
    {
        // What a relink that deletes superseded single chapters leaves behind: the ChapterFile row
        // is gone with the file, but the inventory still lists the path.
        using var db=fixture.NewContext();var file=await Seed(db);
        File.Delete(Path.Combine(root,"one.cbz"));
        var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        db.ChangeTracker.Clear();
        Assert.True((await db.HealthFiles.SingleAsync()).Removed);
        Assert.DoesNotContain(db.HealthFindings,f=>f.State=="open");
        Assert.DoesNotContain(db.HealthFindings,f=>f.Kind=="missing");
    }
    // Listed by a version that still looked at them, and on disk all the same.
    [Fact] public async Task A_scan_retires_rows_of_mac_stubs_and_of_makis_own_config_folder()
    {
        using var db=fixture.NewContext();var file=await Seed(db);
        var config=Directory.CreateDirectory(Path.Combine(root,"config","cache")).Parent!.FullName;
        foreach(var path in new[]{"._one.cbz","config/cache/staged.cbz"})
        {
            File.Copy(Path.Combine(root,"one.cbz"),Path.Combine(root,path));
            db.HealthFiles.Add(new HealthFile{RootFolderId=file.RootFolderId,RelativePath=path,Status="complete"});
        }
        var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db,new AppPaths(config)).RunAsync(scan,default);
        db.ChangeTracker.Clear();
        Assert.Equal(["one.cbz"],db.HealthFiles.Where(f=>!f.Removed).Select(f=>f.RelativePath).ToList());
    }
    [Fact] public async Task A_full_scan_retires_rows_of_a_root_that_no_longer_exists_and_clears_the_duplicate_on_the_twin()
    {
        // A series moved to another root before its rows followed it, then the old root deleted:
        // the stranded row keeps the file's hash, so the file's new row reads as its duplicate.
        using var db=fixture.NewContext();var file=await Seed(db,true);
        var stranded=new HealthFile{RootFolderId=file.RootFolderId+100,RelativePath="one.cbz",Status="complete",ContentHash=file.ContentHash,VerifiedVersion=file.VerifiedVersion,AnalyzerVersion=file.AnalyzerVersion};
        db.HealthFiles.Add(stranded);await db.SaveChangesAsync();
        db.HealthFindings.Add(new HealthFinding{FileId=stranded.Id,Version=stranded.Version,Kind="duplicate",MessageKey="health.finding.duplicate"});
        db.HealthFindings.Add(new HealthFinding{FileId=file.Id,Version=file.Version,Kind="duplicate",MessageKey="health.finding.duplicate"});
        var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        db.ChangeTracker.Clear();
        Assert.Equal("completed",scan.Status);
        Assert.True((await db.HealthFiles.SingleAsync(f=>f.Id==stranded.Id)).Removed);
        Assert.False((await db.HealthFiles.SingleAsync(f=>f.Id==file.Id)).Removed);
        Assert.DoesNotContain(db.HealthFindings,f=>f.FileId==stranded.Id&&f.State=="open");
        Assert.DoesNotContain(db.HealthFindings,f=>f.Kind=="duplicate"&&f.State=="open");
    }
    [Fact] public async Task A_scan_still_reports_a_linked_archive_that_is_gone_from_disk()
    {
        using var db=fixture.NewContext();await Seed(db,true);
        File.Delete(Path.Combine(root,"one.cbz"));
        // An empty root reads as a share that dropped off.
        File.WriteAllText(Path.Combine(root,"other.txt"),"");
        var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        db.ChangeTracker.Clear();
        Assert.False((await db.HealthFiles.SingleAsync()).Removed);
        Assert.Contains(db.HealthFindings,f=>f.Kind=="missing"&&f.State=="open");
    }
    [Fact] public async Task A_scan_that_only_skipped_series_with_active_downloads_leaves_no_history_row()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);
        db.DownloadQueue.Add(new DownloadQueueItem{SeriesId=file.SeriesId!.Value,Status=QueueStatus.Queued});
        var scan=new HealthScan{Verify=true};db.HealthScans.Add(scan);await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);
        Assert.Equal("completed",scan.Status);
        Assert.DoesNotContain(db.HealthHistory,h=>h.Kind=="scan");
    }
    [Fact] public async Task A_verify_of_a_file_that_cannot_be_opened_records_a_finding_and_stamps_it_analysed()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);
        file.AnalyzedAt=null;await db.SaveChangesAsync();
        await using(new FileStream(Path.Combine(root,"one.cbz"),FileMode.Open,FileAccess.Read,FileShare.None))
            await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true);
        Assert.NotNull(file.AnalyzedAt);
        Assert.Contains(db.HealthFindings.Local,f=>f.Kind=="unreadable"&&f.State=="open");
    }
    [Fact] public async Task An_unchanged_verified_file_is_still_stamped_analysed()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);
        file.AnalyzedAt=null;await db.SaveChangesAsync();
        await new HealthScanService(db).AnalyzeAsync(file,root,false,default,0,true);
        Assert.NotNull(file.AnalyzedAt);
    }
    [Fact] public async Task Unavailable_root_does_not_resolve_prior_findings()
    {
        using var db=fixture.NewContext();var file=await Seed(db); var scan=new HealthScan();db.HealthScans.Add(scan);await db.SaveChangesAsync();
        var folder=await db.RootFolders.SingleAsync();folder.Path=Path.Combine(root,"unavailable");await db.SaveChangesAsync();
        await new HealthScanService(db).RunAsync(scan,default);Assert.Equal("partial",scan.Status);Assert.Contains(db.HealthFindings,f=>f.State=="open");
    }

    private async Task<HealthOperation> Stage(MakiDbContext db, HealthFile file)
    {
        var op = new HealthOperation { FileId=file.Id,Version=file.Version,Status="review",UserId=1 };
        db.HealthOperations.Add(op);await db.SaveChangesAsync();
        var candidates=new List<RepairCandidate>();
        foreach(var chapter in await db.Chapters.ToListAsync())
        {
            var relative=$".maki/health/{op.Id}/chapter-{chapter.Id}.cbz";
            var path=Path.Combine(root,relative);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var zip=ZipFile.Open(path,ZipArchiveMode.Create))
            { using var stream=zip.CreateEntry("001.png").Open(); stream.Write(new Raster(8,8).EncodePng()); }
            var analysis=await ArchiveHealthAnalyzer.AnalyzeAsync(path,default,null,null,verify:true);
            candidates.Add(new(chapter.Id,relative,analysis.Hash!,analysis,SourceChapterId:$"upload-{chapter.Id}"));
        }
        op.JournalJson=JsonSerializer.Serialize(candidates,HealthScanService.Json);await db.SaveChangesAsync();return op;
    }
    [Fact] public async Task Shared_volume_repair_preserves_read_history_and_resets_all_users_positions()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var chapters=await db.Chapters.OrderBy(c=>c.Id).ToListAsync();
        var other=fixture.SeedUser("other");
        foreach(var userId in new[]{1,other})
        {
            db.ReaderBookmarks.Add(new(){UserId=userId,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=4});
            db.ChapterProgress.Add(new(){UserId=userId,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=4,PageCount=5,Completed=true,ReadSeconds=120});
        }
        db.ChapterNotes.Add(new(){AuthorId=other,SeriesId=chapters[0].SeriesId,ChapterId=chapters[0].Id,PageIndex=4,Body="page four"});
        await db.SaveChangesAsync();SeedKoreaderId(chapters[0].ChapterFileId!.Value);var op=await Stage(db,file);var service=Operations(db);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>service.ApplyAsync(op.Id,file.Version,true,false,default));
        Assert.True(File.Exists(Path.Combine(root,"one.cbz")));
        const UnixFileMode mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead;
        if(!OperatingSystem.IsWindows())File.SetUnixFileMode(Path.Combine(root,"one.cbz"),mode);
        await service.ApplyAsync(op.Id,file.Version,true,true,default);
        Assert.Equal("completed",op.Status);Assert.Equal(2,await db.ChapterFiles.CountAsync());Assert.Empty(db.ReaderBookmarks);
        if(OperatingSystem.IsLinux())foreach(var path in db.ChapterFiles.AsNoTracking().Select(f=>f.RelativePath).ToList())Assert.Equal(mode,File.GetUnixFileMode(Path.Combine(root,path)));
        Assert.All(db.ChapterProgress,p=>{Assert.Equal(0,p.PageIndex);Assert.True(p.Completed);Assert.Equal(120,p.ReadSeconds);});
        Assert.True(chapters[0].Wanted);Assert.False(chapters[1].Wanted);Assert.Empty(db.StatsEvents);
        // A note outlives the reset, but its page no longer means anything.
        var note=Assert.Single(db.ChapterNotes.AsNoTracking());Assert.Equal(chapters[0].Id,note.ChapterId);Assert.Null(note.PageIndex);
        // The pages moved, so a copy of the old archive on a device no longer reads true.
        Assert.Empty(db.KoreaderDocuments.AsNoTracking());
    }
    // Through a context of its own: one the service tracks would be cascaded by EF rather than by the database.
    private void SeedKoreaderId(int chapterFileId)
    {
        using var db=fixture.NewContext();
        db.KoreaderDocuments.Add(new(){ChapterFileId=chapterFileId,Kind=KoreaderDigestKind.Binary,Digest=new string('d',32),CreatedAt=DateTime.UtcNow});
        db.SaveChanges();
    }
    [Fact] public async Task A_repair_that_keeps_every_page_in_place_moves_the_koreader_ids_to_the_replacement()
    {
        using var db=fixture.NewContext();
        var folder=new RootFolder{Path=root};db.RootFolders.Add(folder);await db.SaveChangesAsync();
        var path=Path.Combine(root,"one.cbz");
        using(var zip=ZipFile.Open(path,ZipArchiveMode.Create))
        {
            using(var info=zip.CreateEntry("ComicInfo.xml").Open()) info.Write("<ComicInfo/>"u8);
            using var page=zip.CreateEntry("001.png").Open(); page.Write(new Raster(8,8).EncodePng());
        }
        var series=new Series{Title="Kept pages",SortTitle="kept pages",RootFolderId=folder.Id,FolderName="Test"};db.Series.Add(series);await db.SaveChangesAsync();
        var cf=new ChapterFile{SeriesId=series.Id,RelativePath="one.cbz",Size=new FileInfo(path).Length};db.ChapterFiles.Add(cf);await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter{SeriesId=series.Id,ChapterFileId=cf.Id,Number=1});
        var file=new HealthFile{RootFolderId=folder.Id,RelativePath="one.cbz",ChapterFileId=cf.Id,SeriesId=series.Id};db.HealthFiles.Add(file);
        await db.SaveChangesAsync();await new HealthScanService(db).AnalyzeAsync(file,root,true,default,0,true);
        SeedKoreaderId(cf.Id);var op=await Stage(db,file);

        await Operations(db).ApplyAsync(op.Id,file.Version,true,false,default);

        Assert.Equal("completed",op.Status);
        var replacement=await db.ChapterFiles.SingleAsync();
        Assert.NotEqual(cf.Id,replacement.Id);
        // Measuring the file later reads its tier from the upload it came from.
        Assert.Equal($"upload-{(await db.Chapters.SingleAsync()).Id}",replacement.SourceChapterId);
        Assert.Equal(replacement.Id,(await db.KoreaderDocuments.AsNoTracking().SingleAsync()).ChapterFileId);
    }
    [Fact] public async Task Changed_candidate_is_rejected_before_original_is_moved()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var op=await Stage(db,file);
        await File.AppendAllTextAsync(Path.Combine(root,HealthOperationService.Candidates(op)[0].RelativePath),"changed");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>Operations(db).ApplyAsync(op.Id,file.Version,true,true,default));
        Assert.True(File.Exists(Path.Combine(root,"one.cbz")));Assert.Single(db.ChapterFiles);
    }
    [Fact] public async Task Interrupted_replacement_restores_original_and_keeps_links()
    {
        using var db=fixture.NewContext();var file=await Seed(db,true);var op=await Stage(db,file);
        var rollback=Path.Combine(root,$".maki/health/{op.Id}/original.cbz");File.Move(Path.Combine(root,"one.cbz"),rollback);
        op.Status="applying";await db.SaveChangesAsync();await Operations(db).RecoverAsync(default);
        Assert.True(File.Exists(Path.Combine(root,"one.cbz")));Assert.Equal("failed",op.Status);Assert.Single(db.ChapterFiles);Assert.All(db.Chapters,c=>Assert.NotNull(c.ChapterFileId));
    }
}

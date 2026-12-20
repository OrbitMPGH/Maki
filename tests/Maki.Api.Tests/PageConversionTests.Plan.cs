using Maki.Core.Storage;
namespace Maki.Api.Tests;
public sealed class PageConversionPlanTests : PageConversionTestBase {
    private static readonly PageConversionPlan HighPlan =
        PageConversionPlan.For(new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false));
    private void SetSeries(Action<Series> change) { using var db = _world.Db.NewContext(); change(db.Series.Single(s => s.Id == _world.SeriesId)); db.SaveChanges(); }
    private void AddRule(PageConversionConditions conditions, bool skip, PageConversionStop? stop = null, int order = 0) {
        using var db = _world.Db.NewContext();
        db.PageConversionRules.Add(new PageConversionRule { Order = order, ConditionsJson = conditions.ToJson(), Skip = skip, Stop = stop });
        db.SaveChanges();
    }
    [Fact] public async Task A_recheck_clears_only_the_answers_the_plan_now_gives_differently() {
        var (_, same, _) = JpegChapter(1);
        var (_, differs, _) = JpegChapter(2);
        var (_, unknown, _) = JpegChapter(3);
        var (_, converted, _) = JpegChapter(4);
        var (_, hard, _) = JpegChapter(5);
        Stamp(same, "webp:high");
        Stamp(differs, "skip");
        Stamp(unknown, null);
        Stamp(converted, "webp:balanced", originalFormat: "jpg");
        Stamp(hard, PlanAction.HardSkipName);
        using (var db = _world.Db.NewContext()) { Equal(2, await new PageConversionPlanService(db).RecheckAsync(HighPlan, null, default)); }
        Equal("webp:high", Row(same).CheckedWith);
        NotNull(Row(same).ConversionCheckedAtUtc);
        Equal((null, (DateTime?)null), (Row(differs).CheckedWith, Row(differs).ConversionCheckedAtUtc));
        Null(Row(unknown).ConversionCheckedAtUtc);
        Equal("webp:balanced", Row(converted).CheckedWith);
        NotNull(Row(converted).ConversionCheckedAtUtc);
        Equal("skip:hard", Row(hard).CheckedWith);
        NotNull(Row(hard).ConversionCheckedAtUtc);
        Stamp(differs, "skip");
        using (var db = _world.Db.NewContext()) { Equal(0, await new PageConversionPlanService(db).RecheckAsync(null, null, default)); }
        NotNull(Row(differs).ConversionCheckedAtUtc);
    }
    [Fact] public async Task The_pass_records_its_answer_on_converted_skipped_and_hardlinked_files() {
        var (_, converted, _) = JpegChapter(1);
        var (_, seeding, seedingPath) = JpegChapter(2);
        True(FileLinker.TryHardlink(seedingPath, Combine(_world.Root, "seeding.cbz")), "this filesystem cannot hardlink");
        using (var db = _world.Db.NewContext()) {
            Equal(FileConversionStatus.Converted, (await Service(db).ConvertAsync(converted, HighPlan, new PageConversionPassCache(), default)).Status);
            Equal(FileConversionStatus.Hardlinked, (await Service(db).ConvertAsync(seeding, HighPlan, new PageConversionPassCache(), default)).Status);
        }
        Equal("webp:high", Row(converted).CheckedWith);
        Equal("skip:hard", Row(seeding).CheckedWith);
        NotNull(Row(seeding).ConversionCheckedAtUtc);
    }
    [Fact] public async Task A_file_the_plan_skips_is_checked_as_skip_and_left_untouched() {
        var (_, fileId, path) = JpegChapter(1);
        var hash = Hash(path);
        AddRule(new PageConversionConditions(Tiers: ["aggregator"]), skip: true);
        using (var db = _world.Db.NewContext()) { Null(await PageConversionOptions.LoadPlanAsync(db, default)); }
        EnableConversion();
        using (var db = _world.Db.NewContext()) {
            var plan = (await PageConversionOptions.LoadPlanAsync(db, default))!;
            var result = await Service(db).ConvertAsync(fileId, plan, new PageConversionPassCache(), default);
            Equal((FileConversionStatus.Unchanged, (ArchiveConversionOutcome?)null), (result.Status, result.Outcome));
        }
        Equal(hash, Hash(path));
        Equal("skip", Row(fileId).CheckedWith);
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        Empty(TrashedOriginals());
    }
    [Fact] public async Task A_series_set_to_never_is_skipped_and_one_set_to_a_stop_converts_at_it() {
        var (_, fileId, _) = JpegChapter(1);
        SetSeries(s => s.PageConversion = PageConversionOverride.Never);
        using (var db = _world.Db.NewContext()) { await Service(db).ConvertAsync(fileId, HighPlan, new PageConversionPassCache(), default); }
        Equal("skip", Row(fileId).CheckedWith);
        SetSeries(s => s.PageConversion = PageConversionOverride.Balanced);
        using (var db = _world.Db.NewContext()) { await new PageConversionPlanService(db).RecheckAsync(HighPlan, _world.SeriesId, default); Equal(FileConversionStatus.Converted, (await Service(db).ConvertAsync(fileId, HighPlan, new PageConversionPassCache(), default)).Status); }
        Equal("webp:balanced", Row(fileId).CheckedWith);
    }
    [Fact] public async Task A_file_whose_middle_pages_do_not_shrink_is_checked_without_a_rewrite() {
        var (_, fileId, path) = JpegChapter(1, quality: 35);
        var hash = Hash(path);
        var encoded = false;
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, converter: (source, target, settings, ct) => { encoded = true; return ArchivePageConverter.ConvertAsync(source, target, settings, ct); });
            var result = await service.ConvertAsync(fileId, HighPlan, new PageConversionPassCache(), default);
            Equal((FileConversionStatus.Unchanged, ArchiveConversionOutcome.NotSmaller), (result.Status, result.Outcome));
        }
        False(encoded);
        Equal(hash, Hash(path));
        Equal("webp:high", Row(fileId).CheckedWith);
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        Empty(TmpFiles());
    }
    [Fact] public async Task The_probe_lets_a_file_whose_pages_shrink_through_to_the_full_conversion() {
        var (_, fileId, path) = JpegChapter(1);
        True(await ArchivePageConverter.ProbeAsync(path, HighPlan.Settings(PageConversionStop.High), default));
        False(await ArchivePageConverter.ProbeAsync(path, HighPlan.Settings(PageConversionStop.Lossless), default));
        Equal(FileConversionStatus.Converted, (await ConvertAsync(fileId)).Status);
    }
    [Theory] [InlineData(ReadFileCleanup.On, 3, false, false)]
    [InlineData(ReadFileCleanup.On, -20, true, false)]
    [InlineData(ReadFileCleanup.Off, 3, true, false)]
    [InlineData(ReadFileCleanup.On, 3, false, true)]
    public async Task A_file_read_file_cleanup_deletes_within_a_week_is_passed_over_unchecked(ReadFileCleanup mode, int readDaysAgo, bool converts, bool never) {
        var (chapterId, fileId, path) = JpegChapter(1);
        var hash = Hash(path);
        SetSeries(s => (s.ReadFileCleanup, s.PageConversion) = (mode, never ? PageConversionOverride.Never : PageConversionOverride.Default));
        await _world.Settings.SetAsync(SettingKeys.ReadFileCleanupKeepLast, "false");
        await _world.Settings.SetAsync(SettingKeys.ReadFileCleanupDays, "7");
        var reader = _world.Db.SeedUser("cleanup-reader");
        _world.Db.Do(db =>
{
var finished = DateTime.UtcNow.AddDays(-Math.Abs(readDaysAgo));
            if (readDaysAgo < 0) { db.ChapterFiles.Single(f => f.Id == fileId).DateAdded = DateTime.UtcNow.AddDays(30); }
            db.ChapterProgress.Add(new ChapterProgress { UserId = reader, SeriesId = _world.SeriesId, ChapterId = chapterId, Completed = true, StartedAt = finished, UpdatedAt = finished, CompletedAt = finished });
});
        var result = await ConvertAsync(fileId);
        Equal(converts ? FileConversionStatus.Converted : FileConversionStatus.Unchanged, result.Status);
        Equal(converts || never, Row(fileId).ConversionCheckedAtUtc is not null);
        Equal(converts, Hash(path) != hash);
        if (never) { Equal("skip", Row(fileId).CheckedWith); }
    }
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task A_download_is_converted_or_left_as_the_plan_says_and_records_the_answer(bool skipOfficial) {
        EnableConversion();
        if (skipOfficial) { AddRule(new PageConversionConditions(Tiers: ["official"]), skip: true); }
        Directory.CreateDirectory(_world.Library);
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var jpegs = Enumerable.Range(0, 3).Select(i => ScanJpeg(320, 480, i)).ToList();
        _world.OfficialPages = c => new ChapterPages([.. jpegs.Select((bytes, i) => new PageRequest($"https://official.test/{c.SourceChapterId}/{i}.jpg", Data: bytes))]);
        int itemId;
        using (var db = _world.Db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = chapterId, SourceMappingId = _world.OfficialMappingId, SourceChapterId = "o1", QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }
        await _world.ProcessAsync(itemId);
        await QueueWorker().RunQueueAsync(default);
        using var check = _world.Db.NewContext();
        Equal(QueueStatus.Completed, check.DownloadQueue.Single(q => q.Id == itemId).Status);
        var file = check.Chapters.Include(c => c.ChapterFile).Single(c => c.Id == chapterId).ChapterFile!;
        NotNull(file.ConversionCheckedAtUtc);
        Null(file.ConversionQueuedAtUtc);
        if (skipOfficial) { Equal(("skip", "jpg", (string?)null), (file.CheckedWith, file.ImageFormat, file.OriginalImageFormat)); Equal(0, file.ConversionSavedBytes); }
        else { Equal(("webp:high", "webp", "jpg"), (file.CheckedWith, file.ImageFormat, file.OriginalImageFormat)); }
    }
    [Fact] public async Task The_scope_counts_each_file_once_where_the_plan_puts_it() {
        _world.Chapter(1, f => (f.Size, f.ImageFormat) = (100, "jpg"));
        _world.Chapter(2, f => (f.Size, f.ImageFormat, f.Tier) = (200, "png", QualityTier.Official));
        _world.Chapter(3, f => (f.Size, f.ImageFormat, f.Tier) = (400, "jpg", QualityTier.Official));
        _world.Chapter(4, f => (f.Size, f.ImageFormat) = (800, "webp"));
        _world.Chapter(5, f => (f.Size, f.ImageFormat, f.OriginalImageFormat) = (1600, "webp", "jpg"));
        _world.Chapter(6, f => f.Size = 3200, extension: "pdf");
        _world.Db.Do(db =>
{
var other = new Series { Title = "Other", SortTitle = "other", FolderName = "Other", PageConversion = PageConversionOverride.Never, RootFolderId = db.Series.Single(s => s.Id == _world.SeriesId).RootFolderId };
            db.Series.Add(other);
            db.SaveChanges();
            db.ChapterFiles.Add(new ChapterFile { SeriesId = other.Id, RelativePath = "Other/Other 001.cbz", SourceName = "agg", Size = 6400, ImageFormat = "jpg" });
            var importing = new Series { Title = "Importing", SortTitle = "importing", FolderName = "Importing", PendingImportLink = PendingImportLink.Link, RootFolderId = other.RootFolderId };
            db.Series.Add(importing);
            db.SaveChanges();
            db.ChapterFiles.Add(new ChapterFile { SeriesId = importing.Id, RelativePath = "Importing/Importing 001.cbz", SourceName = "agg", Size = 12800, ImageFormat = "jpg" });
});
        using var context = _world.Db.NewContext();
        var result = await Controller(context).Scope(new PageConversionController.ScopeRequest("webp", "high", false, [new PageConversionController.RuleDto(null, "Scrapes", new PageConversionConditions(Tiers: ["aggregator"]), "skip", null), new PageConversionController.RuleDto(null, "PNG", new PageConversionConditions(Formats: ["png", "jpg"]), "convert", "balanced"),
            new PageConversionController.RuleDto(null, "Never reached", new PageConversionConditions(Formats: ["png"]), "convert", "compact")
        ]), default);
        var scope = IsType<PageConversionPlanService.Scope>(IsType<OkObjectResult>(result).Value);
        Equal([new PageConversionPlanService.ScopeBucket(1, 100), new PageConversionPlanService.ScopeBucket(2, 600), new PageConversionPlanService.ScopeBucket(0, 0)], scope.Rules);
        Equal(new PageConversionPlanService.ScopeBucket(0, 0), scope.Default);
        Equal(new PageConversionPlanService.ScopeBucket(1, 6400), scope.Overrides);
        Equal(new PageConversionPlanService.ScopeBucket(1, 800), scope.AlreadyCompact);
        Equal(new PageConversionPlanService.ScopeBucket(1, 1600), scope.ConvertedEarlier);
        var noRules = IsType<PageConversionPlanService.Scope>(IsType<OkObjectResult>(await Controller(context).Scope(new PageConversionController.ScopeRequest(null, "high", false, null), default)).Value);
        Empty(noRules.Rules);
        Equal(new PageConversionPlanService.ScopeBucket(3, 700), noRules.Default);
    }
    public static TheoryData<PageConversionController.RuleDto> InvalidRules => new() {
        new PageConversionController.RuleDto(null, "", null, "delete", null),
        new PageConversionController.RuleDto(null, "", null, "convert", null),
        new PageConversionController.RuleDto(null, "", null, "convert", "best"),
        new PageConversionController.RuleDto(null, "", new PageConversionConditions(Tiers: ["gold"]), "skip", null),
        new PageConversionController.RuleDto(null, "", new PageConversionConditions(Formats: ["heic"]), "skip", null),
        new PageConversionController.RuleDto(null, "", new PageConversionConditions(BppUnder: 0), "skip", null),
        new PageConversionController.RuleDto(null, "", new PageConversionConditions(BppOver: -1), "skip", null),
        new PageConversionController.RuleDto(null, "", new PageConversionConditions(SizeOverBytes: 0), "skip", null),
        new PageConversionController.RuleDto(null, "", new PageConversionConditions(SizeUnderBytes: -5), "skip", null)
    };
    [Theory] [MemberData(nameof(InvalidRules))]
    public async Task An_invalid_rule_is_refused_and_nothing_is_saved(PageConversionController.RuleDto rule) {
        using var db = _world.Db.NewContext();
        var valid = new PageConversionController.RuleDto(null, "Fine", null, "skip", null);
        BadReq(await Controller(db).SaveRules(new PageConversionController.RulesDto([valid, rule]), default));
        Empty(_world.Db.NewContext().PageConversionRules);
    }
    [Fact] public async Task More_than_fifty_rules_are_refused() {
        using var db = _world.Db.NewContext();
        var rules = Enumerable.Range(0, PageConversionController.MaxRules + 1).Select(i => new PageConversionController.RuleDto(null, $"Rule {i}", null, "skip", null)).ToList();
        BadReq(await Controller(db).SaveRules(new PageConversionController.RulesDto(rules), default));
    }
    [Fact] public async Task Saved_rules_replace_the_list_and_come_back_in_the_order_sent() {
        PageConversionController.RulesDto Read(IActionResult result) => IsType<PageConversionController.RulesDto>(IsType<OkObjectResult>(result).Value);
        using var db = _world.Db.NewContext();
        var controller = Controller(db);
        Read(await controller.SaveRules(new PageConversionController.RulesDto([new PageConversionController.RuleDto(null, "Old", null, "skip", null)]), default));
        var saved = Read(await controller.SaveRules(new PageConversionController.RulesDto([new PageConversionController.RuleDto(null, " Volumes ", new PageConversionConditions(Tiers: ["Volume"]), "convert", "Balanced"), new PageConversionController.RuleDto(7, "Tagged", new PageConversionConditions(Tags: ["keep-original"]), "skip", "high")]), default));
        Equal(["Volumes", "Tagged"], saved.Rules!.Select(r => r.Name));
        All(saved.Rules!, r => NotNull(r.Id));
        Equal(("convert", "balanced"), (saved.Rules![0].Action, saved.Rules[0].Stop));
        Equal(("skip", (string?)null), (saved.Rules[1].Action, saved.Rules[1].Stop));
        Equal(new[] { "volume" }, saved.Rules[0].Conditions!.Tiers!);
        Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(Read(await controller.Rules(default))));
        Equal([0, 1], _world.Db.NewContext().PageConversionRules.OrderBy(r => r.Id).Select(r => r.Order).ToList());
        var json = JsonSerializer.Serialize(saved.Rules[1], new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Contains("\"tags\":[\"keep-original\"]", json);
        DoesNotContain("tiers", json);
        DoesNotContain("bppUnder", json);
        _world.Db.Do(raw =>
{
raw.PageConversionRules.Add(new PageConversionRule { Order = 2, ConditionsJson = "{not json", Skip = true });
});
        var status = Saved(await controller.Status(default));
        Equal(2, status.Library.RuleCount);
    }
    [Fact] public async Task Saving_rules_puts_files_back_in_line_where_their_answer_changed() {
        EnableConversion();
        var (_, fileId, _) = JpegChapter(1);
        Stamp(fileId, "webp:high");
        using var db = _world.Db.NewContext();
        await Controller(db).SaveRules(new PageConversionController.RulesDto([new PageConversionController.RuleDto(null, "", new PageConversionConditions(Tiers: ["official"]), "skip", null)]), default);
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        await Controller(db).SaveRules(new PageConversionController.RulesDto([new PageConversionController.RuleDto(null, "", new PageConversionConditions(Tiers: ["aggregator"]), "skip", null)]), default);
        Null(Row(fileId).ConversionCheckedAtUtc);
    }
    [Fact] public async Task A_series_override_puts_its_checked_files_back_in_line_when_it_changes_their_answer() {
        EnableConversion();
        var (_, fileId, _) = JpegChapter(1);
        Stamp(fileId, "webp:high");
        using var db = _world.Db.NewContext();
        var plans = new PageConversionPlanService(db);
        BadReq(await SeriesController(db).SetPageConversion(_world.SeriesId, new SeriesController.PageConversionRequest("Sometimes"), plans, default));
        BadReq(await SeriesController(db).SetPageConversion(_world.SeriesId, new SeriesController.PageConversionRequest("3"), plans, default));
        Contains("High", JsonSerializer.Serialize(IsType<OkObjectResult>(await SeriesController(db).SetPageConversion(_world.SeriesId, new SeriesController.PageConversionRequest("high"), plans, default)).Value));
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        await SeriesController(db).SetPageConversion(_world.SeriesId, new SeriesController.PageConversionRequest("Never"), plans, default);
        Null(Row(fileId).ConversionCheckedAtUtc);
        using var check = _world.Db.NewContext();
        Equal(PageConversionOverride.Never, check.Series.Single(s => s.Id == _world.SeriesId).PageConversion);
        Equal(1, Saved(await Controller(check).Status(default)).Library.OverrideSeries);
    }
    [Fact] public async Task Saving_new_settings_pauses_a_running_pass_and_saving_the_same_ones_does_not() {
        var worker = new PageConversionWorker(_world.Db.ScopeFactory(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance);
        using var db = _world.Db.NewContext();
        var controller = Controller(db, worker);
        await controller.Save(new PageConversionController.SettingsDto("webp", "high", false), default);
        await worker.StartPassAsync(default);
        await controller.Save(new PageConversionController.SettingsDto("webp", "high", false), default);
        Equal(PageConversionPassState.Running, await worker.StateAsync(default));
        var status = Saved(await controller.Save(new PageConversionController.SettingsDto("avif", "high", false), default));
        Equal(("paused", "settingsChanged"), (status.Pass.State, status.Pass.Hold));
        await worker.StartPassAsync(default);
        await controller.SaveRules(new PageConversionController.RulesDto([new PageConversionController.RuleDto(null, "", null, "skip", null)]), default);
        var snapshot = await worker.SnapshotAsync(default);
        Equal((PageConversionPassState.Paused, PageConversionHold.SettingsChanged), (snapshot.State, snapshot.Hold));
    }
    [Fact] public void A_revert_puts_back_what_the_plan_answered() {
        var checkedFile = new ChapterFile { ImageFormat = "jpg", ConversionCheckedAtUtc = DateTime.UtcNow, CheckedWith = "skip" };
        var snapshot = UpgradeEvaluator.Snapshot(checkedFile, 0);
        Equal("skip", snapshot.CheckedWith);
        var file = new ChapterFile { ImageFormat = "png" };
        QualitySnapshot.Parse(snapshot.Serialize())!.RestoreFormatOnto(file, DateTime.UtcNow);
        Equal(("jpg", "skip", (string?)null), (file.ImageFormat, file.CheckedWith, file.OriginalImageFormat));
        NotNull(file.ConversionCheckedAtUtc);
        new QualitySnapshot { ImageFormat = "jpg", StoredImageFormat = "webp", ConversionSavedBytes = 9, CheckedWith = "webp:high" }
            .RestoreFormatOnto(file, DateTime.UtcNow);
        Equal(("webp", "jpg", "webp:high"), (file.ImageFormat, file.OriginalImageFormat, file.CheckedWith));
        Null(UpgradeEvaluator.Snapshot(new ChapterFile { CheckedWith = "skip" }, 0).CheckedWith);
        file.ResetConversion();
        Null(file.CheckedWith);
    }
    [Fact] public async Task Turning_conversion_off_during_a_pass_holds_it_as_conversion_off() {
        var worker = new PageConversionWorker(_world.Db.ScopeFactory(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance);
        using var db = _world.Db.NewContext();
        var controller = Controller(db, worker);
        await controller.Save(new PageConversionController.SettingsDto("webp", "high", false), default);
        await worker.StartPassAsync(default);
        var status = Saved(await controller.Save(new PageConversionController.SettingsDto(null, "high", false), default));
        Equal(("paused", "conversionOff"), (status.Pass.State, status.Pass.Hold));
    }
    [Fact] public async Task A_pass_restarted_while_a_file_is_in_flight_decides_the_files_after_it_by_the_new_plan() {
        EnableConversion();
        var (_, first, _) = JpegChapter(1);
        var (_, second, _) = JpegChapter(2);
        var (_, third, _) = JpegChapter(3);
        PageConversionWorker worker = null!;
        var restarted = false;
        var services = new ServiceCollection();
        services.AddScoped(_ => _world.Db.NewContext());
        services.AddScoped(sp => Service(sp.GetRequiredService<MakiDbContext>(), converter: async (source, target, settings, ct) => { if (!restarted) { restarted = true; await worker.PauseAsync(ct); using var db = _world.Db.NewContext(); await Controller(db, worker).Save(new PageConversionController.SettingsDto("webp", "balanced", false), ct); await worker.StartPassAsync(ct); }
            return await ArchivePageConverter.ConvertAsync(source, target, settings, ct);
        }));
        worker = new PageConversionWorker(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance) { DelayBetweenFiles = TimeSpan.Zero };
        await worker.StartPassAsync(default);
        using var timeout = new CancellationTokenSource(Mins(2));
        await worker.StartAsync(timeout.Token);
        try {
            while (await worker.StateAsync(timeout.Token) != PageConversionPassState.Idle) { await Task.Delay(50, timeout.Token); }
        } finally { await worker.StopAsync(default); }
        True(restarted);
        Equal("webp:high", Row(first).CheckedWith);
        Equal("webp:balanced", Row(second).CheckedWith);
        Equal("webp:balanced", Row(third).CheckedWith);
    }
    [Fact] public async Task Saving_the_plan_stores_settings_and_rules_together_and_rechecks_against_both() {
        EnableConversion();
        var (_, fileId, _) = JpegChapter(1);
        Stamp(fileId, "webp:high");
        var worker = new PageConversionWorker(_world.Db.ScopeFactory(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance);
        using var db = _world.Db.NewContext();
        var controller = Controller(db, worker);
        await worker.StartPassAsync(default);
        var avif = new PageConversionController.SettingsDto("avif", "balanced", false);
        var scrapes = new PageConversionController.RuleDto(null, "Scrapes", new PageConversionConditions(Tiers: ["aggregator"]), "convert", "compact");
        BadReq(await controller.SavePlan(new PageConversionController.PlanDto(avif, [scrapes, new PageConversionController.RuleDto(null, "", null, "delete", null)]), default));
        BadReq(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("heic", "balanced", false), [scrapes]), default));
        BadReq(await controller.SavePlan(new PageConversionController.PlanDto(null, [scrapes]), default));
        Empty(_world.Db.NewContext().PageConversionRules);
        Equal(new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false), await PageConversionOptions.LoadAsync(db, default));
        Equal(PageConversionPassState.Running, await worker.StateAsync(default));
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        var status = Saved(await controller.SavePlan(new PageConversionController.PlanDto(avif, [scrapes]), default));
        Equal(avif, status.Settings);
        Equal(1, status.Library.RuleCount);
        Equal(("paused", "settingsChanged"), (status.Pass.State, status.Pass.Hold));
        Null(Row(fileId).ConversionCheckedAtUtc);
        Equal("avif", await new SettingsService(_world.Db.ScopeFactory()).GetAsync(SettingKeys.PageConversionFormat));
        Stamp(fileId, "avif:compact");
        await worker.StartPassAsync(default);
        status = Saved(await controller.SavePlan(new PageConversionController.PlanDto(avif, [scrapes]), default));
        Equal(("running", (string?)null), (status.Pass.State, status.Pass.Hold));
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        status = Saved(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto(null, "balanced", false), []), default));
        Equal(("paused", "conversionOff"), (status.Pass.State, status.Pass.Hold));
        Equal(0, status.Library.RuleCount);
        Null(await PageConversionOptions.LoadAsync(db, default));
        NotNull(Row(fileId).ConversionCheckedAtUtc);
    }
    [Fact] public async Task Colour_targets_are_saved_with_the_plan_and_read_back() {
        using var db = _world.Db.NewContext();
        var controller = Controller(db);
        var settings = new PageConversionController.SettingsDto("webp", "high", true, ColourFormat: "avif", ColourStop: "balanced");
        var rules = new[] { new PageConversionController.RuleDto(null, "Scrapes", new PageConversionConditions(Tiers: ["aggregator"]), "convert", "compact", Format: "avif", ColourFormat: "webp", ColourStop: "high"), new PageConversionController.RuleDto(null, "Volumes", new PageConversionConditions(Tiers: ["volume"]), "convert", "high", Format: "webp") };
        var status = Saved(await controller.SavePlan(new PageConversionController.PlanDto(settings, rules), default));
        Equal(settings, status.Settings);
        var plan = (await PageConversionOptions.LoadPlanAsync(db, default))!;
        Equal("webp:high/avif:balanced+png", plan.DefaultSettings.Name());
        Equal("avif:compact/webp:high+png", plan.Settings(plan.Rules[0]).Name());
        Equal("webp:high+png", plan.Settings(plan.Rules[1]).Name());
        var read = IsType<PageConversionController.RulesDto>(IsType<OkObjectResult>(await controller.Rules(default)).Value);
        Equal(("avif", "webp", "high"), (read.Rules![0].Format, read.Rules[0].ColourFormat, read.Rules[0].ColourStop));
        Equal(("webp", (string?)null, (string?)null), (read.Rules[1].Format, read.Rules[1].ColourFormat, read.Rules[1].ColourStop));
    }
    [Fact] public async Task A_colour_target_like_the_other_is_stored_as_none_and_a_broken_one_is_refused() {
        using var db = _world.Db.NewContext();
        var controller = Controller(db);
        var status = Saved(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("avif", "balanced", false, ColourFormat: "avif", ColourStop: "balanced"), []), default));
        Equal((null, null), (status.Settings.ColourFormat, status.Settings.ColourStop));
        Null(await new SettingsService(_world.Db.ScopeFactory()).GetAsync(SettingKeys.PageConversionColour));
        BadReq(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("webp", "high", false, ColourFormat: "avif"), []), default));
        BadReq(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("webp", "high", false, ColourFormat: "heic", ColourStop: "high"), []), default));
        BadReq(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("webp", "high", false), [new PageConversionController.RuleDto(null, "Bad", null, "convert", "high", Format: "heic")]), default));
        status = Saved(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("webp", "high", false, ColourStop: "lossless"), []), default));
        Equal(((string?)null, "lossless"), (status.Settings.ColourFormat, status.Settings.ColourStop));
    }
    [Fact] public async Task Jpeg_xl_saves_as_a_format_and_is_refused_without_libjxl() {
        using var db = _world.Db.NewContext();
        var controller = Controller(db);
        var available = PageConversionController.JpegXlAvailable;
        try {
            PageConversionController.JpegXlAvailable = () => true;
            var status = Saved(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("jxl", "balanced", false, ColourFormat: "avif", ColourStop: "high"), [new PageConversionController.RuleDto(null, "Jxl", new PageConversionConditions(Formats: ["jxl"]), "skip", null)]), default));
            Equal(("jxl", "balanced"), (status.Settings.Format, status.Settings.Stop));
            Equal("jxl:balanced/avif:high", (await PageConversionOptions.LoadAsync(db, default))!.Name());
            PageConversionController.JpegXlAvailable = () => false;
            static string Code(IActionResult result) => JsonSerializer.SerializeToElement(BadReq(result).Value).GetProperty("code").GetString()!;
            const string key = "error.pageConversion.jpegXlUnavailable";
            Equal(key, Code(await controller.Save(new PageConversionController.SettingsDto("jxl", "high", false), default)));
            Equal(key, Code(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("webp", "high", false, ColourFormat: "jxl", ColourStop: "high"), []), default)));
            Equal(key, Code(await controller.SaveRules(new PageConversionController.RulesDto([new PageConversionController.RuleDto(null, "Jxl", null, "convert", "high", Format: "jxl")]), default)));
            Saved(await controller.SavePlan(new PageConversionController.PlanDto(new PageConversionController.SettingsDto("webp", "high", false, ColourFormat: "jxl", ColourStop: "lossless"), [new PageConversionController.RuleDto(null, "Jxl", null, "skip", null, Format: "jxl")]), default));
        } finally { PageConversionController.JpegXlAvailable = available; }
    }
}

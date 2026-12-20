using System.Collections.Concurrent;
using System.Diagnostics;
using Maki.Core.Images.Upscaling;
namespace Maki.Api.Tests.Upscaling;
public sealed class UpscaleWorkerTests : IDisposable {
    private static readonly TimeSpan Wait = Secs(10);
    private readonly string _configDir = Combine(GetTempPath(), "maki-upscale-worker-" + Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingEnabled, "true").Set(SettingKeys.UpscalingModels, "span-s").Set(SettingKeys.UpscalingThreads, "2");
    private readonly UpscaleQueue _queue = new();
    private readonly RecordingBroadcaster _broadcaster = new();
    private readonly UpscaleCache _cache;
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly UpscaleModelStore _store;
    private readonly string _cbz;
    public UpscaleWorkerTests() { _paths = new AppPaths(_configDir); _cache = new UpscaleCache(_paths, _settings, NullLogger<UpscaleCache>.Instance); _store = UpscaleTestKit.StoreWithSpanS(_paths, _settings, _catalog); _cbz = Combine(_configDir, "library", "c1.cbz"); UpscaleTestKit.WriteCbz(_cbz, pages: 5); }
    public void Dispose() => UpscaleTestKit.TryDelete(_configDir);
    private UpscaleWorker NewWorker(IPageUpscaler upscaler, ArtifactBuildGate? buildGate = null, Maki.Sources.Common.HeadlessBrowserLauncher? browsers = null) => new(_queue, _cache, upscaler, _store, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), _paths, _settings, _broadcaster, NullLogger<UpscaleWorker>.Instance, buildGate, browsers);
    private ReaderService.PageSlice Slice() => new(7, 3, _cbz, new FileInfo(_cbz).Length, ["001.png", "002.png", "003.png", "004.png", "005.png"], 0, 5, 99);
    private UpscaleRequestItem Item(int page) => new(new UpscaleWorkKey(3, Slice().ArchiveVersion, page, "span-s"), new UpscaleTarget(7, page), Slice());
    private static async Task<bool> RunJobAsync(UpscaleWorker worker) { var ran = await worker.RunOnceAsync(default); await worker.Finishing; return ran; }
    private async Task WaitForSentAsync(int count) {
        var deadline = DateTime.UtcNow + Wait;
        while (_broadcaster.Sent.Count < count && DateTime.UtcNow < deadline) { await Task.Delay(10); }
        True(_broadcaster.Sent.Count >= count, $"Only {_broadcaster.Sent.Count} of {count} pushes arrived.");
    }
    [Fact] public async Task A_job_runs_the_model_writes_the_cache_and_tells_every_waiting_reader() {
        using var upscaler = new OnnxPageUpscaler(_catalog, _store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
        _queue.Replace(1, 7, "span-s", [Item(1)]);
        _queue.Replace(2, 7, "span-s", [Item(1)]);
        True(await RunJobAsync(NewWorker(upscaler)));
        var cached = _cache.TryGet(Item(1).Key);
        NotNull(cached);
        EndsWith(JpegXl.IsAvailable ? ".span-s.g8.jxl" : ".span-s.g8.webp", cached);
        Equal([(1, 7, 1, "span-s", "working"), (1, 7, 1, "span-s", "ready"), (2, 7, 1, "span-s", "working"), (2, 7, 1, "span-s", "ready")], _broadcaster.Sent.OrderBy(s => s.UserId));
        Equal(0, _queue.Snapshot().Pending + _queue.Snapshot().Working);
    }
    [Fact] public async Task Working_memory_is_released_once_the_queue_stays_empty_and_not_while_work_keeps_coming() {
        var upscaler = new ReleasingUpscaler();
        var worker = NewWorker(upscaler);
        worker.WorkingMemoryReleaseAfter = Secs(1);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        await worker.StartAsync(default);
        try {
            await WaitForSentAsync(2);
            await Task.Delay(50);
            _queue.Replace(1, 7, "span-s", [Item(1)]);
            await WaitForSentAsync(4);
            Equal([0, 0], upscaler.ReleasesAtCall);
            var deadline = DateTime.UtcNow + Wait;
            while (upscaler.Releases == 0 && DateTime.UtcNow < deadline) { await Task.Delay(20); }
            Equal(1, upscaler.Releases);
            await Task.Delay(1200);
            Equal(1, upscaler.Releases);
        } finally { await worker.StopAsync(default); }
    }
    [Fact] public async Task No_release_is_scheduled_when_the_upscaler_holds_nothing() {
        var upscaler = new ReleasingUpscaler { Holds = false };
        var worker = NewWorker(upscaler);
        worker.WorkingMemoryReleaseAfter = Ms(50);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        await worker.StartAsync(default);
        try { await WaitForSentAsync(2); await Task.Delay(200); }
        finally { await worker.StopAsync(default); }
        True(upscaler.HoldsAsked > 0);
        Equal(0, upscaler.Releases);
        Equal(1, upscaler.TileBufferReleases);
    }
    [Fact] public async Task A_deferred_working_memory_release_rearms_until_the_model_is_idle() {
        var upscaler = new ReleasingUpscaler { DeferFirstRelease = true };
        var worker = NewWorker(upscaler);
        worker.WorkingMemoryReleaseAfter = Ms(50);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        await worker.StartAsync(default);
        try {
            await WaitForSentAsync(2);
            var deadline = DateTime.UtcNow + Wait;
            while (upscaler.Releases < 2 && DateTime.UtcNow < deadline) { await Task.Delay(20); }
            Equal(2, upscaler.Releases);
            await Task.Delay(150);
            Equal(2, upscaler.Releases);
        } finally { await worker.StopAsync(default); }
    }
    [Fact] public async Task The_release_waits_while_the_previous_page_is_still_finishing() {
        var upscaler = new StagedUpscaler { HoldsMemory = true };
        var worker = NewWorker(upscaler);
        worker.WorkingMemoryReleaseAfter = Ms(350);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        await worker.StartAsync(default);
        try {
            upscaler.Release(0);
            await WaitForSentAsync(2);
            _queue.Replace(1, 7, "span-s", [Item(1)]);
            await upscaler.Finishing(1).Task.WaitAsync(Wait);
            await Task.Delay(450);
            Equal(0, upscaler.Releases);
            upscaler.Release(1);
            await WaitForSentAsync(4);
            var deadline = DateTime.UtcNow + Wait;
            while (upscaler.Releases == 0 && DateTime.UtcNow < deadline) { await Task.Delay(20); }
            Equal(1, upscaler.Releases);
        } finally { await worker.StopAsync(default); }
    }
    [Fact] public async Task A_throwing_upscaler_fails_that_page_and_the_loop_keeps_going() {
        var upscaler = new FakeUpscaler();
        upscaler.ThrowFor.Add(1);
        _queue.Replace(1, 7, "span-s", [Item(0), Item(2)]);
        var worker = NewWorker(upscaler);
        await worker.StartAsync(default);
        try { await WaitForSentAsync(4); }
        finally { await worker.StopAsync(default); }
        var sent = _broadcaster.Sent;
        Equal([(1, 7, 0, "span-s", "working"), (1, 7, 0, "span-s", "failed")], sent.Where(s => s.Page == 0));
        Equal([(1, 7, 2, "span-s", "working"), (1, 7, 2, "span-s", "ready")], sent.Where(s => s.Page == 2));
        Equal(UpscaleOutcome.Failed, _queue.RecentOutcome(Item(0).Key));
        NotNull(_cache.TryGet(Item(2).Key));
    }
    [Fact] public async Task With_the_tier_off_nothing_runs_and_pending_work_is_dropped() { _settings.Set(SettingKeys.UpscalingEnabled, "false"); var upscaler = new FakeUpscaler(); _queue.Replace(1, 7, "span-s", [Item(0)]); False(await RunJobAsync(NewWorker(upscaler))); Equal(0, upscaler.Calls); Equal(0, _queue.Snapshot().Pending); }
    [Fact] public async Task A_page_for_a_model_the_admin_unticked_fails_without_running() {
        _settings.Set(SettingKeys.UpscalingModels, "realesrgan-av3");
        var upscaler = new FakeUpscaler();
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        True(await RunJobAsync(NewWorker(upscaler)));
        Equal(0, upscaler.Calls);
        Equal([(1, 7, 0, "span-s", "failed")], _broadcaster.Sent);
        Null(_queue.RecentOutcome(Item(0).Key));
    }
    [Fact] public async Task A_model_deleted_while_its_page_ran_leaves_nothing_in_the_cache() {
        var upscaler = new DeletingUpscaler(_store);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        True(await RunJobAsync(NewWorker(upscaler)));
        Null(_cache.TryGet(Item(0).Key));
        Equal([(1, 7, 0, "span-s", "working"), (1, 7, 0, "span-s", "failed")], _broadcaster.Sent);
        Null(_queue.RecentOutcome(Item(0).Key));
    }
    [Fact] public async Task A_model_deleted_while_its_page_finishes_leaves_nothing_in_the_cache() {
        var upscaler = new StagedUpscaler();
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        var worker = NewWorker(upscaler);
        True(await worker.RunOnceAsync(default));
        await upscaler.Finishing(0).Task.WaitAsync(Wait);
        await _store.DeleteAsync(UpscaleModelId.SpanS);
        upscaler.Release(0);
        await worker.Finishing.WaitAsync(Wait);
        Null(_cache.TryGet(Item(0).Key));
        Equal([(1, 7, 0, "span-s", "working"), (1, 7, 0, "span-s", "failed")], _broadcaster.Sent);
        Null(_queue.RecentOutcome(Item(0).Key));
    }
    [Fact] public async Task A_page_that_could_not_be_cached_is_not_remembered_as_failed() {
        Directory.CreateDirectory(_cache.Root);
        await File.WriteAllBytesAsync(Combine(_cache.Root, "3"), [1]);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        True(await RunJobAsync(NewWorker(new FakeUpscaler())));
        Equal([(1, 7, 0, "span-s", "working"), (1, 7, 0, "span-s", "failed")], _broadcaster.Sent);
        Null(_queue.RecentOutcome(Item(0).Key));
    }
    [Fact] public async Task A_page_abandoned_mid_run_stops_and_is_not_remembered_or_cached() {
        var upscaler = new BlockingUpscaler();
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        var worker = NewWorker(upscaler);
        var run = worker.RunOnceAsync(default);
        await upscaler.Started.Task.WaitAsync(Wait);
        _queue.Replace(1, 8, "span-s", []);
        True(await run.WaitAsync(Wait));
        await worker.Finishing.WaitAsync(Wait);
        Null(_cache.TryGet(Item(0).Key));
        Null(_queue.RecentOutcome(Item(0).Key));
        Equal([(1, 7, 0, "span-s", "working")], _broadcaster.Sent);
    }
    [Fact] public async Task Background_prepare_ahead_yields_to_an_artifact_build_while_a_reader_still_runs() {
        var gate = new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance);
        var upscaler = new FakeUpscaler();
        var worker = NewWorker(upscaler, buildGate: gate);
        _queue.SetBackground([(Item(0).Key, Slice())]);
        using (await gate.EnterAsync("test build", default)) { True(worker.ShouldYieldBackground()); False(await RunJobAsync(worker)); Equal(0, upscaler.Calls); _queue.Replace(1, 7, "span-s", [Item(1)]); True(await RunJobAsync(worker)); Equal(1, upscaler.Calls); NotNull(_cache.TryGet(Item(1).Key)); }
        False(worker.ShouldYieldBackground());
        True(await RunJobAsync(worker));
        Equal(2, upscaler.Calls);
        NotNull(_cache.TryGet(Item(0).Key));
    }
    [Fact] public async Task Background_prepare_ahead_resumes_promptly_when_build_gate_clears_during_the_loop() {
        var gate = new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance);
        var upscaler = new FakeUpscaler();
        var worker = NewWorker(upscaler, buildGate: gate);
        worker.BackgroundYieldWait = Ms(30);
        _queue.SetBackground([(Item(0).Key, Slice())]);
        var lease = await gate.EnterAsync("test build", default);
        await worker.StartAsync(default);
        try {
            await Task.Delay(100);
            Equal(0, upscaler.Calls);
            lease.Dispose();
            var deadline = DateTime.UtcNow + Wait;
            while (_cache.TryGet(Item(0).Key) is null && DateTime.UtcNow < deadline) { await Task.Delay(15); }
            NotNull(_cache.TryGet(Item(0).Key));
        } finally { lease.Dispose(); await worker.StopAsync(default); }
    }
    [Fact] public async Task A_page_abandoned_during_its_tiles_does_not_wait_for_the_previous_page_to_finish() {
        var upscaler = new StagedUpscaler { BlockStartOf = 1 };
        _queue.Replace(2, 7, "span-s", [Item(0)]);
        var worker = NewWorker(upscaler);
        True(await worker.RunOnceAsync(default));
        await upscaler.Finishing(0).Task.WaitAsync(Wait);
        _queue.Replace(1, 7, "span-s", [Item(1)]);
        var run = worker.RunOnceAsync(default);
        await upscaler.Started(1).Task.WaitAsync(Wait);
        _queue.Replace(1, 8, "span-s", []);
        True(await run.WaitAsync(Wait));
        False(worker.Finishing.IsCompleted);
        Null(_queue.RecentOutcome(Item(1).Key));
        upscaler.Release(0);
        await worker.Finishing.WaitAsync(Wait);
        NotNull(_cache.TryGet(Item(0).Key));
        Null(_cache.TryGet(Item(1).Key));
        Equal(0, _queue.Snapshot().Pending + _queue.Snapshot().Working);
    }
    [Fact] public async Task A_page_already_in_the_cache_is_answered_ready_without_running() {
        await _cache.WriteAsync(Item(1).Key, [1, 2, 3], "webp", default);
        var upscaler = new FakeUpscaler();
        _queue.Replace(1, 7, "span-s", [Item(1)]);
        True(await RunJobAsync(NewWorker(upscaler)));
        Equal(0, upscaler.Calls);
        Equal([(1, 7, 1, "span-s", "ready")], _broadcaster.Sent);
        Equal(0, _queue.Snapshot().Pending + _queue.Snapshot().Working);
    }
    [Fact] public async Task The_next_page_runs_its_tiles_while_the_previous_one_finishes_and_only_one_finishes_at_a_time() {
        var upscaler = new StagedUpscaler();
        var readyWithoutCache = new ConcurrentBag<int>();
        _broadcaster.OnSent = s => {
            if (s.State == "ready" && _cache.TryGet(Item(s.Page).Key) is null) { readyWithoutCache.Add(s.Page); }
        };
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1), Item(2)]);
        var worker = NewWorker(upscaler);
        await worker.StartAsync(default);
        try {
            await upscaler.Finishing(0).Task.WaitAsync(Wait);
            await upscaler.Started(1).Task.WaitAsync(Wait);
            await Task.Delay(200);
            False(upscaler.Finishing(1).Task.IsCompleted);
            False(upscaler.Started(2).Task.IsCompleted);
            Null(_cache.TryGet(Item(0).Key));
            upscaler.Release(0);
            await upscaler.Finishing(1).Task.WaitAsync(Wait);
            await upscaler.Started(2).Task.WaitAsync(Wait);
            NotNull(_cache.TryGet(Item(0).Key));
            await Task.Delay(100);
            False(upscaler.Finishing(2).Task.IsCompleted);
            upscaler.Release(1);
            upscaler.Release(2);
            await WaitForSentAsync(6);
        } finally { await worker.StopAsync(default); }
        Equal([(1, 7, 0, "span-s", "working"), (1, 7, 1, "span-s", "working"), (1, 7, 0, "span-s", "ready"), (1, 7, 2, "span-s", "working"), (1, 7, 1, "span-s", "ready"), (1, 7, 2, "span-s", "ready")], _broadcaster.Sent);
        Empty(readyWithoutCache);
        Equal(1, upscaler.MaxFinishing);
        Equal(0, _queue.Snapshot().Pending + _queue.Snapshot().Working);
    }
    [Fact] public async Task A_burst_of_pages_finishes_one_at_a_time_in_order() {
        var upscaler = new StagedUpscaler { FinishDelay = Ms(30) };
        for (var i = 0; i < 5; i++) { upscaler.Release(i); }
        _queue.Replace(1, 7, "span-s", Enumerable.Range(0, 5).Select(Item).ToList());
        var worker = NewWorker(upscaler);
        await worker.StartAsync(default);
        try { await WaitForSentAsync(10); }
        finally { await worker.StopAsync(default); }
        Equal(1, upscaler.MaxFinishing);
        Equal([0, 1, 2, 3, 4], _broadcaster.Sent.Where(s => s.State == "ready").Select(s => s.Page));
        All(Enumerable.Range(0, 5), p => NotNull(_cache.TryGet(Item(p).Key)));
    }
    [Fact] public async Task A_prepare_ahead_page_runs_narrow_until_a_reader_waits_on_it_and_a_reader_page_never_does() {
        var upscaler = new StagedUpscaler();
        upscaler.Release(1);
        _queue.SetBackground([(Item(0).Key, Item(0).Slice)]);
        var worker = NewWorker(upscaler);
        True(await worker.RunOnceAsync(default));
        var background = upscaler.Runs.Single();
        True(background.NarrowNow);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        False(background.NarrowNow);
        upscaler.Release(0);
        await worker.Finishing.WaitAsync(Wait);
        _queue.Replace(1, 7, "span-s", [Item(1)]);
        True(await RunJobAsync(worker));
        False(upscaler.Runs[1].Narrow);
    }
    [Fact] public async Task A_page_abandoned_while_it_finishes_is_still_cached() {
        var upscaler = new StagedUpscaler();
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        var worker = NewWorker(upscaler);
        True(await worker.RunOnceAsync(default));
        await upscaler.Finishing(0).Task.WaitAsync(Wait);
        _queue.Replace(1, 8, "span-s", []);
        upscaler.Release(0);
        await worker.Finishing.WaitAsync(Wait);
        NotNull(_cache.TryGet(Item(0).Key));
        Null(_queue.RecentOutcome(Item(0).Key));
        Equal([(1, 7, 0, "span-s", "working")], _broadcaster.Sent);
        Equal(0, _queue.Snapshot().Working);
    }
    [Fact] public async Task A_page_asked_for_again_while_its_abandoned_run_finishes_is_served_from_the_cache() {
        var upscaler = new StagedUpscaler();
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        var worker = NewWorker(upscaler);
        True(await worker.RunOnceAsync(default));
        await upscaler.Finishing(0).Task.WaitAsync(Wait);
        _queue.Replace(1, 8, "span-s", []);
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        var again = worker.RunOnceAsync(default);
        await Task.Delay(100);
        False(again.IsCompleted);
        upscaler.Release(0);
        True(await again.WaitAsync(Wait));
        await worker.Finishing.WaitAsync(Wait);
        Equal(1, upscaler.Calls);
        Equal([(1, 7, 0, "span-s", "working"), (1, 7, 0, "span-s", "ready")], _broadcaster.Sent);
        Equal(0, _queue.Snapshot().Pending + _queue.Snapshot().Working);
    }
    [Fact] public async Task A_failure_while_finishing_fails_that_page_and_the_next_one_still_runs() {
        var upscaler = new StagedUpscaler { ThrowWhileFinishing = 0 };
        upscaler.Release(0);
        upscaler.Release(1);
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1)]);
        var worker = NewWorker(upscaler);
        await worker.StartAsync(default);
        try { await WaitForSentAsync(4); }
        finally { await worker.StopAsync(default); }
        var sent = _broadcaster.Sent;
        Equal([(1, 7, 0, "span-s", "working"), (1, 7, 0, "span-s", "failed")], sent.Where(s => s.Page == 0));
        Equal([(1, 7, 1, "span-s", "working"), (1, 7, 1, "span-s", "ready")], sent.Where(s => s.Page == 1));
        Equal(UpscaleOutcome.Failed, _queue.RecentOutcome(Item(0).Key));
        Null(_cache.TryGet(Item(0).Key));
        NotNull(_cache.TryGet(Item(1).Key));
    }
    [Fact] public async Task Stopping_while_a_page_finishes_ends_it_without_caching() {
        var upscaler = new StagedUpscaler();
        _queue.Replace(1, 7, "span-s", [Item(0)]);
        var worker = NewWorker(upscaler);
        await worker.StartAsync(default);
        await upscaler.Finishing(0).Task.WaitAsync(Wait);
        await worker.StopAsync(default).WaitAsync(Wait);
        True(worker.Finishing.IsCompleted);
        Null(_cache.TryGet(Item(0).Key));
        Equal(0, _queue.Snapshot().Pending + _queue.Snapshot().Working);
        Equal([(1, 7, 0, "span-s", "working")], _broadcaster.Sent);
    }
    [Fact] public async Task On_the_gpu_the_next_page_is_decoded_ahead_and_used_when_it_comes_next() {
        var upscaler = new EngineUpscaler { Gpu = true };
        var worker = NewWorker(upscaler);
        var used = new List<UpscaleWorkKey>();
        worker.PrefetchUsed = used.Add;
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1)]);
        True(await RunJobAsync(worker));
        await upscaler.Decodes.Task.WaitAsync(Wait);
        Equal(Item(1).Key, worker.PrefetchedKey);
        True(await RunJobAsync(worker));
        Equal([Item(1).Key], used);
        Null(upscaler.Runs[0].Decoded);
        Equal(EngineUpscaler.Marker(upscaler.Pages[1]), upscaler.Runs[1].Decoded?.SkipReason);
        Single(upscaler.Decoded);
        Null(worker.PrefetchedKey);
        Equal(2, _broadcaster.Sent.Count(s => s.State == "ready"));
    }
    [Fact] public async Task A_page_decoded_ahead_is_dropped_when_the_queue_hands_out_another() {
        var upscaler = new EngineUpscaler { Gpu = true };
        var worker = NewWorker(upscaler);
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1), Item(2)]);
        True(await RunJobAsync(worker));
        await upscaler.Decodes.Task.WaitAsync(Wait);
        Equal(Item(1).Key, worker.PrefetchedKey);
        _queue.Replace(1, 7, "span-s", [Item(2), Item(1)]);
        True(await RunJobAsync(worker));
        Null(upscaler.Runs[1].Decoded);
        DoesNotContain(EngineUpscaler.Marker(upscaler.Pages[1]), upscaler.Decoded);
    }
    [Fact] public async Task On_the_cpu_the_next_page_is_prefetched_as_raw_bytes_without_decoding() {
        var upscaler = new EngineUpscaler { Gpu = false };
        var worker = NewWorker(upscaler);
        var used = new List<UpscaleWorkKey>();
        worker.PrefetchUsed = used.Add;
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1)]);
        True(await RunJobAsync(worker));
        Null(worker.PrefetchedKey);
        Equal(Item(1).Key, worker.PrefetchedRawKey);
        await worker.PrefetchWork.WaitAsync(Wait);
        True(await RunJobAsync(worker));
        Equal([Item(1).Key], used);
        Equal(0, upscaler.DecodeCalls);
        Null(upscaler.Runs[1].Decoded);
        Null(worker.PrefetchedRawKey);
        Equal(2, _broadcaster.Sent.Count(s => s.State == "ready"));
    }
    [Fact] public async Task On_the_cpu_oversized_raw_pages_are_not_held_in_prefetch() {
        var cbz = Combine(_configDir, "library", "oversized-raw.cbz");
        Directory.CreateDirectory(GetDirectoryName(cbz)!);
        var oversized = new byte[UpscaleWorker.PrefetchMaxRawBytes + 1024];
        using (var zip = ZipFile.Open(cbz, ZipArchiveMode.Create)) {
            using (var e0 = zip.CreateEntry("001.png").Open()) { e0.Write(new Raster(16, 16, new Rgba(10, 20, 30), bands: 3).EncodePng()); }
            using (var e1 = zip.CreateEntry("002.bin", CompressionLevel.NoCompression).Open()) { e1.Write(oversized); }
        }
        var slice = new ReaderService.PageSlice(7, 4, cbz, new FileInfo(cbz).Length, ["001.png", "002.bin"], 0, 2, 100);
        UpscaleRequestItem Big(int page) => new(new UpscaleWorkKey(4, slice.ArchiveVersion, page, "span-s"), new UpscaleTarget(7, page), slice);
        var upscaler = new EngineUpscaler { Gpu = false };
        var worker = NewWorker(upscaler);
        var used = new List<UpscaleWorkKey>();
        worker.PrefetchUsed = used.Add;
        _queue.Replace(1, 7, "span-s", [Big(0), Big(1)]);
        True(await RunJobAsync(worker));
        await worker.PrefetchWork.WaitAsync(Wait);
        True(await RunJobAsync(worker));
        Empty(used);
        Equal(0, upscaler.DecodeCalls);
        Equal(2, _broadcaster.Sent.Count(s => s.State == "ready"));
    }
    [Fact] public async Task Bounded_raw_prefetch_aborts_non_seekable_oversized_stream_without_inflating_past_cap() {
        using var stream = new CountingNonSeekableStream(UpscaleWorker.PrefetchMaxRawBytes * 4);
        Null(await UpscaleWorker.ReadBoundedStreamAsync(stream, UpscaleWorker.PrefetchMaxRawBytes, default));
        True(stream.BytesRead <= UpscaleWorker.PrefetchMaxRawBytes + 16384, $"Expected early abort near cap, read {stream.BytesRead} bytes.");
    }
    [Fact] public async Task On_the_cpu_uncached_pdf_pages_are_not_rendered_during_raw_prefetch() {
        var pdf = Combine(_configDir, "library", "book.pdf");
        Directory.CreateDirectory(GetDirectoryName(pdf)!);
        File.WriteAllBytes(pdf, [0x25, 0x50, 0x44, 0x46]);
        var slice = new ReaderService.PageSlice(7, 5, pdf, 4, ["0", "1"], 0, 2, 101);
        var item0 = Item(0);
        var item1 = new UpscaleRequestItem(new UpscaleWorkKey(5, slice.ArchiveVersion, 1, "span-s"), new UpscaleTarget(7, 1), slice);
        var upscaler = new EngineUpscaler { Gpu = false };
        var worker = NewWorker(upscaler);
        _queue.Replace(1, 7, "span-s", [item0, item1]);
        True(await RunJobAsync(worker));
        await worker.PrefetchWork.WaitAsync(Wait);
        False(Directory.Exists(Combine(_paths.ReaderCacheDir, slice.ChapterFileId.ToString())));
    }
    private sealed class CountingNonSeekableStream(long totalBytes) : Stream {
        private long _position;
        public long BytesRead => _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) { var remaining = totalBytes - _position; if (remaining <= 0) return 0; var toRead = (int)Math.Min(count, remaining); Array.Clear(buffer, offset, toRead); _position += toRead; return toRead; }
    }
    [Fact] public async Task A_next_page_over_six_megapixels_is_not_decoded_ahead_even_behind_a_small_one() {
        var cbz = Combine(_configDir, "library", "tall.cbz");
        Directory.CreateDirectory(GetDirectoryName(cbz)!);
        using (var zip = ZipFile.Open(cbz, ZipArchiveMode.Create)) {
            foreach (var (name, width, height) in new[] { ("001.png", 48, 64), ("002.png", 1000, 6001) }) { using var entry = zip.CreateEntry(name).Open(); entry.Write(new Raster(width, height, new Rgba(200, 90, 40), bands: 3).EncodePng()); }
        }
        var slice = new ReaderService.PageSlice(7, 3, cbz, new FileInfo(cbz).Length, ["001.png", "002.png"], 0, 2, 99);
        UpscaleRequestItem Tall(int page) => new(new UpscaleWorkKey(3, slice.ArchiveVersion, page, "span-s"), new UpscaleTarget(7, page), slice);
        var upscaler = new EngineUpscaler { Gpu = true, SourcePixels = 48 * 64 };
        var worker = NewWorker(upscaler);
        _queue.Replace(1, 7, "span-s", [Tall(0), Tall(1)]);
        True(await RunJobAsync(worker));
        Equal(Tall(1).Key, worker.PrefetchedKey);
        await worker.PrefetchWork.WaitAsync(Wait);
        True(await RunJobAsync(worker));
        Equal(0, upscaler.DecodeCalls);
        Null(upscaler.Runs[1].Decoded);
        Equal(2, _broadcaster.Sent.Count(s => s.State == "ready"));
    }
    [Fact] public async Task A_page_decoded_ahead_is_dropped_when_the_queue_drains() {
        var upscaler = new EngineUpscaler { Gpu = true };
        var worker = NewWorker(upscaler);
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1)]);
        True(await RunJobAsync(worker));
        await worker.PrefetchWork.WaitAsync(Wait);
        Equal(Item(1).Key, worker.PrefetchedKey);
        _queue.Cancel(1, null);
        False(await worker.RunOnceAsync(default));
        Null(worker.PrefetchedKey);
    }
    [Fact] public async Task A_page_decoded_ahead_is_dropped_while_prepare_ahead_yields() {
        var upscaler = new EngineUpscaler { Gpu = true };
        var gate = new ArtifactBuildGate(NullLogger<ArtifactBuildGate>.Instance);
        var worker = NewWorker(upscaler, buildGate: gate);
        _queue.SetBackground([(Item(0).Key, Slice()), (Item(1).Key, Slice())]);
        True(await RunJobAsync(worker));
        await worker.PrefetchWork.WaitAsync(Wait);
        Equal(Item(1).Key, worker.PrefetchedKey);
        using (await gate.EnterAsync("test build", default)) { False(await worker.RunOnceAsync(default)); }
        Null(worker.PrefetchedKey);
    }
    [Fact] public async Task A_reorder_while_a_decode_runs_starts_no_second_decode_and_never_hands_over_another_page() {
        var upscaler = new EngineUpscaler { Gpu = true, DecodeGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var worker = NewWorker(upscaler);
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1), Item(2), Item(3)]);
        True(await RunJobAsync(worker));
        await upscaler.Decodes.Task.WaitAsync(Wait);
        Equal(Item(1).Key, worker.PrefetchedKey);
        _queue.Replace(1, 7, "span-s", [Item(2), Item(1), Item(3)]);
        True(await RunJobAsync(worker));
        Null(worker.PrefetchedKey);
        Equal(1, upscaler.DecodeCalls);
        upscaler.DecodeGate.SetResult();
        await worker.PrefetchSettled.WaitAsync(Wait);
        Equal(0, upscaler.DecodesRunning);
        True(await RunJobAsync(worker));
        await worker.PrefetchWork.WaitAsync(Wait);
        Equal(Item(3).Key, worker.PrefetchedKey);
        True(await RunJobAsync(worker));
        Equal(1, upscaler.MostDecodesAtOnce);
        Equal([null, null, null], upscaler.Runs.Take(3).Select(r => r.Decoded));
        Equal(EngineUpscaler.Marker(upscaler.Pages[3]), upscaler.Runs[3].Decoded?.SkipReason);
        Equal(4, _broadcaster.Sent.Count(s => s.State == "ready"));
    }
    [Fact] public async Task Turning_the_tier_off_cancels_the_decode_ahead() {
        var upscaler = new EngineUpscaler { Gpu = true, HoldDecode = true };
        var worker = NewWorker(upscaler);
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1)]);
        True(await RunJobAsync(worker));
        await upscaler.Decodes.Task.WaitAsync(Wait);
        _settings.Set(SettingKeys.UpscalingEnabled, "false");
        False(await worker.RunOnceAsync(default));
        await upscaler.DecodeCancelled.Task.WaitAsync(Wait);
        Null(worker.PrefetchedKey);
    }
    [Fact] public async Task Shutdown_cancels_the_decode_ahead() {
        var upscaler = new EngineUpscaler { Gpu = true, HoldDecode = true, HoldStart = 0 };
        var worker = NewWorker(upscaler);
        _queue.Replace(1, 7, "span-s", [Item(0), Item(1)]);
        await worker.StartAsync(default);
        await upscaler.Decodes.Task.WaitAsync(Wait);
        Equal(Item(1).Key, worker.PrefetchedKey);
        await worker.StopAsync(default).WaitAsync(Wait);
        await upscaler.DecodeCancelled.Task.WaitAsync(Wait);
    }
    private sealed class EngineUpscaler : IPageUpscaler {
        public bool Gpu { get; init; }
        public long SourcePixels { get; init; } = 1_000_000;
        public bool HoldDecode { get; init; }
        public int? HoldStart { get; init; }
        public List<UpscaleRun> Runs { get; } = [];
        public List<byte[]> Pages { get; } = [];
        public ConcurrentBag<string> Decoded { get; } = [];
        public TaskCompletionSource Decodes { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DecodeCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static string Marker(byte[] page) => "page:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(page));
        public Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) => throw new NotSupportedException();
        public TaskCompletionSource? DecodeGate { get; init; }
        private int _decodesRunning;
        private int _decodeCalls;
        private int _mostDecodes;
        public int DecodesRunning => Volatile.Read(ref _decodesRunning);
        public int DecodeCalls => Volatile.Read(ref _decodeCalls);
        public int MostDecodesAtOnce => Volatile.Read(ref _mostDecodes);
        public async Task<DecodedPage?> DecodeAsync(byte[] page, CancellationToken ct) {
            Interlocked.Increment(ref _decodeCalls);
            var now = Interlocked.Increment(ref _decodesRunning);
            lock (Decoded) { _mostDecodes = Math.Max(_mostDecodes, now); }
            try {
                Decodes.TrySetResult();
                if (DecodeGate is { } gate) { await gate.Task; }
                if (HoldDecode) {
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { DecodeCancelled.TrySetResult(); throw; }
                }
                Decoded.Add(Marker(page));
                return new DecodedPage(null, Marker(page));
            } finally { Interlocked.Decrement(ref _decodesRunning); }
        }
        public async Task<PendingUpscale> StartAsync(byte[] page, string modelId, UpscaleRun run, CancellationToken ct) {
            int call;
            lock (Runs) { call = Runs.Count; Runs.Add(run); Pages.Add(page); }
            if (run.Decoded is { } decoded && decoded.SkipReason != Marker(page)) { throw new InvalidOperationException("Handed the pixels of another page."); }
            run.Started?.Invoke(new UpscaleStarted(Gpu ? "OpenVinoGpu" : "OnnxCpu", Gpu, SourcePixels));
            if (call == HoldStart) { await Task.Delay(Timeout.Infinite, ct); }
            return PendingUpscale.Done(UpscaleResult.Ready(new UpscaledImage([1, 2, 3, (byte)call], "webp", 2, 2, 1)));
        }
    }
    private sealed class BlockingUpscaler : IPageUpscaler {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) { Started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); throw new UnreachableException(); }
    }
    private sealed class DeletingUpscaler(UpscaleModelStore store) : IPageUpscaler {
        public async Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) { await store.DeleteAsync(UpscaleModelId.SpanS); return UpscaleResult.Ready(new UpscaledImage([1, 2, 3, 4], "webp", 2, 2, 1)); }
    }
    private sealed class StagedUpscaler : IPageUpscaler, IReleasesWorkingMemory {
        private int _releases;
        public bool HoldsMemory { get; init; }
        public int Releases => Volatile.Read(ref _releases);
        public bool HoldsWorkingMemory => HoldsMemory;
        public bool ReleaseWorkingMemory() { Interlocked.Increment(ref _releases); return true; }
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _finishing = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _released = new();
        private int _inFinish;
        private int _maxFinishing;
        public int Calls;
        public int? ThrowWhileFinishing { get; init; }
        public TimeSpan FinishDelay { get; init; }
        public int MaxFinishing => Volatile.Read(ref _maxFinishing);
        public TaskCompletionSource Started(int call) => Signal(_started, call);
        public TaskCompletionSource Finishing(int call) => Signal(_finishing, call);
        public void Release(int call) => Signal(_released, call).TrySetResult();
        private static TaskCompletionSource Signal(ConcurrentDictionary<int, TaskCompletionSource> signals, int call) => signals.GetOrAdd(call, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        public Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) => throw new NotSupportedException();
        public List<UpscaleRun> Runs { get; } = [];
        public int? BlockStartOf { get; init; }
        public async Task<PendingUpscale> StartAsync(byte[] page, string modelId, UpscaleRun run, CancellationToken ct) {
            var call = Interlocked.Increment(ref Calls) - 1;
            lock (Runs) { Runs.Add(run); }
            Started(call).TrySetResult();
            if (BlockStartOf == call) { await Task.Delay(Timeout.Infinite, ct); }
            return new PendingUpscale(async finish => { var now = Interlocked.Increment(ref _inFinish); InterlockedMax(ref _maxFinishing, now); try { Finishing(call).TrySetResult(); await Signal(_released, call).Task.WaitAsync(finish); await Task.Delay(FinishDelay, finish); if (ThrowWhileFinishing == call) { throw new InvalidOperationException("boom"); }
                    return UpscaleResult.Ready(new UpscaledImage([1, 2, 3, (byte)call], "webp", 2, 2, 1));
                } finally { Interlocked.Decrement(ref _inFinish); }
            });
        }
        private static void InterlockedMax(ref int target, int value) {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) {
            }
        }
    }
    private sealed class ReleasingUpscaler : IPageUpscaler, IReleasesWorkingMemory {
        private readonly Lock _gate = new();
        private readonly List<int> _atCall = [];
        private int _releases;
        private int _tileBufferReleases;
        private int _holdsAsked;
        public int Releases => Volatile.Read(ref _releases);
        public int TileBufferReleases => Volatile.Read(ref _tileBufferReleases);
        public bool Holds { get; init; } = true;
        public bool DeferFirstRelease { get; init; }
        public int HoldsAsked => Volatile.Read(ref _holdsAsked);
        public bool HoldsWorkingMemory {
            get { Interlocked.Increment(ref _holdsAsked); return Holds; }
        }
        public IReadOnlyList<int> ReleasesAtCall {
            get {
                lock (_gate) { return [.. _atCall]; }
            }
        }
        public Task<UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) {
            lock (_gate) { _atCall.Add(Releases); }
            return FromResult(UpscaleResult.Ready(new UpscaledImage([1, 2, 3, 4], "webp", 2, 2, 1)));
        }
        public bool ReleaseWorkingMemory() { var count = Interlocked.Increment(ref _releases); return !(DeferFirstRelease && count == 1); }
        public bool ReleaseTileBuffers() { Interlocked.Increment(ref _tileBufferReleases); return true; }
    }
}

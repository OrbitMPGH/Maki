using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
namespace Maki.Api.Tests.Upscaling;
public sealed class UpscaleEngineStateTests : IDisposable {
    private const string Key = "ovcpu|maki-2x|s4|pin";
    private readonly string _dir = Combine(GetTempPath(), "maki-engine-state-" + Guid.NewGuid().ToString("N"));
    private readonly OpenVinoTests.ListLogger<UpscaleEngineState> _log = new();
    private string _openVino = "libopenvino_c.so.2641#abc";
    private string _cpu = "Test CPU | 0-7 | max";
    private string FilePath => Combine(_dir, UpscaleEngineState.FileName);
    public void Dispose() => UpscaleTestKit.TryDelete(_dir);
    private UpscaleEngineState New() => new(FilePath, () => _openVino, () => _cpu, _log);
    private static UpscaleCalibrationEntry Calibration() => new(4, "abc123", "ovcpu|s4|pin", new Dictionary<string, double> { ["ort"] = 100, ["ovcpu|s4|pin"] = 140 }, DateTimeOffset.UtcNow);
    [Fact] public void Probes_and_calibrations_survive_a_restart() {
        var state = New();
        state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow), "2026.4.1-22982");
        state.SetProbe("ovcpu|maki-2x|s4|nopin", new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.Crashed, "exit code 134"));
        state.SetCalibration(UpscaleModelId.Maki2x, Calibration());
        var again = New();
        True(again.Probe(Key)!.Ok);
        Equal((false, UpscaleProbe.Crashed), (again.Probe("ovcpu|maki-2x|s4|nopin")!.Ok, again.Probe("ovcpu|maki-2x|s4|nopin")!.Reason));
        var calibration = again.Calibration(UpscaleModelId.Maki2x)!;
        Equal((4, "abc123", "ovcpu|s4|pin", 140d), (calibration.Threads, calibration.Model, calibration.Winner, calibration.TilesPerSecond["ovcpu|s4|pin"]));
        Null(again.Calibration(UpscaleModelId.SpanS));
        Equal("2026.4.1-22982", again.OpenVinoBuild);
        False(File.Exists(FilePath + ".tmp"));
        Empty(_log.Entries);
    }
    [Fact] public void Gpu_entries_survive_a_restart_and_are_dropped_when_the_runtime_changes() {
        var state = New();
        var devices = new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, "0000:03:00.0:d", [new("GPU.0", "Intel(R) Arc(TM) A310", "discrete")]);
        state.SetGpuDevices("intel:26.44", devices);
        state.SetGpuProbe("intel:26.44", "ovgpu|Intel(R) Arc(TM) A310|maki-2x", new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "m"));
        state.SetGpuShape("intel:26.44", "Intel(R) Arc(TM) A310|maki-2x|240x264", new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "m"));
        state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow));
        var again = New().Gpu("intel:26.44");
        Equal(("GPU.0", 1, 1), (again.Devices!.Devices[0].Id, again.Probes.Count, again.Shapes.Count));
        Contains("\"gpuRuntime\": \"intel:26.44\"", File.ReadAllText(FilePath), Ordinal);
        var newer = New();
        var view = newer.Gpu("intel:26.48");
        Equal((null, 0, 0), ((UpscaleGpuDevicesEntry?)view.Devices, view.Probes.Count, view.Shapes.Count));
        True(newer.Probe(Key)!.Ok);
        Contains(_log.Entries, e => e.Message.Contains("GPU runtime changed", Ordinal));
    }
    [Fact] public void Gpu_crashes_count_within_their_window_per_device_and_once_per_worker() {
        var state = New();
        var now = DateTimeOffset.UtcNow;
        var day = Hours(24);
        Equal(1, state.AddGpuCrash("r", "0000:03:00.0", "w1", now.AddHours(-30), day));
        Equal(1, state.AddGpuCrash("r", "0000:03:00.0", "w2", now, day));
        Equal(1, state.AddGpuCrash("r", "0000:03:00.0", "w2", now.AddMinutes(1), day));
        Equal(1, state.AddGpuCrash("r", "0000:04:00.0", "w3", now, day));
        Equal(2, state.AddGpuCrash("r", "0000:03:00.0", "w4", now.AddHours(1), day));
        state.SetGpuUnusable("r", "0000:03:00.0", new UpscaleGpuUnusable(UpscaleGpu.Crashed, now));
        var again = New().Gpu("r");
        Equal(UpscaleGpu.Crashed, again.Unusable["0000:03:00.0"].Reason);
        Equal((2, 1), (again.Crashes["0000:03:00.0"].Count, again.Crashes["0000:04:00.0"].Count));
    }
    [Fact] public void A_result_for_a_runtime_no_longer_in_use_is_dropped_and_resets_nothing() {
        var state = New();
        var entry = new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "m");
        state.SetGpuProbe("intel:new", "ovgpu|0000:03:00.0|maki-2x", entry);
        False(state.SetGpuProbe("intel:old", "ovgpu|0000:03:00.0|maki-2x", entry with { Ok = false }));
        Null(state.AddGpuCrash("intel:old", "0000:03:00.0", "w", DateTimeOffset.UtcNow, Hours(24)));
        Empty(state.GpuIfCurrent("intel:old").Probes);
        var view = state.Gpu("intel:new");
        True(view.Probes["ovgpu|0000:03:00.0|maki-2x"].Ok);
        Empty(view.Crashes);
    }
    [Fact] public void Nothing_is_read_or_written_until_first_use() { _ = New(); False(Directory.Exists(_dir)); }
    [Theory] [InlineData("version")]
    [InlineData("openVino")]
    [InlineData("cpu")]
    public void Another_schema_openvino_or_cpu_discards_the_file(string changed) {
        New().SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow));
        switch (changed) { case "version": var json = JsonNode.Parse(File.ReadAllText(FilePath))!; json["version"] = UpscaleEngineState.SchemaVersion + 1; File.WriteAllText(FilePath, json.ToJsonString()); break; case "openVino": _openVino = "libopenvino_c.so.2650#def"; break; default: _cpu = "Test CPU | 0,2,4,6 | max"; break; }
        var state = New();
        Null(state.Probe(Key));
        var line = Single(_log.Entries);
        Equal(LogLevel.Information, line.Level);
        Contains("reset", line.Message, Ordinal);
    }
    [Fact] public void A_cpuset_change_while_running_discards_what_was_learned() { var state = New(); state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow)); _cpu = "Test CPU | 0-3 | 2"; Null(state.Probe(Key)); Contains("0-3 | 2", File.ReadAllText(FilePath), Ordinal); }
    [Fact] public void A_loading_entry_left_by_another_process_marks_that_configuration_crashed() {
        New().SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow));
        var json = JsonNode.Parse(File.ReadAllText(FilePath))!;
        json["loading"] = new JsonArray(new JsonObject { ["key"] = Key, ["pid"] = 999999, ["process"] = "dead", ["at"] = "2026-11-30T10:00:00+00:00", });
        File.WriteAllText(FilePath, json.ToJsonString());
        var state = New();
        var probe = state.Probe(Key)!;
        Equal((false, UpscaleEngineState.CrashedServer), (probe.Ok, probe.Reason));
        var line = Single(_log.Entries);
        Equal(LogLevel.Information, line.Level);
        Contains("999999", line.Message, Ordinal);
        Empty(JsonNode.Parse(File.ReadAllText(FilePath))!["loading"]!.AsArray());
    }
    [Fact] public void This_process_clears_its_own_loading_entry_and_never_trips_on_it() {
        var state = New();
        state.BeginLoading(Key);
        state.BeginLoading(Key);
        Single(JsonNode.Parse(File.ReadAllText(FilePath))!["loading"]!.AsArray());
        Null(state.Probe(Key));
        state.EndLoading(Key);
        Empty(JsonNode.Parse(File.ReadAllText(FilePath))!["loading"]!.AsArray());
        Null(New().Probe(Key));
        Empty(_log.Entries);
    }
    [Fact] public void A_restart_after_a_clean_shutdown_does_not_read_its_entry_as_a_crash() {
        var state = New();
        state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow));
        True(state.BeginLoading(Key));
        Single(JsonNode.Parse(File.ReadAllText(FilePath))!["loading"]!.AsArray());
        state.Dispose();
        Empty(JsonNode.Parse(File.ReadAllText(FilePath))!["loading"]!.AsArray());
        True(New().Probe(Key)!.Ok);
        Empty(_log.Entries);
    }
    [Fact] public void Disposing_a_state_that_was_never_read_touches_nothing() { New().Dispose(); False(Directory.Exists(_dir)); }
    [Fact] public void A_tripwire_that_cannot_be_saved_says_so_and_is_not_kept() {
        var state = New();
        state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow));
        Directory.CreateDirectory(FilePath + ".tmp");
        False(state.BeginLoading(Key));
        Directory.Delete(FilePath + ".tmp");
        state.SetProbe("other", new UpscaleProbeEntry(true, DateTimeOffset.UtcNow));
        Empty(JsonNode.Parse(File.ReadAllText(FilePath))!["loading"]!.AsArray());
    }
    [Fact] public void A_result_taken_under_other_cpus_is_dropped() {
        var state = New();
        var before = _cpu;
        _cpu = "Test CPU | 0-3 | max";
        False(state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow), cpu: before));
        False(state.SetCalibration(UpscaleModelId.Maki2x, Calibration(), cpu: before));
        Null(state.Probe(Key));
        Null(state.Calibration(UpscaleModelId.Maki2x));
        True(state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow), cpu: _cpu));
    }
    [Fact] public void A_crash_entry_keeps_the_model_file_it_was_loading() {
        New().SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "abc123"));
        var json = JsonNode.Parse(File.ReadAllText(FilePath))!;
        json["loading"] = new JsonArray(new JsonObject { ["key"] = Key, ["pid"] = 1, ["process"] = "dead", ["at"] = "2026-11-30T10:00:00+00:00", ["model"] = "abc123", });
        File.WriteAllText(FilePath, json.ToJsonString());
        Equal((UpscaleEngineState.CrashedServer, "abc123"), (New().Probe(Key)!.Reason, New().Probe(Key)!.Model));
    }
    [Fact] public void A_corrupt_file_reads_as_empty_and_is_replaced() {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ \"version\": 1, \"probes\": ");
        var state = New();
        Null(state.Probe(Key));
        state.SetProbe(Key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow));
        True(New().Probe(Key)!.Ok);
    }
}

using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Reading;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// The setup wizard's stored state: an install from before the wizard, applying what setup chose, the one-time GPU notice,
/// and the model readers get while they have not picked one.
/// </summary>
public sealed class UpscaleSetupTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static UpscaleSetupRecord Record(
        string device = "cpu", IReadOnlyList<string>? gpus = null, IReadOnlyList<string>? usable = null, IReadOnlyList<string>? notified = null) =>
        new(Now, device, null, null, null, false, false, null, gpus ?? [], usable ?? [], notified ?? []);

    [Fact]
    public void Without_a_record_the_tier_off_is_none_and_on_is_not_run()
    {
        Assert.Equal(UpscaleSetup.StateNone, UpscaleSetup.StateOf(false, null));
        Assert.Equal(UpscaleSetup.StateNotRun, UpscaleSetup.StateOf(true, null));
        Assert.Equal(UpscaleSetup.StateDone, UpscaleSetup.StateOf(true, Record()));
        Assert.Equal(UpscaleSetup.StateDone, UpscaleSetup.StateOf(false, Record()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void A_missing_or_broken_record_reads_as_none(string? json) => Assert.Null(UpscaleSetupRecord.Parse(json));

    [Fact]
    public void A_record_reads_back_and_lists_missing_from_an_older_shape_are_empty()
    {
        var record = Record("gpu:discrete", ["0000:03:00.0"], ["0000:03:00.0"], ["0000:00:02.0"]) with { Seconds = 0.31, GpuName = "Arc" };

        Assert.Equal(record.Serialize(), UpscaleSetupRecord.Parse(record.Serialize())!.Serialize());
        var old = UpscaleSetupRecord.Parse("""{"at":"2026-11-30T12:00:00+00:00","device":"cpu"}""")!;
        Assert.Equal(("cpu", 0, 0, 0), (old.Device, old.Gpus.Count, old.Usable.Count, old.Notified.Count));
    }

    [Fact]
    public async Task An_existing_install_keeps_its_settings_and_reads_as_not_run()
    {
        var settings = new FakeAppSettings()
            .Set(SettingKeys.UpscalingEnabled, "true")
            .Set(SettingKeys.UpscalingDevice, "auto")
            .Set(SettingKeys.UpscalingCpuEngine, "openvino");

        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup));
        var options = await UpscaleOptions.LoadAsync(settings, default);

        Assert.Equal(UpscaleSetup.StateNotRun, UpscaleSetup.StateOf(options.Enabled, record));
        Assert.Equal(("auto", "openvino"), (options.Device, options.CpuEngine));
    }

    [Fact]
    public async Task Applying_resets_the_device_and_engine_and_keeps_threads_and_jpeg_xl()
    {
        var settings = new FakeAppSettings()
            .Set(SettingKeys.UpscalingEnabled, "true")
            .Set(SettingKeys.UpscalingThreads, "3")
            .Set(SettingKeys.UpscalingJpegXl, "false")
            .Set(SettingKeys.UpscalingCacheMb, "2048")
            .Set(SettingKeys.UpscalingDevice, "gpu:integrated")
            .Set(SettingKeys.UpscalingCpuEngine, "onnxruntime");
        var measured = new UpscaleMeasureResult("cpu", "openvino", 1.2, 1.4, false, false, null);

        var (before, after) = await UpscaleSetup.ApplyAsync(settings, "cpu", [UpscaleModelId.Maki2x], measured,
            [GpuTestKit.Discrete], Now, default);

        Assert.Equal(("gpu:integrated", "onnxruntime"), (before.Device, before.CpuEngine));
        Assert.True(after.Enabled);
        Assert.Equal(("cpu", "auto"), (after.Device, after.CpuEngine));
        Assert.Equal((3, false, 2048), (after.Threads, after.JpegXl, after.CacheMb));
        Assert.Equal([UpscaleModelId.Maki2x], after.Models);
        Assert.Equal("maki-2x", await settings.GetAsync(SettingKeys.UpscalingDefaultModel));
        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup))!;
        Assert.Equal(("cpu", "openvino", 1.2, 1.4, false), (record.Device, record.Engine, record.Seconds, record.Ratio, record.Pending));
        Assert.Equal(["0000:03:00.0"], record.Usable);
    }

    [Fact]
    public async Task Applying_a_discrete_gpu_makes_real_esrgan_the_readers_default()
    {
        var settings = new FakeAppSettings();

        await UpscaleSetup.ApplyAsync(settings, "gpu:discrete", [UpscaleModelId.Maki2x, UpscaleModelId.RealEsrganAv3], null, [], Now, default);

        Assert.Equal("realesrgan-av3", await settings.GetAsync(SettingKeys.UpscalingDefaultModel));
        Assert.Equal("gpu:discrete", await settings.GetAsync(SettingKeys.UpscalingDevice));
        Assert.True(UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup))!.Pending);
    }

    [Fact]
    public async Task A_measurement_of_another_device_is_not_stored_and_a_rerun_keeps_who_was_notified()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingSetup, Record(notified: ["0000:03:00.0"]).Serialize());

        await UpscaleSetup.ApplyAsync(settings, "cpu", [UpscaleModelId.Maki2x],
            new UpscaleMeasureResult("gpu:discrete", null, 0.2, null, false, false, "Arc"), [], Now, default);

        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup))!;
        Assert.Equal((null, (double?)null, true), (record.GpuName, record.Seconds, record.Pending));
        Assert.Equal(["0000:03:00.0"], record.Notified);
    }

    [Fact]
    public void A_gpu_setup_offered_is_never_notified_and_one_it_could_not_open_is()
    {
        var record = Record(gpus: [GpuTestKit.Discrete.PciAddress, GpuTestKit.Integrated.PciAddress], usable: [GpuTestKit.Integrated.PciAddress]);

        var fresh = UpscaleSetup.ToNotify(record, [GpuTestKit.Discrete, GpuTestKit.Integrated]);

        Assert.Equal([GpuTestKit.Discrete], fresh);
        Assert.Empty(UpscaleSetup.ToNotify(record, [GpuTestKit.Discrete with { NoAccess = true }, GpuTestKit.Integrated]));
    }

    [Fact]
    public async Task A_new_gpu_is_notified_once_and_never_again()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingSetup, Record().Serialize());
        var raised = new List<string>();
        Task Raise(IntelGpu gpu)
        {
            raised.Add(gpu.PciAddress);
            return Task.CompletedTask;
        }

        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], Raise, default);
        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], Raise, default);
        await UpscaleSetup.ApplyAsync(settings, "cpu", [UpscaleModelId.Maki2x], null, [], Now, default);
        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], Raise, default);
        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete, GpuTestKit.Integrated], Raise, default);

        Assert.Equal([GpuTestKit.Discrete.PciAddress, GpuTestKit.Integrated.PciAddress], raised);
    }

    [Fact]
    public async Task A_failed_raise_still_counts_as_told()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingSetup, Record().Serialize());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], _ => throw new InvalidOperationException(), default));
        var again = await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], _ => Task.CompletedTask, default);

        Assert.Empty(again);
    }

    [Fact]
    public async Task Before_setup_finished_nothing_is_notified()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingEnabled, "true");

        var raised = await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], _ => Task.CompletedTask, default);

        Assert.Empty(raised);
        Assert.Null(await settings.GetAsync(SettingKeys.UpscalingSetup));
    }

    [Fact]
    public void The_default_model_falls_back_to_maki_2x_then_any_ready_model()
    {
        IReadOnlyList<UpscaleModelId> all = [UpscaleModelId.Maki2x, UpscaleModelId.SpanS, UpscaleModelId.RealEsrganAv3];

        Assert.Equal(UpscaleModelId.RealEsrganAv3, UpscaleSetup.DefaultModel("realesrgan-av3", all, _ => true));
        Assert.Equal(UpscaleModelId.Maki2x, UpscaleSetup.DefaultModel("realesrgan-av3", all, id => id != UpscaleModelId.RealEsrganAv3));
        Assert.Equal(UpscaleModelId.Maki2x, UpscaleSetup.DefaultModel("realesrgan-av3", [UpscaleModelId.Maki2x], _ => true));
        Assert.Equal(UpscaleModelId.Maki2x, UpscaleSetup.DefaultModel(null, all, _ => true));
        Assert.Equal(UpscaleModelId.SpanS, UpscaleSetup.DefaultModel(null, [UpscaleModelId.SpanS], _ => true));
        Assert.Null(UpscaleSetup.DefaultModel("maki-2x", all, _ => false));
    }

    [Theory]
    [InlineData("server:maki-2x", false, "realesrgan-av3", "server:realesrgan-av3")]
    [InlineData("server:maki-2x", true, "realesrgan-av3", "server:maki-2x")]
    [InlineData("server:span-s", false, "realesrgan-av3", "server:span-s")]
    [InlineData("a4k-m", false, "realesrgan-av3", "a4k-m")]
    [InlineData("server:maki-2x", false, null, "server:maki-2x")]
    [InlineData("server:maki-2x", false, "not-a-model", "server:maki-2x")]
    public void A_reader_who_has_not_picked_gets_the_default(string stored, bool picked, string? instance, string expected)
    {
        var prefs = new ReaderPrefsSpec(EnhanceMethod: stored, EnhanceMethodPicked: picked);

        Assert.Equal(expected, prefs.EffectiveEnhanceMethod(instance));
    }

    [Fact]
    public void The_pick_survives_a_save_and_a_blob_from_before_the_flag_has_not_picked()
    {
        var picked = ReaderPrefsSpec.Parse(ReaderPrefsSpec.Serialize(new ReaderPrefsSpec(EnhanceMethodPicked: true)));
        var old = ReaderPrefsSpec.Parse("""{"enhance":"always","enhanceMethod":"server:maki-2x"}""");

        Assert.Equal("server:maki-2x", picked.EffectiveEnhanceMethod("realesrgan-av3"));
        Assert.Equal("server:realesrgan-av3", old.EffectiveEnhanceMethod("realesrgan-av3"));
    }

    [Fact]
    public void Prepare_ahead_asks_for_the_default_model_for_a_reader_who_has_not_picked()
    {
        var always = new ReaderPrefsSpec(Enhance: "always");

        Assert.Equal("realesrgan-av3", UpscalePrepareService.ServerModel(always, "realesrgan-av3"));
        Assert.Equal("maki-2x", UpscalePrepareService.ServerModel(always with { EnhanceMethodPicked = true }, "realesrgan-av3"));
        Assert.Equal("maki-2x", UpscalePrepareService.ServerModel(always));
    }
}

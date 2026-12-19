namespace Maki.Api.Services.Upscaling;

public sealed record UpscaleOptions(
    bool Enabled,
    IReadOnlyList<UpscaleModelId> Models,
    int Threads,
    int CacheMb,
    string? ManifestUrl,
    bool JpegXl = true,
    PrepareOptions? Prepare = null,
    string Device = UpscaleOptions.Auto,
    string CpuEngine = UpscaleOptions.Auto)
{
    public const string Auto = "auto";
    public const string OnnxRuntimeEngine = "onnxruntime";
    public const string OpenVinoEngine = "openvino";
    public const int DefaultCacheMb = 1024;
    public const int MinCacheMb = 128;
    public const int MaxCacheMb = 65536;

    private static readonly string[] Devices = [Auto, "cpu", "gpu:discrete", "gpu:integrated"];
    private static readonly string[] CpuEngines = [Auto, OnnxRuntimeEngine, OpenVinoEngine];

    public static int DefaultThreads => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    // Serializes card saves and setup's apply so writes never interleave.
    internal static readonly SemaphoreSlim WriteGate = new(1, 1);

    public PrepareOptions PrepareAhead => Prepare ?? PrepareOptions.Off;

    public static async Task<UpscaleOptions> LoadAsync(IAppSettings settings, CancellationToken ct)
    {
        Task<string?> Get(string key) => settings.GetAsync(key, ct);

        var models = new List<UpscaleModelId>();
        // Unsaved default ticks Maki 2x so enabling upscaling gives readers its default model.
        var csv = await Get(SettingKeys.UpscalingModels) ?? UpscaleModelId.Maki2x.Value;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (UpscaleModelId.TryParse(part, out var id) && !models.Contains(id))
                models.Add(id);

        var manifest = (await Get(SettingKeys.UpscalingManifestUrl))?.Trim();
        return new UpscaleOptions(
            await Get(SettingKeys.UpscalingEnabled) == "true",
            models,
            Int(await Get(SettingKeys.UpscalingThreads), DefaultThreads, 1, Math.Max(Environment.ProcessorCount, 1)),
            Int(await Get(SettingKeys.UpscalingCacheMb), DefaultCacheMb, MinCacheMb, MaxCacheMb),
            string.IsNullOrEmpty(manifest) ? null : manifest,
            await Get(SettingKeys.UpscalingJpegXl) != "false",
            new PrepareOptions(
                await Get(SettingKeys.UpscalingPrepare) == "true",
                Int(await Get(SettingKeys.UpscalingPrepareDays), PrepareOptions.DefaultDays, 1, PrepareOptions.MaxDays),
                Int(await Get(SettingKeys.UpscalingPrepareSeries), PrepareOptions.DefaultSeries, 1, PrepareOptions.MaxSeries),
                Int(await Get(SettingKeys.UpscalingPrepareChapters), PrepareOptions.DefaultChapters, 1, PrepareOptions.MaxChapters),
                Int(await Get(SettingKeys.UpscalingPrepareMb), PrepareOptions.DefaultMb, PrepareOptions.MinMb, PrepareOptions.MaxMb)),
            OneOf(await Get(SettingKeys.UpscalingDevice), Devices),
            OneOf(await Get(SettingKeys.UpscalingCpuEngine), CpuEngines));
    }

    internal static string OneOf(string? raw, IReadOnlyList<string> known) =>
        raw?.Trim().ToLowerInvariant() is { } value && known.Contains(value) ? value : Auto;

    internal static string ParseCpuEngine(string? raw) => OneOf(raw, CpuEngines);

    internal static int Int(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;
}

public sealed record PrepareOptions(bool Enabled, int Days, int Series, int Chapters, int Mb)
{
    public const int DefaultDays = 14;
    public const int MaxDays = 365;
    public const int DefaultSeries = 8;
    public const int MaxSeries = 100;
    public const int DefaultChapters = 1;
    public const int MaxChapters = 3;
    public const int MaxSeriesChapters = 50;
    public const int DefaultMb = 4096;
    public const int MinMb = 256;
    public const int MaxMb = 262144;

    public static readonly PrepareOptions Off = new(false, DefaultDays, DefaultSeries, DefaultChapters, DefaultMb);
}

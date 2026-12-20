namespace Maki.Api.Services.Upscaling;

public sealed record UpscaleOptions(
    bool Enabled, IReadOnlyList<UpscaleModelId> Models, int Threads, int CacheMb, string? ManifestUrl, bool JpegXl = true,
    PrepareOptions? Prepare = null, string Device = UpscaleOptions.Auto, string CpuEngine = UpscaleOptions.Auto) {
    public const string Auto = "auto";
    public const string OnnxRuntimeEngine = "onnxruntime";
    public const string OpenVinoEngine = "openvino";
    public const int DefaultCacheMb = 1024;
    public const int MinCacheMb = 128;
    public const int MaxCacheMb = 65536;
    static readonly string[] Devices = [Auto, "cpu", "gpu:discrete", "gpu:integrated"];
    static readonly string[] CpuEngines = [Auto, OnnxRuntimeEngine, OpenVinoEngine];
    public static int DefaultThreads => Clamp(Environment.ProcessorCount / 2, 1, 4);

    internal static readonly SemaphoreSlim WriteGate = new(1, 1);
    public PrepareOptions PrepareAhead => Prepare ?? PrepareOptions.Off;
    public static async Task<UpscaleOptions> LoadAsync(IAppSettings settings, CancellationToken ct) {
        Task<string?> Get(string key) => settings.GetAsync(key, ct);
        List<UpscaleModelId> models = [];

        var csv = await Get(UpscalingModels) ?? UpscaleModelId.Maki2x.Value;
        foreach (var part in csv.Split(',', RemoveEmptyEntries | TrimEntries))
            if (UpscaleModelId.TryParse(part, out var id) && !models.Contains(id)) models.Add(id);
        var manifest = (await Get(UpscalingManifestUrl))?.Trim();
        return new UpscaleOptions(
            await Get(UpscalingEnabled) == "true", models,
            Int(await Get(UpscalingThreads), DefaultThreads, 1, Max(Environment.ProcessorCount, 1)),
            Int(await Get(UpscalingCacheMb), DefaultCacheMb, MinCacheMb, MaxCacheMb),
            Empty(manifest) ? null : manifest, await Get(UpscalingJpegXl) != "false",
            new PrepareOptions(
            await Get(UpscalingPrepare) == "true",
            Int(await Get(UpscalingPrepareDays), PrepareOptions.DefaultDays, 1, PrepareOptions.MaxDays),
            Int(await Get(UpscalingPrepareSeries), PrepareOptions.DefaultSeries, 1, PrepareOptions.MaxSeries),
            Int(await Get(UpscalingPrepareChapters), PrepareOptions.DefaultChapters, 1, PrepareOptions.MaxChapters),
            Int(await Get(UpscalingPrepareMb), PrepareOptions.DefaultMb, PrepareOptions.MinMb, PrepareOptions.MaxMb)),
            OneOf(await Get(UpscalingDevice), Devices), OneOf(await Get(UpscalingCpuEngine), CpuEngines));
    }

    internal static string OneOf(string? raw, IReadOnlyList<string> known) =>
        raw?.Trim().ToLowerInvariant() is { } value && known.Contains(value) ? value : Auto;
    internal static string ParseCpuEngine(string? raw) => OneOf(raw, CpuEngines);
    internal static int Int(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, Integer, Inv, out var value)
            ? Clamp(value, min, max)
            : fallback;
}

public sealed record PrepareOptions(bool Enabled, int Days, int Series, int Chapters, int Mb) {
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

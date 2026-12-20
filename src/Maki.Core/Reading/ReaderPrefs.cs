namespace Maki.Core.Reading;

public record ReaderPrefsSpec(
    string Mode = ReaderPrefsSpec.ModePaged,
    string Direction = ReaderPrefsSpec.DirectionRtl,
    string Fit = ReaderPrefsSpec.FitHeight,
    int PageGap = 0,
    int Preload = 3,
    bool TapZones = true,
    bool ShowPageNumber = true,
    bool AutoNextChapter = true,
    string Background = "#0a0a0b",
    int Scale = 100,
    bool ChapterBanner = true,
    int Dim = 0,
    string Filter = ReaderPrefsSpec.FilterNone,
    bool KeepAwake = true,
    string SplitWide = ReaderPrefsSpec.SplitOff,
    bool CropBorders = false,
    bool? AutoWebtoon = null,
    string Enhance = ReaderPrefsSpec.EnhanceOff,
    string EnhanceMethod = ReaderPrefsSpec.EnhanceMethodDefault,
    string EnhanceFallback = ReaderPrefsSpec.EnhanceFallbackDefault,
    IReadOnlyList<string>? EnhanceSkipTiers = null,
    string EnhanceProgress = ReaderPrefsSpec.EnhanceProgressDefault,
    bool NotesBeside = true,
    bool EnhanceWholeChapter = false,
    bool AutoSkipRecap = false,
    bool ProgressRail = false,
    bool AdaptiveScroll = true,
    string TapLayout = ReaderPrefsSpec.TapLayoutDefault,
    int TapWidth = ReaderPrefsSpec.TapWidthDefault,
    bool TapInvert = false,
    bool HideCredits = false,
    int MaxWidth = 0,
    bool? EnhanceMethodPicked = null) {
    public const string ModePaged = "paged";
    public const string ModeDouble = "double";
    public const string ModeVertical = "vertical";
    public const string DirectionLtr = "ltr";
    public const string DirectionRtl = "rtl";
    public const string FilterNone = "none";
    public const string SplitOff = "off";
    public const string EnhanceOff = "off";
    public const string EnhanceMethodDefault = "server:maki-2x";
    public const string EnhanceFallbackDefault = "a4k-m";
    public const string EnhanceProgressDefault = "line";
    public const string TapLayoutDefault = "sides";
    public const int TapWidthDefault = 33;
    public const int MaxWidthMin = 400;
    public const int MaxWidthMax = 2000;
    public const string FitWidth = "width";
    public const string FitHeight = "height";
    public const string FitScreen = "screen";
    public const string FitOriginal = "original";
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, };
    static readonly string[] Modes = [ModePaged, ModeDouble, ModeVertical];
    static readonly string[] Directions = [DirectionLtr, DirectionRtl];
    static readonly string[] Fits = [FitWidth, FitHeight, FitScreen, FitOriginal];
    static readonly string[] Filters = [FilterNone, "grayscale", "sepia", "invert"];
    static readonly string[] SplitModes = [SplitOff, "split", "rotate"];
    static readonly string[] EnhanceModes = [EnhanceOff, "auto", "always"];
    static readonly string[] EnhanceMethods =
        ["a4k-s", EnhanceFallbackDefault, "a4k-a", "server:span-s", "server:realesrgan-av3", EnhanceMethodDefault];
    static readonly string[] EnhanceFallbacks = ["a4k-s", EnhanceFallbackDefault, "a4k-a", EnhanceOff];
    static readonly string[] EnhanceProgressStyles = [EnhanceProgressDefault, "detailed", "off"];
    static readonly string[] TapLayouts = [TapLayoutDefault, "l-shape", "kindle", "edges"];
    static readonly string[] Tiers = [.. Enum.GetValues<QualityTier>().Select(QualitySnapshot.TierName)];
    public static readonly IReadOnlyList<string> DefaultEnhanceSkipTiers = ["volume"];
    static string Pick(string value, string[] allowed, string fallback) => allowed.Contains(value) ? value : fallback;
    public ReaderPrefsSpec Sanitized() => this with {
        Mode = Pick(Mode, Modes, ModePaged), Direction = Pick(Direction, Directions, DirectionRtl),
        Fit = Pick(Fit, Fits, FitHeight), PageGap = Clamp(PageGap, 0, 64), Preload = Clamp(Preload, 0, 10),
        Scale = Clamp(Scale, 25, 400), Dim = Clamp(Dim, 0, 80), Filter = Pick(Filter, Filters, FilterNone),
        SplitWide = Pick(SplitWide, SplitModes, SplitOff), Enhance = Pick(Enhance, EnhanceModes, EnhanceOff),
        EnhanceMethod = Pick(EnhanceMethod, EnhanceMethods, EnhanceMethodDefault),
        EnhanceFallback = Pick(EnhanceFallback, EnhanceFallbacks, EnhanceFallbackDefault),
        EnhanceSkipTiers = EnhanceSkipTiers is null ? DefaultEnhanceSkipTiers : [.. Tiers.Where(EnhanceSkipTiers.Contains)],
        EnhanceProgress = Pick(EnhanceProgress, EnhanceProgressStyles, EnhanceProgressDefault),
        TapLayout = Pick(TapLayout, TapLayouts, TapLayoutDefault), TapWidth = Clamp(TapWidth, 15, 45),
        MaxWidth = MaxWidth is <= 0 or >= MaxWidthMax ? 0 : Max(MaxWidth, MaxWidthMin)};

    public string EffectiveEnhanceMethod(string? instanceDefault) =>
        EnhanceMethodPicked == true || EnhanceMethod != EnhanceMethodDefault || instanceDefault is null
            || !EnhanceMethods.Contains("server:" + instanceDefault)
            ? EnhanceMethod
            : "server:" + instanceDefault;
    public ReaderPrefsSpec KeepingPick(string? storedJson) {
        if (EnhanceMethodPicked is not null) return this;
        var stored = Blank(storedJson) ? null : Parse(storedJson);
        return this with { EnhanceMethodPicked = stored is { EnhanceMethodPicked: true } && stored.EnhanceMethod == EnhanceMethod ? true : null };
    }

    public ReaderPrefsSpec WithAutoWebtoon(bool globalLayer) => this with { AutoWebtoon = AutoWebtoon ?? globalLayer };
    public static ReaderPrefsSpec Parse(string? json) {
        if (Blank(json)) return new ReaderPrefsSpec().Sanitized();
        try { return (JsonSerializer.Deserialize<ReaderPrefsSpec>(json, Json) ?? new ReaderPrefsSpec()).Sanitized(); } catch (JsonException) { return new ReaderPrefsSpec().Sanitized(); }
    }

    public static string Serialize(ReaderPrefsSpec spec) => JsonSerializer.Serialize(spec.Sanitized(), Json);
}

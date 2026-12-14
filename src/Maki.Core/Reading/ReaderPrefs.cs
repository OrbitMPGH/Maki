using System.Text.Json;
using Maki.Core.Quality;

namespace Maki.Core.Reading;

/// <summary>
/// How the built-in reader displays a series. Stored as opaque JSON in two places: the user's
/// default in the <c>reader.prefs</c> user setting, and an optional per-series override on
/// <c>UserSeriesState.ReaderPrefsJson</c>.
/// <para>
/// Same discipline as <c>SavedFilter.Spec</c>: serialize only through <see cref="Json"/>, and
/// never rename or reorder a property. A name mismatch does not throw — it silently yields the
/// parameter default — so a renamed field degrades into "the user's setting was forgotten"
/// rather than an error. Adding a property is safe.
/// </para>
/// </summary>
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
    /// <summary>
    /// Percent scale applied on top of <see cref="FitOriginal"/>. Only meaningful there: the other
    /// fit modes already size to the viewport, so scaling them too would fight that sizing instead
    /// of adding anything. 1:1 is exactly the mode this can't self-adjust for (a full-res vertical
    /// page is either too small to read or too big for the screen depending on source scan res),
    /// so it gets the one knob that lets a user correct it without leaving 1:1's pixel alignment.
    /// </summary>
    int Scale = 100,
    /// <summary>
    /// Flash the chapter's name over the page for a moment on entering it. Default on: end-of-chapter
    /// credit pages and the first pages of the next chapter often look alike, so without a cue the
    /// only evidence a chapter turn happened is the page counter resetting.
    /// </summary>
    bool ChapterBanner = true,
    /// <summary>Percent the page images are dimmed by, for reading in a dark room. 0 leaves them untouched.</summary>
    int Dim = 0,
    /// <summary>A colour filter applied to the page images: one of <c>none</c>, <c>grayscale</c>, <c>sepia</c>, <c>invert</c>.</summary>
    string Filter = ReaderPrefsSpec.FilterNone,
    /// <summary>Hold a screen wake lock while the reader is being read, where the browser offers one.</summary>
    bool KeepAwake = true,
    /// <summary>
    /// What single-page mode does with a page wider than it is tall: <c>off</c> shows it whole,
    /// <c>split</c> shows its halves one after the other in reading order, <c>rotate</c> turns it a
    /// quarter so it fills a portrait screen. Halves are a display concern only: progress still
    /// counts the archive's pages.
    /// </summary>
    string SplitWide = ReaderPrefsSpec.SplitOff,
    /// <summary>Trim uniform white or black margins off each page, measured in the browser.</summary>
    bool CropBorders = false,
    /// <summary>
    /// Open a chapter whose pages are mostly very tall in continuous mode. Null means "not set on
    /// this layer": the global defaults treat that as on, and a profile or series override as off,
    /// because choosing a layout there is the explicit choice the detection must not override.
    /// See <see cref="WithAutoWebtoon"/>.
    /// </summary>
    bool? AutoWebtoon = null,
    /// <summary>Sharpen low-resolution pages: <c>off</c>, <c>auto</c> (only when a page is shown larger than its source or measures soft in the browser) or <c>always</c>.</summary>
    string Enhance = ReaderPrefsSpec.EnhanceOff,
    /// <summary>
    /// How <see cref="Enhance"/> is done: a browser shader preset (<c>a4k-*</c>) or a server model
    /// (<c>server:*</c>). A server method is kept even when the server tier is off, so the choice
    /// survives an admin toggling it; the client decides the fallback. The default is Maki 2x, which
    /// shows <see cref="EnhanceFallback"/> wherever the server does not offer it.
    /// </summary>
    string EnhanceMethod = ReaderPrefsSpec.EnhanceMethodDefault,
    /// <summary>
    /// The browser preset a server <see cref="EnhanceMethod"/> shows until its upscale is ready, and
    /// whenever the server tier cannot be used: an <c>a4k-*</c> preset, or <c>off</c> for the plain page.
    /// </summary>
    string EnhanceFallback = ReaderPrefsSpec.EnhanceFallbackDefault,
    /// <summary>
    /// Quality tiers (<c>QualityTier</c> names in lower case) whose chapters are never enhanced,
    /// whatever <see cref="Enhance"/> says. Null means unset and becomes <see cref="DefaultEnhanceSkipTiers"/>:
    /// a digital volume is already clean, and sharpening it only adds artefacts.
    /// </summary>
    IReadOnlyList<string>? EnhanceSkipTiers = null,
    /// <summary>
    /// How the reader shows a server upscale in progress while the bars are hidden: <c>line</c> (a
    /// thin line on the screen's bottom edge), <c>detailed</c> (a labelled pill) or <c>off</c>. The
    /// toolbar shows it whenever the bars are up.
    /// </summary>
    string EnhanceProgress = ReaderPrefsSpec.EnhanceProgressDefault,
    /// <summary>Show a chapter's notes in the margin beside the page when the screen leaves room for them.</summary>
    bool NotesBeside = true,
    /// <summary>
    /// With a server <see cref="EnhanceMethod"/>, keep upscaling every page of the open chapter
    /// behind the reading window instead of only the window. What is left when the reader leaves is cancelled.
    /// </summary>
    bool EnhanceWholeChapter = false,
    /// <summary>
    /// Jump past the recap of the previous chapter that opens most webtoon chapters, instead of
    /// offering a "Skip recap" button. Only on a chapter opened at its start.
    /// </summary>
    bool AutoSkipRecap = false,
    /// <summary>In continuous mode, show the chapter's progress as a rail down the screen's edge that can be dragged to seek.</summary>
    bool ProgressRail = false,
    bool AdaptiveScroll = true,
    /// <summary>
    /// How Single and Double divide the page into tap zones: <c>sides</c>, <c>l-shape</c>,
    /// <c>kindle</c> or <c>edges</c>. Laid out for left-to-right; the reader mirrors them for right-to-left.
    /// </summary>
    string TapLayout = ReaderPrefsSpec.TapLayoutDefault,
    /// <summary>The side zones' share of the page in percent, 15 to 45.</summary>
    int TapWidth = ReaderPrefsSpec.TapWidthDefault,
    /// <summary>Swap the back and forward tap zones.</summary>
    bool TapInvert = false,
    /// <summary>
    /// Leave out the credit, recruitment and notice pages that repeat at the start or end of a
    /// series' chapters. Display only: the files and the page indexes progress records are untouched.
    /// </summary>
    bool HideCredits = false,
    /// <summary>
    /// In continuous mode, the widest Fit width and Fit screen draw a page, in CSS pixels. 0 means
    /// no limit. Pixels rather than a share of the screen, so one setting suits a phone and a desktop.
    /// </summary>
    int MaxWidth = 0,
    /// <summary>
    /// Whether the reader chose <see cref="EnhanceMethod"/> themselves. While they have not, they get the instance's
    /// default model (<see cref="EffectiveEnhanceMethod"/>). Null in a request means the client did not send it
    /// (<see cref="KeepingPick"/>).
    /// </summary>
    bool? EnhanceMethodPicked = null)
{
    public const string ModePaged = "paged";
    public const string ModeDouble = "double";
    public const string ModeVertical = "vertical";

    public const string DirectionLtr = "ltr";

    /// <summary>
    /// Right-to-left is the default: manga, and a series with no type, is tagged
    /// <c>Manga = "YesAndRightToLeft"</c> in its ComicInfo. Manhwa and manhua are tagged
    /// <c>Yes</c> and want vertical + left-to-right, which is what the per-series override and the
    /// type-matched reading profiles are for.
    /// </summary>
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

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[] Modes = [ModePaged, ModeDouble, ModeVertical];
    private static readonly string[] Directions = [DirectionLtr, DirectionRtl];
    private static readonly string[] Fits = [FitWidth, FitHeight, FitScreen, FitOriginal];
    private static readonly string[] Filters = [FilterNone, "grayscale", "sepia", "invert"];
    private static readonly string[] SplitModes = [SplitOff, "split", "rotate"];
    private static readonly string[] EnhanceModes = [EnhanceOff, "auto", "always"];
    private static readonly string[] EnhanceMethods =
        ["a4k-s", EnhanceFallbackDefault, "a4k-a", "server:span-s", "server:realesrgan-av3", EnhanceMethodDefault,
            "server:waifu2x-artscan-n2"];
    private static readonly string[] EnhanceFallbacks = ["a4k-s", EnhanceFallbackDefault, "a4k-a", EnhanceOff];
    private static readonly string[] EnhanceProgressStyles = [EnhanceProgressDefault, "detailed", "off"];
    private static readonly string[] TapLayouts = [TapLayoutDefault, "l-shape", "kindle", "edges"];
    private static readonly string[] Tiers = [.. Enum.GetValues<QualityTier>().Select(QualitySnapshot.TierName)];

    public static readonly IReadOnlyList<string> DefaultEnhanceSkipTiers = ["volume"];

    /// <summary>Clamps free-text fields back onto known values so a bad write can't wedge the reader.</summary>
    public ReaderPrefsSpec Sanitized() => this with
    {
        Mode = Modes.Contains(Mode) ? Mode : ModePaged,
        Direction = Directions.Contains(Direction) ? Direction : DirectionRtl,
        Fit = Fits.Contains(Fit) ? Fit : FitHeight,
        PageGap = Math.Clamp(PageGap, 0, 64),
        Preload = Math.Clamp(Preload, 0, 10),
        Scale = Math.Clamp(Scale, 25, 400),
        Dim = Math.Clamp(Dim, 0, 80),
        Filter = Filters.Contains(Filter) ? Filter : FilterNone,
        SplitWide = SplitModes.Contains(SplitWide) ? SplitWide : SplitOff,
        Enhance = EnhanceModes.Contains(Enhance) ? Enhance : EnhanceOff,
        EnhanceMethod = EnhanceMethods.Contains(EnhanceMethod) ? EnhanceMethod : EnhanceMethodDefault,
        EnhanceFallback = EnhanceFallbacks.Contains(EnhanceFallback) ? EnhanceFallback : EnhanceFallbackDefault,
        EnhanceSkipTiers = EnhanceSkipTiers is null
            ? DefaultEnhanceSkipTiers
            : [.. Tiers.Where(EnhanceSkipTiers.Contains)],
        EnhanceProgress = EnhanceProgressStyles.Contains(EnhanceProgress) ? EnhanceProgress : EnhanceProgressDefault,
        TapLayout = TapLayouts.Contains(TapLayout) ? TapLayout : TapLayoutDefault,
        TapWidth = Math.Clamp(TapWidth, 15, 45),
        MaxWidth = MaxWidth is <= 0 or >= MaxWidthMax ? 0 : Math.Max(MaxWidth, MaxWidthMin),
    };

    /// <summary>
    /// The method this reader gets: their own choice, or <c>server:</c> plus <paramref name="instanceDefault"/> (a model
    /// id) while they have not made one. A stored <see cref="EnhanceMethodDefault"/> without <see cref="EnhanceMethodPicked"/>
    /// counts as not chosen, since every blob saved before the flag carries it whether chosen or not; any other method
    /// was chosen.
    /// </summary>
    public string EffectiveEnhanceMethod(string? instanceDefault) =>
        EnhanceMethodPicked == true || EnhanceMethod != EnhanceMethodDefault || instanceDefault is null
            || !EnhanceMethods.Contains("server:" + instanceDefault)
            ? EnhanceMethod
            : "server:" + instanceDefault;

    /// <summary>
    /// A write from a client that predates <see cref="EnhanceMethodPicked"/> keeps the stored flag while the method is
    /// unchanged, so saving any other setting does not turn a pick back into "not picked".
    /// </summary>
    public ReaderPrefsSpec KeepingPick(string? storedJson)
    {
        if (EnhanceMethodPicked is not null)
        {
            return this;
        }

        var stored = string.IsNullOrWhiteSpace(storedJson) ? null : Parse(storedJson);
        return this with { EnhanceMethodPicked = stored is { EnhanceMethodPicked: true } && stored.EnhanceMethod == EnhanceMethod ? true : null };
    }

    /// <summary>Fills an unset <see cref="AutoWebtoon"/> with the layer's default: on for the global defaults only.</summary>
    public ReaderPrefsSpec WithAutoWebtoon(bool globalLayer) => this with { AutoWebtoon = AutoWebtoon ?? globalLayer };

    /// <summary>Reads a stored blob, falling back to defaults for null/blank/unparseable JSON.</summary>
    public static ReaderPrefsSpec Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ReaderPrefsSpec().Sanitized();
        }

        try
        {
            return (JsonSerializer.Deserialize<ReaderPrefsSpec>(json, Json) ?? new ReaderPrefsSpec()).Sanitized();
        }
        catch (JsonException)
        {
            return new ReaderPrefsSpec().Sanitized();
        }
    }

    public static string Serialize(ReaderPrefsSpec spec) => JsonSerializer.Serialize(spec.Sanitized(), Json);
}

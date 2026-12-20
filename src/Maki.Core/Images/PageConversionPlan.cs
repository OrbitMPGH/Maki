namespace Maki.Core.Images;

public sealed record PlanCandidate(
    PageConversionOverride SeriesOverride, string? SeriesType, IReadOnlyList<string> SeriesTags, QualityTier? Tier,
    string? SourceName, string? ImageFormat, long Size, int? PageCount, int? MedianWidth, int? MedianHeight) {

    public double? BitsPerPixel =>
        PageCount is > 0 && MedianWidth is > 0 && MedianHeight is > 0
            ? Size * 8d / PageCount.Value / ((double)MedianWidth.Value * MedianHeight.Value)
            : null;
}

public sealed record PageConversionConditions(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Tiers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Sources = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Formats = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? SeriesTypes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Tags = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BppUnder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BppOver = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SizeOverBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SizeUnderBytes = null) {
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static PageConversionConditions Parse(string json) =>
        (JsonSerializer.Deserialize<PageConversionConditions>(json, Json) ?? throw new JsonException("The conditions are null"))
        .Normalised();
    public static bool TryParse(string? json, out PageConversionConditions conditions) {
        conditions = new();
        if (Blank(json)) return false;
        try { conditions = Parse(json); return true; } catch (JsonException) { return false; }
    }

    public string ToJson() => JsonSerializer.Serialize(Normalised(), Json);
    public PageConversionConditions Normalised() => this with {
        Tiers = Clean(Tiers, true), Sources = Clean(Sources, false), Formats = Clean(Formats, true),
        SeriesTypes = Clean(SeriesTypes, false), Tags = Clean(Tags, false)};
    [JsonIgnore]
    public bool IsEmpty => Normalised() is {
        Tiers: null, Sources: null, Formats: null, SeriesTypes: null, Tags: null,
        BppUnder: null, BppOver: null, SizeOverBytes: null, SizeUnderBytes: null
    };
    public bool Matches(PlanCandidate c) {
        if (Tiers is not null && (c.Tier is not { } tier || !Tiers.Contains(QualitySnapshot.TierName(tier), OrdIgnoreCase))) return false;
        if (Sources is not null && (c.SourceName is not { } source || !Sources.Any(p => SourceMatches(p, source)))) return false;
        if (Formats is not null && (c.ImageFormat is not { } format || !Formats.Contains(format, OrdIgnoreCase))) return false;
        if (SeriesTypes is not null && (c.SeriesType is not { } type || !SeriesTypes.Contains(type, OrdIgnoreCase))) return false;
        if (Tags is not null && !c.SeriesTags.Any(t => Tags.Contains(t, OrdIgnoreCase))) return false;
        var bpp = c.BitsPerPixel;
        return (BppUnder is not { } under || bpp < under) && (BppOver is not { } over || bpp > over)
            && (SizeOverBytes is not { } big || c.Size > big)
            && (SizeUnderBytes is not { } small || c.Size < small);
    }

    static bool SourceMatches(string pattern, string source) =>
        pattern.EndsWith('*')
            ? source.StartsWith(pattern[..^1], OrdinalIgnoreCase)
            : EqI(pattern, source);
    static string[]? Clean(IReadOnlyList<string>? values, bool lower) {
        var cleaned = values?
            .Where(v => !Blank(v))
            .Select(v => lower ? v.Trim().ToLowerInvariant() : v.Trim())
            .Distinct(OrdIgnoreCase)
            .ToArray();
        return cleaned is { Length: > 0 } ? cleaned : null;
    }
}

public sealed record PlanRule(
    int Order, string Name, PageConversionConditions Conditions, bool Skip, PageConversionStop? Stop,
    PageConversionFormat? Format = null, PageTarget? Colour = null);

public abstract record PlanAction {
    public const string SkipName = "skip";
    public const string HardSkipName = "skip:hard";
    public const string UndoneName = "undone";
    public sealed record Skip(string Reason) : PlanAction;
    public sealed record Convert(PageConversionSettings Settings, string Source) : PlanAction;
    public string Name => this is Convert convert ? convert.Settings.Name() : SkipName;
}

public sealed record PageConversionPlan(
    PageConversionFormat Format, PageConversionStop DefaultStop, bool PngLossless, IReadOnlyList<PlanRule> Rules,
    int? SplitHeight = null, PageTarget? DefaultColour = null) {
    public static PageConversionPlan For(PageConversionSettings settings) =>
        new(settings.Format, settings.Stop, settings.PngLossless, [], settings.SplitHeight, settings.Colour);
    public PageConversionSettings SplitOnlySettings => new(
        Format, Lossy(DefaultStop), false, SplitHeight, SplitOnly: true,
        Colour: DefaultColour is { } colour ? colour with { Stop = Lossy(colour.Stop) } : null);
    static PageConversionStop Lossy(PageConversionStop stop) =>
        stop == PageConversionStop.Lossless ? PageConversionStop.High : stop;
    public PlanAction Resolve(PlanCandidate c) {
        if (c.SeriesOverride == PageConversionOverride.Never) return new PlanAction.Skip("override");
        if (StopOf(c.SeriesOverride) is { } forced) return new PlanAction.Convert(Settings(forced), "override");
        if (IsAlreadyCompact(c.ImageFormat))
            return SplitHeight is null || MatchingRule(c) is { Skip: true }
                ? new PlanAction.Skip("alreadycompact")
                : new PlanAction.Convert(SplitOnlySettings, "split");
        if (MatchingRule(c) is { } rule)
            return rule.Skip ? new PlanAction.Skip("rule") : new PlanAction.Convert(Settings(rule), "rule");
        return new PlanAction.Convert(DefaultSettings, "default");
    }

    public PlanAction ResolveConverted(PlanCandidate c) =>
        c.SeriesOverride == PageConversionOverride.Never ? new PlanAction.Skip("override")
        : SplitHeight is null || MatchingRule(c) is { Skip: true } ? new PlanAction.Skip("converted")
        : new PlanAction.Convert(SplitOnlySettings, "split");
    public PlanRule? MatchingRule(PlanCandidate c) => Rules.OrderBy(r => r.Order).FirstOrDefault(r => r.Conditions.Matches(c));
    public PageConversionSettings Settings(PageConversionStop stop) =>
        Settings(new PageTarget(Format, stop), DefaultColour is { } colour ? colour with { Stop = stop } : null);
    public PageConversionSettings DefaultSettings => Settings(new PageTarget(Format, DefaultStop), DefaultColour);
    public PageConversionSettings Settings(PlanRule rule) =>
        Settings(new PageTarget(rule.Format ?? Format, rule.Stop ?? DefaultStop), rule.Colour);

    PageConversionSettings Settings(PageTarget grey, PageTarget? colour) {
        grey = grey.Normalised();
        colour = colour?.Normalised();
        if (colour == grey) colour = null;
        var lossy = grey.Stop != PageConversionStop.Lossless || colour is { Stop: not PageConversionStop.Lossless };
        return new PageConversionSettings(grey.Format, grey.Stop, lossy && PngLossless, SplitHeight, Colour: colour);
    }

    public static bool IsAlreadyCompact(string? format) =>
        EqI(format, "webp") ||
        EqI(format, "avif") ||
        EqI(format, "jxl");
    public static PageConversionStop? StopOf(PageConversionOverride mode) => mode switch {
        PageConversionOverride.Smallest => PageConversionStop.Smallest,
        PageConversionOverride.Compact => PageConversionStop.Compact,
        PageConversionOverride.Balanced => PageConversionStop.Balanced,
        PageConversionOverride.High => PageConversionStop.High,
        PageConversionOverride.Lossless => PageConversionStop.Lossless,
        _ => null
    };
}

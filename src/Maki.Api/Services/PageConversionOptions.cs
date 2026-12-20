namespace Maki.Api.Services;

public static class PageConversionOptions {
    private static readonly string[] Keys =
    [
        SettingKeys.PageConversionFormat, SettingKeys.PageConversionStop, SettingKeys.PageConversionPngLossless,
        SettingKeys.PageConversionSplitHeight, SettingKeys.PageConversionColour];
    public sealed record Stored(PageConversionFormat? Format, PageConversionStop Stop, bool PngLossless, int? SplitHeight = null,
        PageTarget? Colour = null) {
        public PageConversionSettings? Active => Format is { } format
            ? new PageConversionPlan(format, Stop, PngLossless, [], SplitHeight, Colour).DefaultSettings
            : null;
    }

    public static bool NeedsJpegXl(Stored? stored, IEnumerable<PlanRule> rules) {
        static bool Jxl(PageTarget? target) =>
            target is { Format: PageConversionFormat.Jxl, Stop: not PageConversionStop.Lossless };
        return (stored is not null &&
                ((stored.Format == PageConversionFormat.Jxl && stored.Stop != PageConversionStop.Lossless) || Jxl(stored.Colour))) ||
               rules.Any(r => !r.Skip && ((r.Format == PageConversionFormat.Jxl && r.Stop != PageConversionStop.Lossless) || Jxl(r.Colour)));
    }

    public static async Task<Stored> ReadAsync(MakiDbContext db, CancellationToken ct) {
        var values = await db.AppConfig.AsNoTracking().Where(c => Keys.Contains(c.Key)).ToDictionaryAsync(c => c.Key, c => c.Value, ct);
        return new Stored(
            PageConversionSettings.ParseFormat(values.GetValueOrDefault(SettingKeys.PageConversionFormat)),
            PageConversionSettings.ParseStop(values.GetValueOrDefault(SettingKeys.PageConversionStop)) ?? PageConversionSettings.DefaultStop,
            string.Equals(values.GetValueOrDefault(SettingKeys.PageConversionPngLossless), "true", StringComparison.OrdinalIgnoreCase),
            ParseSplitHeight(values.GetValueOrDefault(SettingKeys.PageConversionSplitHeight)),
            PageTarget.Parse(values.GetValueOrDefault(SettingKeys.PageConversionColour)));
    }

    public static int? ParseSplitHeight(string? value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var height) &&
        IsSplitHeight(height)
            ? height
            : null;
    public static bool IsSplitHeight(int height) => height is >= TallPageSplitter.MinHeight and <= TallPageSplitter.MaxHeight;
    public static int? ParseParallel(string? value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var limit) &&
        limit >= 1 && limit <= ImageWorkGate.MaxConversionLimit
            ? limit
            : null;
    public static async Task<PageConversionSettings?> LoadAsync(MakiDbContext db, CancellationToken ct) =>
        (await ReadAsync(db, ct)).Active;
    public static async Task<PageConversionPlan?> LoadPlanAsync(MakiDbContext db, CancellationToken ct) {
        var stored = await ReadAsync(db, ct);
        if (stored.Format is not { } format) return null;
        return new PageConversionPlan(format, stored.Stop, stored.PngLossless, await LoadRulesAsync(db, ct), stored.SplitHeight, stored.Colour);
    }

    public static async Task<IReadOnlyList<PlanRule>> LoadRulesAsync(MakiDbContext db, CancellationToken ct) {
        var rows = await db.PageConversionRules.AsNoTracking().OrderBy(r => r.Order).ThenBy(r => r.Id).ToListAsync(ct);
        return rows.Where(r => r.Skip || r.Stop is not null)
            .Select(
        r => PageConversionConditions.TryParse(r.ConditionsJson, out var conditions) ? new PlanRule(
            r.Order, r.Name, conditions, r.Skip, r.Skip ? null : r.Stop, r.Skip ? null : r.Format,
            r.Skip || r.ColourFormat is not { } colourFormat || r.ColourStop is not { } colourStop ? null : new PageTarget(colourFormat, colourStop)) : null)
            .OfType<PlanRule>()
            .ToList();
    }

    public static void Apply(ChapterFile file, ArchiveConversionResult? result, string? acquiredFormat, string checkedWith, DateTime now) {
        file.ResetConversion();
        file.ConversionCheckedAtUtc = now;
        file.CheckedWith = checkedWith;
        if (result?.Outcome != ArchiveConversionOutcome.Converted) return;
        file.OriginalImageFormat = acquiredFormat ?? result.SourceFormat;
        file.ConversionSavedBytes = result.SavedBytes;
        file.ImageFormat = result.ResultFormat;
    }
}

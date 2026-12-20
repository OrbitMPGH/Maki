using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/pageconversion"), Authorize(Policy = Policies.Admin)]
public partial class PageConversionController(
    MakiDbContext db, IAppSettings settings, PageConversionWorker worker, PageConversionPreviewService previews,
    PageConversionPlanService plans, ILocalizer localizer) : ControllerBase {
    public const int MaxRules = 50;
    private const int MaxRuleName = 200;
    private static readonly HashSet<string> FormatNames =
        new(["jpg", "png", "webp", "avif", "jxl", "gif", "bmp", "mixed", "unknown"], StringComparer.OrdinalIgnoreCase);
    public record SettingsDto(string? Format, string Stop, bool PngLossless, int? SplitHeight = null, string? ColourFormat = null,
        string? ColourStop = null);
    public record SamplesDto(IReadOnlyList<PageConversionSample> Samples);
    public record LibraryDto(int ConvertedFiles, long SavedBytes, int PendingFiles, int QueuedFiles, long TrashBytes, int TrashFiles,
        int TrashDays, int RuleCount, int OverrideSeries);
    public record RuleDto(int? Id, string? Name, PageConversionConditions? Conditions, string Action, string? Stop,
        string? Format = null, string? ColourFormat = null, string? ColourStop = null);
    public record RulesDto(IReadOnlyList<RuleDto>? Rules);
    public record PlanDto(SettingsDto? Settings, IReadOnlyList<RuleDto>? Rules);
    public record ScopeRequest(string? Format, string Stop, bool PngLossless, IReadOnlyList<RuleDto>? Rules, int? SplitHeight = null,
        string? ColourFormat = null, string? ColourStop = null);
    public record PassDto(string State, string? Hold, string? CurrentFile, PageConversionPassTotals? Totals);
    public record ParallelDto(int? Limit, int Default, int Max);
    public record ParallelRequest(int? Limit);
    public record StatusDto(SettingsDto Settings, PassDto Pass, LibraryDto Library, ParallelDto Parallel, bool JpegXlAvailable);
    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken ct) {
        var stored = await PageConversionOptions.ReadAsync(db, ct);
        var snapshot = await worker.SnapshotAsync(ct);
        var converted = db.ChapterFiles.IgnoreQueryFilters().Where(f => f.OriginalImageFormat != null);
        var convertedFiles = await converted.CountAsync(ct);
        var savedBytes = await converted.SumAsync(f => f.ConversionSavedBytes, ct);
        var pending = await PageConversionWorker.PendingQuery(db).CountAsync(ct);
        var queued = await PageConversionWorker.QueuedQuery(db).CountAsync(ct);
        var trashed = db.PageConversionHistory.IgnoreQueryFilters().Where(h => h.TrashPath != null);
        var trashFiles = await trashed.CountAsync(ct);
        var trashBytes = await trashed.SumAsync(h => h.TrashBytes ?? 0, ct);
        var options = await UpgradeOptions.LoadAsync(settings, ct);
        var ruleCount = (await PageConversionOptions.LoadRulesAsync(db, ct)).Count;
        var overrideSeries = await db.Series.IgnoreQueryFilters().CountAsync(s => s.PageConversion != PageConversionOverride.Default, ct);
        return Ok(new StatusDto(
            ToDto(stored),
            new PassDto(Name(snapshot.State), snapshot.Hold switch {
                PageConversionHold.LowDisk => "lowDisk",
                PageConversionHold.ConversionOff => "conversionOff",
                PageConversionHold.SettingsChanged => "settingsChanged",
                _ => null
            }, snapshot.CurrentFile, snapshot.Pass),
            new LibraryDto(convertedFiles, savedBytes, pending, queued, trashBytes, trashFiles,
                options.TrashRetentionDays, ruleCount, overrideSeries),
            new ParallelDto(PageConversionOptions.ParseParallel(await settings.GetAsync(SettingKeys.PageConversionParallel, ct)),
                ImageWorkGate.Parallelism, ImageWorkGate.MaxConversionLimit),
            JpegXlAvailable()));
    }

    [HttpPut("parallel")]
    public async Task<IActionResult> SaveParallel([FromBody] ParallelRequest request, CancellationToken ct) {
        if (request.Limit is < 1 || request.Limit > ImageWorkGate.MaxConversionLimit)
            return this.Fail(localizer, "error.pageConversion.parallelInvalid", new { max = ImageWorkGate.MaxConversionLimit });
        await settings.SetAsync(SettingKeys.PageConversionParallel, request.Limit?.ToString(CultureInfo.InvariantCulture), ct);
        ImageWorkGate.SetConversionLimit(request.Limit);
        return await Status(ct);
    }

    [HttpPut("settings")]
    public async Task<IActionResult> Save([FromBody] SettingsDto request, CancellationToken ct) {
        if (ParseSettings(request) is not { } stored) return InvalidSettings(request);
        if (JpegXlRefused(stored, []) is { } refused) return refused;
        var before = await PageConversionOptions.ReadAsync(db, ct);
        var changed = before.Active != stored.Active;
        if (changed) await worker.PauseForSettingsAsync(HoldFor(stored), ct);
        foreach (var (key, value) in SettingValues(stored))
            await settings.SetAsync(key, value, ct);
        if (changed) {
            await plans.RecheckAsync(await PageConversionOptions.LoadPlanAsync(db, ct), null, ct);
            // Turning conversion on leaves files queued while it was off waiting on the worker's idle wake.
            PageConversionWorker.Signal();
        }
        return await Status(ct);
    }

    [HttpGet("rules")]
    public async Task<IActionResult> Rules(CancellationToken ct) => Ok(await RulesAsync(ct));
    [HttpPut("rules")]
    public async Task<IActionResult> SaveRules([FromBody] RulesDto request, CancellationToken ct) {
        if (ParseRules(request.Rules) is not { } parsed) return this.Fail(localizer, "error.pageConversion.ruleInvalid");
        if (JpegXlRefused(null, parsed) is { } refused) return refused;
        var changed = await RulesChangedAsync(parsed, ct);
        if (changed) await worker.PauseForSettingsAsync(HoldFor(await PageConversionOptions.ReadAsync(db, ct)), ct);
        await using (var transaction = await db.Database.BeginTransactionAsync(ct)) {
            await StageRulesAsync(parsed, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        if (changed) {
            await plans.RecheckAsync(await PageConversionOptions.LoadPlanAsync(db, ct), null, ct);
            // Turning conversion on leaves files queued while it was off waiting on the worker's idle wake.
            PageConversionWorker.Signal();
        }
        return Ok(await RulesAsync(ct));
    }

    [HttpPut("plan")]
    public async Task<IActionResult> SavePlan([FromBody] PlanDto request, CancellationToken ct) {
        if (request.Settings is null || ParseSettings(request.Settings) is not { } stored)
            return InvalidSettings(request.Settings);
        if (ParseRules(request.Rules) is not { } parsed) return this.Fail(localizer, "error.pageConversion.ruleInvalid");
        if (JpegXlRefused(stored, parsed) is { } refused) return refused;
        var before = await PageConversionOptions.ReadAsync(db, ct);
        var changed = before.Active != stored.Active || await RulesChangedAsync(parsed, ct);
        if (changed) await worker.PauseForSettingsAsync(HoldFor(stored), ct);
        await using (var transaction = await db.Database.BeginTransactionAsync(ct)) {
            var values = SettingValues(stored).ToList();
            var keys = values.Select(v => v.Key).ToList();
            var rows = await db.AppConfig.Where(c => keys.Contains(c.Key)).ToDictionaryAsync(c => c.Key, ct);
            foreach (var (key, value) in values) {
                var row = rows.GetValueOrDefault(key);
                if (value is null) {
                    if (row is not null) db.AppConfig.Remove(row);
                } else if (row is null) db.AppConfig.Add(new AppConfigEntry { Key = key, Value = value });
                else row.Value = value;
            }
            await StageRulesAsync(parsed, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        // Written behind the settings service, so its cache has to forget them.
        (settings as SettingsService)?.Invalidate();
        if (changed) {
            await plans.RecheckAsync(await PageConversionOptions.LoadPlanAsync(db, ct), null, ct);
            // Turning conversion on leaves files queued while it was off waiting on the worker's idle wake.
            PageConversionWorker.Signal();
        }
        return await Status(ct);
    }

    private static PageConversionOptions.Stored? ParseSettings(SettingsDto request) {
        PageConversionFormat? format = null;
        if (request.Format is not null && !string.Equals(request.Format, "off", StringComparison.OrdinalIgnoreCase)) {
            format = PageConversionSettings.ParseFormat(request.Format);
            if (format is null) return null;
        }
        if (request.SplitHeight is { } height && !PageConversionOptions.IsSplitHeight(height)) return null;
        return PageConversionSettings.ParseStop(request.Stop) is { } stop &&
               ParseTarget(request.ColourFormat, request.ColourStop, out var colour)
            ? new PageConversionOptions.Stored(format, stop, request.PngLossless, request.SplitHeight, Same(colour, format ?? PageConversionFormat.Webp, stop))
            : null;
    }

    private static bool ParseTarget(string? format, string? stop, out PageTarget? target) {
        target = null;
        if (format is null && stop is null) return true;
        if (PageConversionSettings.ParseStop(stop) is not { } parsedStop) return false;
        if (parsedStop == PageConversionStop.Lossless) {
            target = new PageTarget(PageConversionFormat.Webp, parsedStop);
            return format is null || PageConversionSettings.ParseFormat(format) is not null;
        }
        if (PageConversionSettings.ParseFormat(format) is not { } parsedFormat) return false;
        target = new PageTarget(parsedFormat, parsedStop);
        return true;
    }

    private static PageTarget? Same(PageTarget? colour, PageConversionFormat format, PageConversionStop stop) =>
        colour?.Normalised() == new PageTarget(format, stop).Normalised() ? null : colour?.Normalised();
    private IActionResult InvalidSettings(SettingsDto? request) =>
        request?.Format is not null && !string.Equals(request.Format, "off", StringComparison.OrdinalIgnoreCase) &&
        (PageConversionSettings.ParseFormat(request.Format) is null ||
         (request.ColourFormat is not null && PageConversionSettings.ParseFormat(request.ColourFormat) is null))
            ? this.Fail(localizer, "error.pageConversion.formatInvalid")
            : request?.SplitHeight is { } height && !PageConversionOptions.IsSplitHeight(height)
                ? SplitHeightInvalid()
                : this.Fail(localizer, "error.pageConversion.stopInvalid");
    private IActionResult SplitHeightInvalid() => this.Fail(localizer, "error.pageConversion.splitHeightInvalid",
        new { min = TallPageSplitter.MinHeight, max = TallPageSplitter.MaxHeight });
    private IActionResult? JpegXlRefused(PageConversionOptions.Stored? stored, IReadOnlyList<PlanRule> rules) =>
        !JpegXlAvailable() && PageConversionOptions.NeedsJpegXl(stored, rules)
            ? this.Fail(localizer, "error.pageConversion.jpegXlUnavailable")
            : null;
    internal static Func<bool> JpegXlAvailable { get; set; } = () => JpegXl.IsAvailable;
    private static IEnumerable<(string Key, string? Value)> SettingValues(PageConversionOptions.Stored stored) =>
    [
        (SettingKeys.PageConversionFormat, stored.Format is { } f ? PageConversionSettings.FormatName(f) : null),
        (SettingKeys.PageConversionStop, PageConversionSettings.StopName(stored.Stop)),
        (SettingKeys.PageConversionPngLossless, stored.PngLossless ? "true" : null),
        (SettingKeys.PageConversionSplitHeight, stored.SplitHeight?.ToString(CultureInfo.InvariantCulture)),
        (SettingKeys.PageConversionColour, stored.Colour?.Name())];
    private static PageConversionHold HoldFor(PageConversionOptions.Stored stored) =>
        stored.Active is null ? PageConversionHold.ConversionOff : PageConversionHold.SettingsChanged;
    private async Task<bool> RulesChangedAsync(IReadOnlyList<PlanRule> parsed, CancellationToken ct) =>
        !(await PageConversionOptions.LoadRulesAsync(db, ct)).Select(Decides).SequenceEqual(parsed.Select(Decides));
    private async Task StageRulesAsync(IReadOnlyList<PlanRule> parsed, CancellationToken ct) {
        db.PageConversionRules.RemoveRange(await db.PageConversionRules.ToListAsync(ct));
        db.PageConversionRules.AddRange(parsed.Select(
        r => new PageConversionRule {
            Order = r.Order, Name = r.Name, ConditionsJson = r.Conditions.ToJson(), Skip = r.Skip, Stop = r.Stop,
            Format = r.Format, ColourFormat = r.Colour?.Format, ColourStop = r.Colour?.Stop}));
    }

    [HttpPost("scope")]
    public async Task<IActionResult> Scope([FromBody] ScopeRequest request, CancellationToken ct) =>
        UnsavedPlan(request, out var plan) is { } refused ? refused : Ok(await plans.ScopeAsync(plan!, ct));
    private IActionResult? UnsavedPlan(ScopeRequest request, out PageConversionPlan? plan) {
        plan = null;
        var format = PageConversionFormat.Webp;
        if (request.Format is not null && !string.Equals(request.Format, "off", StringComparison.OrdinalIgnoreCase)) {
            if (PageConversionSettings.ParseFormat(request.Format) is not { } parsedFormat)
                return this.Fail(localizer, "error.pageConversion.formatInvalid");
            format = parsedFormat;
        }
        if (PageConversionSettings.ParseStop(request.Stop) is not { } stop ||
            !ParseTarget(request.ColourFormat, request.ColourStop, out var colour))
            return this.Fail(localizer, "error.pageConversion.stopInvalid");
        if (ParseRules(request.Rules) is not { } rules) return this.Fail(localizer, "error.pageConversion.ruleInvalid");
        if (request.SplitHeight is { } height && !PageConversionOptions.IsSplitHeight(height)) return SplitHeightInvalid();
        plan = new PageConversionPlan(format, stop, request.PngLossless, rules, request.SplitHeight, Same(colour, format, stop));
        return null;
    }

    [HttpPost("estimate")]
    public IActionResult StartEstimate([FromBody] PlanDto request, [FromServices] PageConversionEstimateService estimates) {
        if (request.Settings is null || ParseSettings(request.Settings) is not { } stored)
            return InvalidSettings(request.Settings);
        if (ParseRules(request.Rules) is not { } parsed) return this.Fail(localizer, "error.pageConversion.ruleInvalid");
        return Ok(estimates.Start(
            new PageConversionPlan(stored.Format ?? PageConversionFormat.Webp, stored.Stop, stored.PngLossless, parsed, stored.SplitHeight, stored.Colour)));
    }

    [HttpGet("estimate")]
    public IActionResult Estimate([FromServices] PageConversionEstimateService estimates) => Ok(estimates.Current);
    private async Task<RulesDto> RulesAsync(CancellationToken ct) {
        var rows = await db.PageConversionRules.AsNoTracking().OrderBy(r => r.Order).ThenBy(r => r.Id).ToListAsync(ct);
        return new RulesDto(
        rows.Select(r => new RuleDto(
            r.Id, r.Name,
            PageConversionConditions.TryParse(r.ConditionsJson, out var conditions) ? conditions : new PageConversionConditions(),
            r.Skip ? "skip" : "convert", r.Skip || r.Stop is not { } stop ? null : PageConversionSettings.StopName(stop),
            r.Skip || r.Format is not { } format ? null : PageConversionSettings.FormatName(format),
            r.Skip || r.ColourStop is null || r.ColourFormat is not { } colourFormat ? null : PageConversionSettings.FormatName(colourFormat),
            r.Skip || r.ColourFormat is null || r.ColourStop is not { } colourStop ? null : PageConversionSettings.StopName(colourStop))).ToList());
    }

    private static (int, string, bool, PageConversionStop?, PageConversionFormat?, PageTarget?) Decides(PlanRule rule) =>
        (rule.Order, rule.Conditions.ToJson(), rule.Skip, rule.Skip ? null : rule.Stop, rule.Skip ? null : rule.Format,
            rule.Skip ? null : rule.Colour);
    private static List<PlanRule>? ParseRules(IReadOnlyList<RuleDto>? rules) {
        rules ??= [];
        if (rules.Count > MaxRules) return null;
        var parsed = new List<PlanRule>(rules.Count);
        foreach (var rule in rules) {
            if (rule is null) return null;
            var skip = string.Equals(rule.Action, "skip", StringComparison.OrdinalIgnoreCase);
            if (!skip && !string.Equals(rule.Action, "convert", StringComparison.OrdinalIgnoreCase)) return null;
            var stop = PageConversionSettings.ParseStop(rule.Stop);
            if (!skip && stop is null) return null;
            PageConversionFormat? format = null;
            PageTarget? colour = null;
            if (!skip) {
                if (rule.Format is not null && (format = PageConversionSettings.ParseFormat(rule.Format)) is null) return null;
                if (!ParseTarget(rule.ColourFormat, rule.ColourStop, out colour)) return null;
                // Lossless is lossless WebP, so its format says nothing; storing none keeps two equal rules equal.
                if (stop == PageConversionStop.Lossless) format = null;
            }
            var name = rule.Name?.Trim() ?? "";
            var conditions = (rule.Conditions ?? new PageConversionConditions()).Normalised();
            if (name.Length > MaxRuleName || conditions.Tiers?.Any(t => !IsTier(t)) == true ||
                conditions.Formats?.Any(f => !FormatNames.Contains(f)) == true ||
                !Positive(conditions.BppUnder) || !Positive(conditions.BppOver) ||
                conditions.SizeOverBytes <= 0 || conditions.SizeUnderBytes <= 0)
                return null;
            parsed.Add(new PlanRule(parsed.Count, name, conditions, skip, skip ? null : stop, format, colour?.Normalised()));
        }
        return parsed;
    }

    private static bool IsTier(string name) =>
        Enum.GetNames<QualityTier>().Any(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
    private static bool Positive(double? value) => value is null || (double.IsFinite(value.Value) && value > 0);
    [HttpGet("samples")]
    public async Task<IActionResult> Samples(CancellationToken ct) => Ok(new SamplesDto(await previews.SamplesAsync(ct)));
    [HttpGet("samples/{fileId:int}")]
    public async Task<IActionResult> Sample(int fileId, CancellationToken ct) =>
        await previews.SampleAsync(fileId, ct) is { } sample ? Ok(sample) : NotFound();
    [HttpGet("preview/{fileId:int}/{page:int}")]
    public async Task<IActionResult> Preview(int fileId, int page, [FromQuery] string? format, [FromQuery] string? stop,
        [FromQuery] bool pngLossless, [FromQuery] bool original, [FromQuery] string? colourFormat, [FromQuery] string? colourStop,
        CancellationToken ct) {
        PageConversionSettings? wanted = null;
        if (!original) {
            if (PageConversionSettings.ParseStop(stop) is not { } parsedStop)
                return this.Fail(localizer, "error.pageConversion.stopInvalid");
            var parsedFormat = format is null && parsedStop == PageConversionStop.Lossless
                ? PageConversionFormat.Webp
                : PageConversionSettings.ParseFormat(format);
            if (parsedFormat is not { } f) return this.Fail(localizer, "error.pageConversion.formatInvalid");
            if (!ParseTarget(colourFormat, colourStop, out var colour))
                return this.Fail(localizer, "error.pageConversion.stopInvalid");
            wanted = new PageConversionPlan(f, parsedStop, pngLossless, [], DefaultColour: colour).DefaultSettings;
        }
        var preview = await previews.PreviewAsync(fileId, page, wanted, ct);
        if (preview is not null && !System.IO.File.Exists(preview.Path))
            preview = await previews.PreviewAsync(fileId, page, wanted, ct);
        if (preview is null || !System.IO.File.Exists(preview.Path)) return NotFound();
        Response.Headers["X-Maki-Original-Bytes"] = preview.OriginalBytes.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-Maki-Encoded-Bytes"] = preview.EncodedBytes.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-Maki-Kept"] = preview.Kept ? "1" : "0";
        Response.Headers["X-Maki-Colour"] = preview.Colour ? "1" : "0";
        if (preview.Kept && preview.KeptReason is { } reason) Response.Headers["X-Maki-Kept-Reason"] = reason;
        Response.Headers.CacheControl = "private, no-cache";
        // A JPEG XL preview goes out as WebP to a browser without JPEG XL; the size headers stay the JPEG XL ones.
        var transcode = preview.ContentType == JpegXlPages.MediaType && !JpegXlPages.Accepts(Request);
        if (preview.ContentType == JpegXlPages.MediaType) Response.Headers.Vary = "Accept";
        var etag = new EntityTagHeaderValue($"\"{preview.Key}{(transcode ? "-webp" : "")}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
            return StatusCode(StatusCodes.Status304NotModified);
        if (transcode && await JpegXlPages.TranscodeAsync(await System.IO.File.ReadAllBytesAsync(preview.Path, ct), ct) is var (bytes, type))
            return File(bytes, type, lastModified: null, entityTag: etag);
        return PhysicalFile(preview.Path, preview.ContentType, lastModified: null, entityTag: etag);
    }

    [HttpGet("split")]
    public async Task<IActionResult> SplitPreview([FromQuery] int height, [FromQuery] int? fileId, [FromQuery] int? page, CancellationToken ct) {
        if (!PageConversionOptions.IsSplitHeight(height)) return SplitHeightInvalid();
        return await previews.SplitPreviewAsync(height, fileId, page, ct) is { } preview ? Ok(preview) : NotFound();
    }

    [HttpPost("start")]
    public async Task<IActionResult> Start(CancellationToken ct) {
        if (await PageConversionOptions.LoadAsync(db, ct) is null) return this.Conflict(localizer, "error.pageConversion.off");
        await worker.StartPassAsync(ct);
        return await Status(ct);
    }

    [HttpPost("pause")]
    public async Task<IActionResult> Pause(CancellationToken ct) {
        await worker.PauseAsync(ct);
        return await Status(ct);
    }

    private static SettingsDto ToDto(PageConversionOptions.Stored stored) => new(
        stored.Format is { } f ? PageConversionSettings.FormatName(f) : null, PageConversionSettings.StopName(stored.Stop),
        stored.PngLossless, stored.SplitHeight,
        stored.Colour is { Stop: not PageConversionStop.Lossless } colour ? PageConversionSettings.FormatName(colour.Format) : null,
        stored.Colour is { } target ? PageConversionSettings.StopName(target.Stop) : null);
    private static string Name(PageConversionPassState state) => state switch {
        PageConversionPassState.Running => "running",
        PageConversionPassState.Paused => "paused",
        _ => "idle"
    };
}

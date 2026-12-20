namespace Maki.Api.Services;

public class PageConversionPlanService(MakiDbContext db) {
    public sealed record SeriesFacts(PageConversionOverride Override, string? Type, IReadOnlyList<string> Tags);
    public sealed record FileFacts(
        int Id, int SeriesId, QualityTier Tier, string SourceName, string? ImageFormat, long Size,
        int? PageCount, int? MedianWidth, int? MedianHeight);
    public sealed record ScopeBucket(int Files, long Bytes);
    public sealed record Scope(
        IReadOnlyList<ScopeBucket> Rules, ScopeBucket Default, ScopeBucket Overrides, ScopeBucket AlreadyCompact,
        ScopeBucket ConvertedEarlier);
    private static readonly SeriesFacts NoSeries = new(PageConversionOverride.Default, null, []);
    public static async Task<Dictionary<int, SeriesFacts>> SeriesFactsAsync(MakiDbContext db, IReadOnlyCollection<int>? seriesIds, CancellationToken ct) {
        var series = db.Series.IgnoreQueryFilters().AsNoTracking();
        var tagged = from link in db.SeriesTags.IgnoreQueryFilters()
            join tag in db.Tags.IgnoreQueryFilters() on link.TagId equals tag.Id
            select new { link.SeriesId, tag.Label };
        if (seriesIds is not null) {
            series = series.Where(s => seriesIds.Contains(s.Id));
            tagged = tagged.Where(t => seriesIds.Contains(t.SeriesId));
        }
        var tags = (await tagged.ToListAsync(ct)).ToLookup(t => t.SeriesId, t => t.Label);
        var rows = await series.Select(s => new { s.Id, s.PageConversion, s.Type }).ToListAsync(ct);
        return rows.ToDictionary(s => s.Id, s => new SeriesFacts(s.PageConversion, s.Type, tags[s.Id].ToList()));
    }

    public static async Task<SeriesFacts> SeriesFactsAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        (await SeriesFactsAsync(db, [seriesId], ct)).GetValueOrDefault(seriesId, NoSeries);
    public static PlanCandidate Candidate(FileFacts file, SeriesFacts series) => new(
        series.Override, series.Type, series.Tags, file.Tier, file.SourceName, file.ImageFormat, file.Size,
        file.PageCount, file.MedianWidth, file.MedianHeight);
    public static PlanCandidate Candidate(ChapterFile file, SeriesFacts series) => Candidate(
        new FileFacts(file.Id, file.SeriesId, file.Tier, file.SourceName, file.ImageFormat, file.Size, file.PageCount,
            file.MedianWidth, file.MedianHeight), series);
    public Task<int> RecheckAsync(PageConversionPlan? plan, int? seriesId, CancellationToken ct) =>
        RecheckAsync(plan, seriesId is { } only ? db.ChapterFiles.Where(f => f.SeriesId == only) : null, ct);
    public Task<int> RecheckFileAsync(PageConversionPlan? plan, int fileId, CancellationToken ct) =>
        RecheckAsync(plan, db.ChapterFiles.Where(f => f.Id == fileId), ct);
    private async Task<int> RecheckAsync(PageConversionPlan? plan, IQueryable<ChapterFile>? scoped, CancellationToken ct) {
        if (plan is null) return 0;
        var splits = plan.SplitHeight is not null;
        var query = (scoped ?? db.ChapterFiles).IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.ConversionCheckedAtUtc != null && (splits || f.OriginalImageFormat == null) &&
                        f.CheckedWith != PlanAction.HardSkipName && f.CheckedWith != PlanAction.UndoneName);
        var rows = await query
            .Select(
        f => new { f.Id, f.SeriesId, f.Tier, f.SourceName, f.ImageFormat, f.Size, f.PageCount, f.MedianWidth, f.MedianHeight, f.CheckedWith, Converted = f.OriginalImageFormat != null})
            .ToListAsync(ct);
        if (rows.Count == 0) return 0;
        var series = await SeriesFactsAsync(db, scoped is null ? null : rows.Select(r => r.SeriesId).Distinct().ToList(), ct);
        var stale = rows
            .Where(r => {
                var candidate = Candidate(
                    new FileFacts(r.Id, r.SeriesId, r.Tier, r.SourceName, r.ImageFormat, r.Size, r.PageCount, r.MedianWidth, r.MedianHeight),
                    series.GetValueOrDefault(r.SeriesId, NoSeries));
                return r.Converted
                    ? plan.ResolveConverted(candidate) is PlanAction.Convert { Settings.SplitHeight: var height } &&
                      PageConversionSettings.Parse(r.CheckedWith)?.SplitHeight != height
                    : r.CheckedWith is null || plan.Resolve(candidate).Name != r.CheckedWith;
            })
            .Select(r => r.Id)
            .ToList();
        foreach (var chunk in stale.Chunk(500))
            await db.ChapterFiles.IgnoreQueryFilters()
                .Where(f => chunk.Contains(f.Id) && f.ConversionCheckedAtUtc != null && (splits || f.OriginalImageFormat == null) && f.CheckedWith != PlanAction.UndoneName)
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.ConversionCheckedAtUtc, (DateTime?)null).SetProperty(f => f.CheckedWith, (string?)null), ct);
        return stale.Count;
    }

    public sealed record ScopeFile(
        int Id, int SeriesId, string RelativePath, string Root, QualityTier Tier, string SourceName, string? ImageFormat,
        long Size, int? PageCount, int? MedianWidth, int? MedianHeight, string? OriginalImageFormat, string? CheckedWith,
        long ConversionSavedBytes, bool PendingImport, DateTime? ConversionCheckedAtUtc) {
        public FileFacts Facts => new(Id, SeriesId, Tier, SourceName, ImageFormat, Size, PageCount, MedianWidth, MedianHeight);
    }

    public enum Place { ConvertedEarlier, Override, AlreadyCompact, Rule, Default }
    public sealed record Placement(Place Place, int Rule, PlanAction? Action);
    public async Task<List<ScopeFile>> ScopeFilesAsync(CancellationToken ct) {
        var rows = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.RelativePath.ToLower().EndsWith(".cbz") || f.RelativePath.ToLower().EndsWith(".zip"))
            .Select(
        f => new { f.Id, f.SeriesId, f.RelativePath, f.Tier, f.SourceName, f.ImageFormat, f.Size, f.PageCount, f.MedianWidth, f.MedianHeight, f.OriginalImageFormat, f.CheckedWith, f.ConversionSavedBytes, f.ConversionCheckedAtUtc, PendingImport = db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.PendingImportLink != PendingImportLink.None), Root = db.Series.IgnoreQueryFilters().Where(s => s.Id == f.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault()})
            .ToListAsync(ct);
        return rows.Where(r => r.Root is not null && LibraryPaths.Resolve(r.Root, r.RelativePath) is not null)
            .Select(
            r => new ScopeFile(
            r.Id, r.SeriesId, r.RelativePath, r.Root!, r.Tier, r.SourceName, r.ImageFormat, r.Size, r.PageCount, r.MedianWidth,
            r.MedianHeight, r.OriginalImageFormat, r.CheckedWith, r.ConversionSavedBytes, r.PendingImport,
            r.ConversionCheckedAtUtc))
            .ToList();
    }

    public static Placement Classify(PageConversionPlan plan, List<PlanRule> rules, ScopeFile file, SeriesFacts? series) {
        if (file.OriginalImageFormat is not null) return new Placement(Place.ConvertedEarlier, -1, null);
        var candidate = Candidate(file.Facts, series ?? NoSeries);
        var action = plan.Resolve(candidate);
        return action switch {
            PlanAction.Skip { Reason: "override" } or PlanAction.Convert { Source: "override" } =>
                new Placement(Place.Override, -1, action),
            PlanAction.Skip { Reason: "alreadycompact" } or PlanAction.Convert { Source: "split" } =>
                new Placement(Place.AlreadyCompact, -1, action),
            PlanAction.Skip { Reason: "rule" } or PlanAction.Convert { Source: "rule" } =>
                new Placement(Place.Rule, rules.IndexOf(plan.MatchingRule(candidate)!), action),
            _ => new Placement(Place.Default, -1, action)
        };
    }

    public async Task<Scope> ScopeAsync(PageConversionPlan plan, CancellationToken ct) {
        var rows = await ScopeFilesAsync(ct);
        var series = await SeriesFactsAsync(db, null, ct);
        var rules = plan.Rules.OrderBy(r => r.Order).ToList();
        var perRule = new (int Files, long Bytes)[rules.Count];
        (int Files, long Bytes) fallthrough = default, overrides = default, compact = default, converted = default;
        foreach (var row in rows.Where(r => !r.PendingImport)) {
            var placement = Classify(plan, rules, row, series.GetValueOrDefault(row.SeriesId));
            switch (placement.Place) {
                case Place.ConvertedEarlier: Add(ref converted, row.Size); break;
                case Place.Override: Add(ref overrides, row.Size); break;
                case Place.AlreadyCompact: Add(ref compact, row.Size); break;
                case Place.Rule: Add(ref perRule[placement.Rule], row.Size); break;
                default: Add(ref fallthrough, row.Size); break;
            }
        }
        return new Scope([.. perRule.Select(Bucket)], Bucket(fallthrough), Bucket(overrides), Bucket(compact), Bucket(converted));
        static void Add(ref (int Files, long Bytes) bucket, long bytes) => bucket = (bucket.Files + 1, bucket.Bytes + bytes);
        static ScopeBucket Bucket((int Files, long Bytes) bucket) => new(bucket.Files, bucket.Bytes);
    }
}

namespace Maki.Api.Services;

public class HiddenContentService(IUserSettings userSettings, VectorIndexCache vectorIndex, CatalogueIndexCache catalogueIndex, MangaBakaLocalStore store) {
    private IReadOnlyList<CatalogueTerm>? _terms;
    private bool _loaded;
    public async Task<IReadOnlyList<CatalogueTerm>?> TermsAsync(CancellationToken ct = default) {
        if (!_loaded) {
            _terms = HiddenContentSpec.Parse(await userSettings.GetAsync(SettingKeys.DiscoverHidden, ct)).Terms;
            _loaded = true;
        }
        return _terms;
    }

    public async Task<RecommendationFilters> ApplyAsync(RecommendationFilters filters, CancellationToken ct = default) =>
        await ResolveCreditsAsync(filters with { Hidden = await TermsAsync(ct) }, ct);
    public async Task<RecommendationFilters> ResolveCreditsAsync(RecommendationFilters filters, CancellationToken ct = default) {
        if (filters.Credits is not { Count: > 0 }) return CreditFilter.Resolve(filters, null, 0);
        var catalogue = await catalogueIndex.GetAsync(ct);
        return CreditFilter.Resolve(filters, catalogue?.Credits, CatalogueOptions.Default.CreditResolveMaxDistance);
    }

    public async Task<RecommendationFilters> ScopeAsync(RecommendationFilters? filters, string? maxContentRating, CancellationToken ct = default) {
        var scoped = Sanitize(filters) with {
            ContentRatings = filters?.ContentRatings is { Count: > 0 } requested ? ContentRating.Clamp(requested, maxContentRating) : ContentRating.Allowed(maxContentRating)};
        return await ApplyAsync(scoped, ct);
    }

    public static RecommendationFilters Sanitize(RecommendationFilters? filters) =>
        (filters ?? RecommendationFilters.None) with {
        Rules = CatalogueRules.Normalize(filters?.Rules), Hidden = null, Credits = CatalogueCredits.Normalize(filters?.Credits),
        CreditIds = null};
    public async Task<bool> HasTermsAsync(CancellationToken ct = default) => await TermsAsync(ct) is { Count: > 0 };
    public async Task<Func<long, bool>?> PredicateAsync(IEnumerable<long> candidates, CancellationToken ct = default) {
        if (await TermsAsync(ct) is not { Count: > 0 } terms) return null;
        var ids = candidates as IReadOnlyCollection<long> ?? candidates.ToList();
        if (vectorIndex.TryGetLoaded() is { } index) {
            // The index leaves out unrated titles and novels, which relations carry; those are read from the
            // dump, or a hidden one would read as allowed only while the index happens to be loaded.
            var unindexed = ids.Where(id => !index.TryGetRow(id, out _)).ToList();
            HashSet<long> hiddenUnindexed = unindexed.Count == 0 ? [] : await store.GetHiddenIdsAsync(unindexed, terms, ct);
            var plan = index.Plan(new RecommendationFilters(Hidden: terms));
            return id => index.TryGetRow(id, out var row) ? !index.Matches(row, plan) : hiddenUnindexed.Contains(id);
        }
        var hidden = await store.GetHiddenIdsAsync(ids.ToList(), terms, ct);
        return hidden.Contains;
    }

    public Task<Func<long, bool>?> PredicateAsync(IEnumerable<MangaBakaRecommendation> candidates, CancellationToken ct = default) =>
        PredicateAsync(Ids(candidates), ct);
    private static IEnumerable<long> Ids(IEnumerable<MangaBakaRecommendation> items) {
        foreach (var item in items)
            if (long.TryParse(item.ProviderId, out var id)) yield return id;
    }

    public static IReadOnlyList<MangaBakaRecommendation> Without(IReadOnlyList<MangaBakaRecommendation> items, Func<long, bool>? hidden) =>
        hidden is null ? items : items.Where(x => !long.TryParse(x.ProviderId, out var id) || !hidden(id)).ToList();
}

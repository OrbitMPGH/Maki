namespace Maki.Metadata.Catalogue;

public sealed record CatalogueOptions
{
    public static readonly CatalogueOptions Default = new();
    public FuzzyOptions Fuzzy { get; init; } = FuzzyOptions.Default;
    public int CreditResolveMaxDistance { get; init; } = 1;
    public int CreditSqlIdCap { get; init; } = 5000;
}

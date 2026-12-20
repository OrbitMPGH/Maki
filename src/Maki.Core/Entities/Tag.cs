namespace Maki.Core.Entities;

public class Tag {
    public int Id { get; set; }
    public string Label { get; set; } = string.Empty;
    public string Color { get; set; } = "blue";
    public List<Series> Series { get; set; } = [];
}

public class SeriesTag {
    public int SeriesId { get; set; }
    public int TagId { get; set; }
}

public class SavedFilter : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Spec { get; set; } = "{}";
    public int SortOrder { get; set; }
    public DateTime Created { get; set; }
    public bool IsDefault { get; set; }
    public string Scope { get; set; } = LibraryScope;
    public const string LibraryScope = "library";
    public const string DiscoverScope = "discover";
    public const string HomeRailScope = Configuration.CustomRailPlacements.HomeScope;
    public const string DiscoverRailScope = Configuration.CustomRailPlacements.DiscoverScope;
}

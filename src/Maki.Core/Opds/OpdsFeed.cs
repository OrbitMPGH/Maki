namespace Maki.Core.Opds;

public enum OpdsFeedKind { Navigation, Acquisition }
public record OpdsLink(string Rel, string Href, string Type, string? Title = null, long? Length = null);
public record OpdsPseStream(string HrefTemplate, int Count, int? LastRead, DateTime? LastReadDate);

public record OpdsEntry(
    string Id, string Title, DateTime Updated, string? Content = null, string? Author = null,
    IReadOnlyList<OpdsLink>? Links = null, OpdsPseStream? Stream = null, IReadOnlyList<string>? Categories = null);

public record OpdsFeed(
    string Id, string Title, DateTime Updated, OpdsFeedKind Kind, IReadOnlyList<OpdsLink> Links, IReadOnlyList<OpdsEntry> Entries,
    int? TotalResults = null, int? ItemsPerPage = null, int? StartIndex = null);

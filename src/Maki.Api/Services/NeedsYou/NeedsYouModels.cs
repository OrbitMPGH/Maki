using Maki.Core.Security;

namespace Maki.Api.Services.NeedsYou;

public static class NeedsYouArea
{
    public const string Activity = "activity";
    public const string Import = "import";
    public const string Requests = "requests";
    public const string Health = "health";
    public const string Scrobble = "scrobble";
}

public static class NeedsYouSeverity
{
    /// <summary>Other work waits for it.</summary>
    public const string Blocked = "blocked";

    public const string Attention = "attention";

    /// <summary>Clears by itself. Only an area's own list has it: it counts for no badge.</summary>
    public const string Waiting = "waiting";
}

/// <summary>A series, or a title with no series in the library behind it (a request, a tracker's own entry).</summary>
public record NeedsYouExample(int? SeriesId, string Title, string? CoverUrl);

/// <param name="Code">
/// What to do: a call the API has (<c>queue.retry</c>), or <see cref="Open"/> with a <c>path</c> in <paramref name="Args"/>.
/// </param>
/// <param name="Permission">The <see cref="MakiPermission"/> the call or the place takes.</param>
public record NeedsYouAction(string Code, IReadOnlyDictionary<string, object?> Args, string Permission)
{
    public const string Open = "open";
}

/// <summary>One cause that stays stuck until a person acts. Codes and facts only: the client words it.</summary>
/// <param name="Id">The same for as long as the cause is the same.</param>
/// <param name="Count">How many things wait for it.</param>
/// <param name="Since">Null when the app does not store when it started.</param>
/// <param name="Detail">Text already stored about it (a source's own message), never composed here.</param>
/// <param name="Actions">One or two, the main one first, each checked for this caller. Empty only with <paramref name="RetryAt"/>.</param>
/// <param name="RetryAt">When Maki tries again by itself. Only from the activity list, never in the summary.</param>
public record NeedsYouEntry(
    string Id, string Kind, string Area, string Severity, int Count, DateTime? Since,
    IReadOnlyList<NeedsYouExample> Examples, IReadOnlyDictionary<string, object?> Facts, string? Detail,
    IReadOnlyList<NeedsYouAction> Actions, DateTime? RetryAt = null);

/// <param name="Health">How many of them the Health page lists, for the badge on its menu item.</param>
/// <param name="HealthBlocked">Whether other work waits for one of those.</param>
public record NeedsYouSummary(int Count, NeedsYouEntry? Worst, int Health = 0, bool HealthBlocked = false);

/// <summary>An action before the caller's permissions are looked at.</summary>
/// <param name="Permission">Set only when it takes something else than the collector's own permission.</param>
internal sealed record NeedsYouStep(string Code, Dictionary<string, object?> Args, MakiPermission? Permission = null)
{
    public static NeedsYouStep Open(string path, MakiPermission? permission = null) =>
        new(NeedsYouAction.Open, new() { ["path"] = path }, permission);
}

/// <summary>What a collector found, before its examples are read.</summary>
internal sealed record NeedsYouFinding(string Id, int Count, params NeedsYouStep[] Actions)
{
    public string Severity { get; init; } = NeedsYouSeverity.Attention;
    public DateTime? Since { get; init; }
    public string? Detail { get; init; }
    public Dictionary<string, object?> Facts { get; init; } = [];
    public DateTime? RetryAt { get; init; }

    /// <summary>Series to name, best first. One the caller may not see is left out.</summary>
    public IReadOnlyList<int> SeriesIds { get; init; } = [];

    /// <summary>Reads <see cref="SeriesIds"/> when that costs a query of its own, only for an entry that is sent.</summary>
    public Func<CancellationToken, Task<List<int>>>? LoadSeriesIds { get; init; }

    /// <summary>Examples with no series to look up, used as they are.</summary>
    public IReadOnlyList<NeedsYouExample> Examples { get; init; } = [];

    public static NeedsYouFinding ToOpen(string id, int count, string path) =>
        new(id, count, NeedsYouStep.Open(path));
}

/// <summary>
/// One kind of stuck thing. It says what it takes to fix it, and is not asked at all for a caller without that
/// permission. It reads what the app already knows: no disk, no network.
/// </summary>
internal interface INeedsYouCollector
{
    string Kind { get; }
    string Area { get; }

    /// <summary>A second page that lists it too. Its entries keep <see cref="Area"/>.</summary>
    string? AlsoIn => null;

    MakiPermission Permission { get; }
    Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct);
}

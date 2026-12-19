using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Core.Configuration;

namespace Maki.Api.Services;

public sealed record DownloadPauseEntry(DateTime? Until);

public sealed record DownloadPauseState(DownloadPauseEntry? All,
    IReadOnlyDictionary<string, DownloadPauseEntry> Sources,
    IReadOnlyDictionary<int, DownloadPauseEntry>? Series = null)
{
    private static readonly IReadOnlyDictionary<int, DownloadPauseEntry> NoSeries = new Dictionary<int, DownloadPauseEntry>();

    public static readonly DownloadPauseState None = new(null, new Dictionary<string, DownloadPauseEntry>(), NoSeries);

    [JsonIgnore]
    public IReadOnlyDictionary<int, DownloadPauseEntry> PausedSeries => Series ?? NoSeries;

    [JsonIgnore]
    public bool IsEmpty => All is null && Sources.Count == 0 && PausedSeries.Count == 0;

    private static bool Lapsed(DownloadPauseEntry entry, DateTime now) => entry.Until is { } until && until <= now;

    public bool HasLapsed(DateTime now) =>
        (All is { } all && Lapsed(all, now)) || Sources.Values.Any(e => Lapsed(e, now)) ||
        PausedSeries.Values.Any(e => Lapsed(e, now));

    public DownloadPauseState WithoutLapsed(DateTime now) =>
        !HasLapsed(now)
            ? this
            : new DownloadPauseState(
                All is { } all && !Lapsed(all, now) ? all : null,
                Sources.Where(pair => !Lapsed(pair.Value, now)).ToDictionary(pair => pair.Key, pair => pair.Value),
                PausedSeries.Where(pair => !Lapsed(pair.Value, now)).ToDictionary(pair => pair.Key, pair => pair.Value));
}

public class DownloadPauseService(IAppSettings settings, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Parsed(string? Raw, DownloadPauseState State);

    private readonly SemaphoreSlim _write = new(1, 1);
    private volatile Parsed _parsed = new(null, DownloadPauseState.None);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<DownloadPauseState> ActiveAsync(CancellationToken ct = default) =>
        (await LoadAsync(ct)).WithoutLapsed(Now);

    public async Task<DownloadPauseState> PauseAsync(string? source, DateTime? until, CancellationToken ct = default)
    {
        await _write.WaitAsync(ct);
        try
        {
            var state = (await LoadAsync(ct)).WithoutLapsed(Now);
            var entry = new DownloadPauseEntry(until);
            state = source is null
                ? state with { All = entry }
                : state with { Sources = new Dictionary<string, DownloadPauseEntry>(state.Sources) { [source] = entry } };
            await SaveAsync(state, ct);
            return state;
        }
        finally
        {
            _write.Release();
        }
    }

    public Task<DownloadPauseState> PauseSeriesAsync(int seriesId, DateTime? until, CancellationToken ct = default) =>
        ChangeSeriesAsync(seriesId, new DownloadPauseEntry(until), ct);

    public Task<DownloadPauseState> ResumeSeriesAsync(int seriesId, CancellationToken ct = default) =>
        ChangeSeriesAsync(seriesId, null, ct);

    private async Task<DownloadPauseState> ChangeSeriesAsync(int seriesId, DownloadPauseEntry? entry, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            var state = (await LoadAsync(ct)).WithoutLapsed(Now);
            var series = new Dictionary<int, DownloadPauseEntry>(state.PausedSeries);
            if (entry is null) series.Remove(seriesId);
            else series[seriesId] = entry;
            state = state with { Series = series };
            await SaveAsync(state, ct);
            return state;
        }
        finally
        {
            _write.Release();
        }
    }

    public async Task<DownloadPauseState> ResumeAsync(string? source, CancellationToken ct = default)
    {
        await _write.WaitAsync(ct);
        try
        {
            var state = (await LoadAsync(ct)).WithoutLapsed(Now);
            state = source is null
                ? state with { All = null }
                : state with { Sources = state.Sources.Where(pair => pair.Key != source).ToDictionary(pair => pair.Key, pair => pair.Value) };
            await SaveAsync(state, ct);
            return state;
        }
        finally
        {
            _write.Release();
        }
    }

    public async Task<bool> ExpireAsync(CancellationToken ct = default)
    {
        if (!(await LoadAsync(ct)).HasLapsed(Now)) return false;

        await _write.WaitAsync(ct);
        try
        {
            var stored = await LoadAsync(ct);
            if (!stored.HasLapsed(Now)) return false;

            await SaveAsync(stored.WithoutLapsed(Now), ct);
            return true;
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task<DownloadPauseState> LoadAsync(CancellationToken ct)
    {
        var raw = await settings.GetAsync(SettingKeys.DownloadPause, ct);
        var cached = _parsed;
        if (cached.Raw == raw) return cached.State;

        var state = Parse(raw);
        _parsed = new Parsed(raw, state);
        return state;
    }

    private static DownloadPauseState Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DownloadPauseState.None;

        try
        {
            var state = JsonSerializer.Deserialize<DownloadPauseState>(raw, Json);
            return state is null
                ? DownloadPauseState.None
                : state with { Sources = state.Sources ?? DownloadPauseState.None.Sources, Series = state.PausedSeries };
        }
        catch (JsonException)
        {
            return DownloadPauseState.None;
        }
    }

    private async Task SaveAsync(DownloadPauseState state, CancellationToken ct)
    {
        var raw = state.IsEmpty ? null : JsonSerializer.Serialize(state, Json);
        await settings.SetAsync(SettingKeys.DownloadPause, raw, ct);
        _parsed = new Parsed(raw, state);
    }
}

namespace Maki.Api.Services;

public class AnimeSignalSources(ScrobbleService scrobbler, IUserSettingsStore userSettings) {
    public virtual async Task<IReadOnlyList<IAnimeListSource>> ConnectedAsync(int userId, CancellationToken ct = default) =>
        (await scrobbler.ActiveTrackersAsync(userId, ct)).OfType<IAnimeListSource>().ToList();
    public virtual async Task<IReadOnlyList<IAnimeListSource>> EnabledAsync(int userId, CancellationToken ct = default) {
        var sources = await ConnectedAsync(userId, ct);
        var allowed = new List<IAnimeListSource>();
        foreach (var source in sources)
            if (await EnabledForAsync(userId, NameOf(source), ct)) allowed.Add(source);
        return allowed;
    }

    public virtual async Task<bool> EnabledForAsync(int userId, string service, CancellationToken ct = default) =>
        await userSettings.GetAsync(userId, SettingKeys.RecommendationsAnimeSignalsSourceKey(service), ct) != "false";
    public static string NameOf(IAnimeListSource source) => ((IScrobbleTracker)source).Name;
}

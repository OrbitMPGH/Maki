namespace Maki.Api.Tests;
internal sealed class InertKavitaPusher : KavitaProgressPusher {
    private InertKavitaPusher(IServiceScopeFactory scopeFactory, SettingsService settings) : base(scopeFactory, settings, new UserSettingsStoreService(scopeFactory), new KavitaUserResolver(scopeFactory, settings), null!, NullLogger<KavitaProgressPusher>.Instance) {
    }
    public static InertKavitaPusher For(IServiceScopeFactory scopeFactory) => new(scopeFactory, new SettingsService(scopeFactory));
    public List<(int SeriesId, decimal? Number)> Pushes { get; } = [];
    public override void QueuePush(int userId, int seriesId, decimal? chapterNumber) {
        lock (Pushes) { Pushes.Add((seriesId, chapterNumber)); }
    }
}

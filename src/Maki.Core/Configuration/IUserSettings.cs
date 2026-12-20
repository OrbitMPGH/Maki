namespace Maki.Core.Configuration;

public interface IUserSettings {
    int UserId { get; }
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default);
    Task SetAsync(string key, string? value, CancellationToken ct = default);
}

public interface IUserSettingsStore {
    Task<string?> GetAsync(int userId, string key, CancellationToken ct = default);
    Task SetAsync(int userId, string key, string? value, CancellationToken ct = default);
}

public static class UserSettingKeys {
    public static readonly string[] Fixed =
    [
        SettingKeys.ReaderPrefs, SettingKeys.ReaderPushToKavita, SettingKeys.ReaderPullFromKavita, SettingKeys.UiStartPage,
        SettingKeys.UiHomeSections, SettingKeys.UiDiscoverSections, SettingKeys.UiSeriesSections, SettingKeys.UiTitleLanguage,
        SettingKeys.UiLanguage, SettingKeys.UiLanguageAnnouncement, SettingKeys.UiAppearanceAnnouncement, SettingKeys.UiShortcuts,
        SettingKeys.RecommendationsDefaults, SettingKeys.DiscoverSearchDefaults, SettingKeys.DiscoverHidden,
        SettingKeys.DiscoverFollowing, SettingKeys.OpdsEnabled, SettingKeys.OpdsTrackProgress, SettingKeys.KomgaEnabled,
        SettingKeys.ScrobblePlanToRead, SettingKeys.ScrobbleMangaBakaToken, SettingKeys.ScrobbleKitsuEmail,
        SettingKeys.ScrobbleKitsuPassword, SettingKeys.ScrobbleMangaUpdatesUsername, SettingKeys.ScrobbleMangaUpdatesPassword,
        SettingKeys.UserTimeZone, SettingKeys.UserGamification, SettingKeys.RatingPrompts, SettingKeys.RatingPromptsVolumes,
        SettingKeys.RatingPrecision, SettingKeys.RatingCategories, SettingKeys.ReadingAutoHoldDays,
        SettingKeys.ReadingAutoDropDays, SettingKeys.NotificationsInbox, SettingKeys.NotificationsPush,
        SettingKeys.ProgressLastNotifiedLevel, SettingKeys.ImportListPrefs];
    public static bool IsPerUser(string key) =>
        Fixed.Contains(key) || key.StartsWith(SettingKeys.ImportListLastRunPrefix, StringComparison.Ordinal) ||
        (key.StartsWith("scrobble.", StringComparison.Ordinal) &&
         (key.EndsWith(".reading", StringComparison.Ordinal) || key.EndsWith(".ratings", StringComparison.Ordinal) ||
          key.EndsWith(".sofar", StringComparison.Ordinal)));
}

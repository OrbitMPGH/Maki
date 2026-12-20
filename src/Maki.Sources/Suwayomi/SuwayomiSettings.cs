namespace Maki.Sources.Suwayomi;

public enum SuwayomiAuthMode { None, Basic, UiLogin }
public sealed record SuwayomiConnection(Uri BaseUri, SuwayomiAuthMode AuthMode, string? Username, string? Password) {
    public Uri GraphQlUri => Resolve("/api/graphql");

    public Uri Resolve(string path) =>
        path.StartsWith('/')
            ? new Uri(BaseUri.GetLeftPart(UriPartial.Authority) + BaseUri.AbsolutePath.TrimEnd('/') + path)
            : throw new InvalidOperationException($"Suwayomi returned '{path}' where a server-relative path was expected");
    public bool IsSameOrigin(Uri uri) =>
        uri.IsAbsoluteUri && EqI(uri.Scheme, BaseUri.Scheme) &&
        EqI(uri.IdnHost, BaseUri.IdnHost) &&
        uri.Port == BaseUri.Port;
    public override string ToString() => $"{BaseUri} ({AuthMode})";
}

public sealed record SuwayomiStoredSource(
    string Id, string Name, string DisplayName, string Lang,
    string? ChapterLanguage = null, string? ContentWarning = null, bool IsNsfw = false, bool Missing = false) {
    public static bool IsMixedLanguage(string lang) =>
        lang.Equals("all", OrdinalIgnoreCase) ||
        lang.Equals("multi", OrdinalIgnoreCase) ||
        lang.Equals("other", OrdinalIgnoreCase);
    [JsonIgnore]
    public string? EffectiveChapterLanguage =>
        SourceHelp.NonEmpty(ChapterLanguage) ?? (IsMixedLanguage(Lang) ? null : SourceHelp.NonEmpty(Lang));
    [JsonIgnore]
    public bool HasValidId => Id.Length is > 0 and <= 20 && Id.All(char.IsAsciiDigit);
}

public sealed class SuwayomiSettings(IAppSettings settings) {
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<SuwayomiConnection?> GetAsync(CancellationToken ct = default) {
        if (!TryParseBaseUri(await settings.GetAsync(SettingKeys.SuwayomiUrl, ct), out var baseUri)) return null;
        return new SuwayomiConnection(
            baseUri, ParseAuthMode(await settings.GetAsync(SettingKeys.SuwayomiAuthMode, ct)),
            await settings.GetAsync(SettingKeys.SuwayomiUsername, ct), await settings.GetAsync(SettingKeys.SuwayomiPassword, ct));
    }

    public async Task<IReadOnlyList<SuwayomiStoredSource>> StoredAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.SuwayomiSources, ct) is { } raw && !Blank(raw)
            ? JsonSerializer.Deserialize<List<SuwayomiStoredSource>>(raw, Json) ?? []
            : [];
    public static string Serialize(IEnumerable<SuwayomiStoredSource> sources) => JsonSerializer.Serialize(sources, Json);
    public static bool TryParseBaseUri(string? url, out Uri baseUri) {
        baseUri = null!;
        if (Blank(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https") ||
            !Empty(parsed.Query) || !Empty(parsed.Fragment) || !Empty(parsed.UserInfo))
            return false;
        baseUri = new Uri(parsed.GetLeftPart(UriPartial.Authority) + parsed.AbsolutePath.TrimEnd('/'));
        return true;
    }

    public static SuwayomiAuthMode ParseAuthMode(string? value) => value?.Trim().ToLowerInvariant() switch {
        "basic" => SuwayomiAuthMode.Basic,
        "uilogin" => SuwayomiAuthMode.UiLogin,
        _ => SuwayomiAuthMode.None
    };
}

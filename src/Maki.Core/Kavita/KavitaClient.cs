using System.Text.Json.Nodes;

namespace Maki.Core.Kavita;

public class KavitaClient(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "kavita";

    public record KavitaSeries(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("folderPath")] string? FolderPath,
        [property: JsonPropertyName("lowestFolderPath")] string? LowestFolderPath,
        [property: JsonPropertyName("coverImageLocked")] bool CoverImageLocked);

    public record KavitaLibrary(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name);

    public record KavitaSeriesSummary(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("localizedName")] string? LocalizedName,
        [property: JsonPropertyName("libraryId")] int LibraryId,
        [property: JsonPropertyName("pages")] int Pages,
        [property: JsonPropertyName("pagesRead")] int PagesRead);

    private record AuthResponse([property: JsonPropertyName("token")] string? Token);

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private (string Key, string Token, DateTime FetchedAt)? _token;

    public async Task<bool> PingAsync(string baseUrl, string apiKey, CancellationToken ct = default)
    {
        try
        {
            await GetTokenAsync(baseUrl, apiKey, force: true, ct);
            return true;
        }
        catch { return false; }
    }

    public async Task ScanFolderAsync(string baseUrl, string apiKey, string folderPath, CancellationToken ct = default)
    {
        using var response = await CreateClient(baseUrl).PostAsJsonAsync(
            "api/Library/scan-folder", new { apiKey, folderPath }, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<KavitaSeries?> FindSeriesAsync(
        string baseUrl, string apiKey, IEnumerable<string> seriesNames, string kavitaFolderPath,
        CancellationToken ct = default)
    {
        var filter = new
        {
            statements = seriesNames
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new { comparison = 0 /* Equal */, field = 1 /* SeriesName */, value = name })
                .ToArray(),
            combination = 0 /* Or */,
            limitTo = 0,
            sortOptions = new { sortField = 1, isAscending = true }
        };

        var matches = await PostJsonAsync<List<KavitaSeries>>(baseUrl, apiKey, "api/Series/all-v2", filter, ct) ?? [];
        return matches.FirstOrDefault(s => PathsEqual(s.FolderPath, kavitaFolderPath) || PathsEqual(s.LowestFolderPath, kavitaFolderPath))
            ?? (matches.Count == 1 ? matches[0] : null);
    }

    public async Task<List<KavitaLibrary>> GetLibrariesAsync(string baseUrl, string apiKey, CancellationToken ct = default) =>
        await GetJsonAsync<List<KavitaLibrary>>(baseUrl, apiKey, "api/Library/libraries", ct) ?? [];

    public async Task<List<KavitaSeriesSummary>> GetAllSeriesAsync(string baseUrl, string apiKey, CancellationToken ct = default)
    {
        var filter = new
        {
            statements = Array.Empty<object>(),
            combination = 1,
            limitTo = 0,
            sortOptions = new { sortField = 1, isAscending = true }
        };

        List<KavitaSeriesSummary> all = [];
        const int pageSize = 200;
        const int maxPages = 1000;
        int? previousFirstId = null;
        for (var page = 1; page <= maxPages; page++)
        {
            var batch = await PostJsonAsync<List<KavitaSeriesSummary>>(
                baseUrl, apiKey, $"api/Series/all-v2?PageNumber={page}&PageSize={pageSize}", filter, ct) ?? [];
            // Stop if proxy/server drops paging query params and repeats the previous page.
            if (batch.Count > 0 && batch[0].Id == previousFirstId)
                return all;
            all.AddRange(batch);
            if (batch.Count < pageSize)
                return all;
            previousFirstId = batch[0].Id;
        }
        return all;
    }

    public async Task<List<KavitaProgress.KavitaVolumeDto>> GetVolumesAsync(
        string baseUrl, string apiKey, int kavitaSeriesId, CancellationToken ct = default) =>
        await GetJsonAsync<List<KavitaProgress.KavitaVolumeDto>>(baseUrl, apiKey, $"api/Series/volumes?seriesId={kavitaSeriesId}", ct) ?? [];

    public async Task<KavitaSeriesSummary?> GetSeriesAsync(
        string baseUrl, string apiKey, int kavitaSeriesId, CancellationToken ct = default)
    {
        using var response = await SendAuthedAsync(baseUrl, apiKey, c => c.GetAsync($"api/Series/{kavitaSeriesId}", ct), ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<KavitaSeriesSummary>(cancellationToken: ct);
    }

    public async Task<int?> GetSeriesLibraryIdAsync(string baseUrl, string apiKey, int kavitaSeriesId, CancellationToken ct = default) =>
        (await GetJsonAsync<JsonObject>(baseUrl, apiKey, $"api/Series/{kavitaSeriesId}", ct))?["libraryId"]?.GetValue<int>();

    public Task SaveReadingProgressAsync(
        string baseUrl, string apiKey, int libraryId, int kavitaSeriesId, int volumeId, int chapterId,
        int pageNum, CancellationToken ct = default) =>
        PostAuthedAsync(baseUrl, apiKey, "api/Reader/progress",
            new { libraryId, seriesId = kavitaSeriesId, volumeId, chapterId, pageNum }, ct);

    public async Task<List<string>> GetWebLinksAsync(string baseUrl, string apiKey, int kavitaSeriesId, CancellationToken ct = default)
    {
        var raw = (await GetSeriesMetadataAsync(baseUrl, apiKey, kavitaSeriesId, ct))?["webLinks"]?.GetValue<string>() ?? string.Empty;
        return [.. raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    public Task UploadSeriesCoverAsync(string baseUrl, string apiKey, int kavitaSeriesId, byte[] image, CancellationToken ct = default) =>
        PostAuthedAsync(baseUrl, apiKey, "api/Upload/series",
            new { id = kavitaSeriesId, url = Convert.ToBase64String(image), fileName = string.Empty, lockCover = true }, ct);

    public Task<JsonObject?> GetSeriesMetadataAsync(string baseUrl, string apiKey, int kavitaSeriesId, CancellationToken ct = default) =>
        GetJsonAsync<JsonObject>(baseUrl, apiKey, $"api/Series/metadata?seriesId={kavitaSeriesId}", ct);

    public Task UpdateSeriesMetadataAsync(string baseUrl, string apiKey, JsonObject seriesMetadata, CancellationToken ct = default) =>
        PostAuthedAsync(baseUrl, apiKey, "api/Series/metadata", new JsonObject { ["seriesMetadata"] = seriesMetadata }, ct);

    public Task<string> GetAccessTokenAsync(string baseUrl, string apiKey, bool force, CancellationToken ct = default) =>
        GetTokenAsync(baseUrl, apiKey, force, ct);

    private async Task<T?> GetJsonAsync<T>(string baseUrl, string apiKey, string url, CancellationToken ct)
    {
        using var response = await SendAuthedAsync(baseUrl, apiKey, c => c.GetAsync(url, ct), ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
    }

    private async Task<T?> PostJsonAsync<T>(string baseUrl, string apiKey, string url, object body, CancellationToken ct)
    {
        using var response = await SendAuthedAsync(baseUrl, apiKey, c => c.PostAsJsonAsync(url, body, ct), ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
    }

    private async Task PostAuthedAsync(string baseUrl, string apiKey, string url, object body, CancellationToken ct)
    {
        using var response = await SendAuthedAsync(baseUrl, apiKey, c => c.PostAsJsonAsync(url, body, ct), ct);
        response.EnsureSuccessStatusCode();
    }

    private static bool PathsEqual(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');

    private async Task<HttpResponseMessage> SendAuthedAsync(
        string baseUrl, string apiKey, Func<HttpClient, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        var response = await send(await CreateAuthedClientAsync(baseUrl, apiKey, force: false, ct));
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        response.Dispose();
        return await send(await CreateAuthedClientAsync(baseUrl, apiKey, force: true, ct));
    }

    private async Task<HttpClient> CreateAuthedClientAsync(string baseUrl, string apiKey, bool force, CancellationToken ct)
    {
        var client = CreateClient(baseUrl);
        client.DefaultRequestHeaders.Authorization = new("Bearer", await GetTokenAsync(baseUrl, apiKey, force, ct));
        return client;
    }

    private async Task<string> GetTokenAsync(string baseUrl, string apiKey, bool force, CancellationToken ct)
    {
        var key = $"{baseUrl}|{apiKey}";
        if (CachedToken(key, force) is { } token)
            return token;

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (CachedToken(key, force) is { } raced)
                return raced;

            using var response = await CreateClient(baseUrl).PostAsync(
                $"api/Plugin/authenticate?apiKey={Uri.EscapeDataString(apiKey)}&pluginName=Maki", null, ct);
            response.EnsureSuccessStatusCode();
            var auth = await response.Content.ReadFromJsonAsync<AuthResponse>(cancellationToken: ct);
            if (string.IsNullOrEmpty(auth?.Token))
                throw new InvalidOperationException("Kavita returned no token");

            _token = (key, auth.Token, DateTime.UtcNow);
            return auth.Token;
        }
        finally { _tokenLock.Release(); }
    }

    private string? CachedToken(string key, bool force) =>
        !force && _token is { } c && c.Key == key && DateTime.UtcNow - c.FetchedAt < TimeSpan.FromHours(6) ? c.Token : null;

    private HttpClient CreateClient(string baseUrl)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        return client;
    }
}

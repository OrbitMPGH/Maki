using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Maki.Core.Sources;

namespace Maki.Metadata.MangaBaka;

/// <summary>The volume covers MangaBaka keeps, in every language it has. The dump leaves them out, so this asks the API.</summary>
public sealed partial class MangaBakaVolumeCovers(IHttpClientFactory httpClientFactory) : IVolumeCoverSource
{
    public const string HttpClientName = "mangabaka-covers";

    /// <summary>The most the API gives at once.</summary>
    private const int PageSize = 50;
    private const int MaxPages = 24;

    public async Task<IReadOnlyList<SourceVolumeCover>> ListVolumeCoversAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        var covers = new List<SourceVolumeCover>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await client.GetFromJsonAsync<ImageList>(
                $"v1/series/{Uri.EscapeDataString(sourceSeriesId)}/images?type=volume&limit={PageSize}&page={page}", ct);
            if (response?.Data is not { Count: > 0 } images)
            {
                break;
            }

            covers.AddRange(
                from image in images
                where image.Index is not null && image.Image?.Raw?.Url is not null
                let address = RawAddress().Match(image.Image!.Raw!.Url!)
                where address.Success
                select new SourceVolumeCover(
                    image.Index!.Value.ToString(CultureInfo.InvariantCulture), image.Language ?? "",
                    address.Groups[1].Value.Replace("/", "", StringComparison.Ordinal)));
            if (response.Pagination?.Next is null)
            {
                break;
            }
        }

        return covers;
    }

    /// <summary>
    /// A cover's name is the id its address is made of, so no address from the list is ever requested.
    /// 500 px high, the size Maki shows its covers in on a sharp screen.
    /// </summary>
    public Uri? VolumeCoverUrl(string sourceSeriesId, string fileName)
    {
        if (!FileName().IsMatch(fileName))
        {
            return null;
        }

        var path = $"{string.Join('/', fileName[..8].ToCharArray())}/{fileName[8..12]}/{fileName[12..16]}/{fileName[16..20]}/{fileName[20..]}";
        var raw = Convert.ToBase64String(Encoding.ASCII.GetBytes("https://images.mangabaka.dev/" + path)).TrimEnd('=');
        return new Uri("https://cdn.mangabaka.dev/imgproxy/plain/x250@2/" + raw);
    }

    [GeneratedRegex(@"\Ahttps://images\.mangabaka\.dev/((?:[0-9a-f]/){8}(?:[0-9a-f]{4}/){3}[0-9a-f]{12})\z")]
    private static partial Regex RawAddress();

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")]
    private static partial Regex FileName();

    private sealed record ImageList(IReadOnlyList<SeriesImage>? Data, Paging? Pagination);

    private sealed record Paging(string? Next);

    private sealed record SeriesImage(
        [property: JsonPropertyName("index_numeric")] decimal? Index, string? Language, ImageFiles? Image);

    private sealed record ImageFiles(RawImage? Raw);

    private sealed record RawImage(string? Url);
}

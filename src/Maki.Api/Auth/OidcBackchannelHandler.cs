using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Maki.Api.Auth;

/// <summary>
/// Two differences between providers the OpenID Connect handler does not cover. Cloudflare Access sends its
/// UserInfo with two media types in one Content-Type, which reads as none and fails the sign-in. And the handler
/// only ever sends the client secret in the request body, while a provider may accept it for this client only as
/// HTTP Basic, the default for a client registered with Authelia.
/// </summary>
public sealed class OidcBackchannelHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = request.Method == HttpMethod.Post && request.Content is FormUrlEncodedContent body
            ? QueryHelpers.ParseQuery(await body.ReadAsStringAsync(ct))
            : null;
        var response = await base.SendAsync(request, ct);

        // The provider refuses the client before it looks at the authorization code, so the code is still good.
        if (form is not null && form.TryGetValue("client_id", out var id) && form.TryGetValue("client_secret", out var secret) &&
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest &&
            (await response.Content.ReadAsStringAsync(ct)).Contains("invalid_client", StringComparison.Ordinal))
        {
            using var retry = new HttpRequestMessage(HttpMethod.Post, request.RequestUri)
            {
                Version = request.Version,
                Content = new FormUrlEncodedContent(form.Where(f => f.Key != "client_secret")
                    .SelectMany(f => f.Value.Select(v => KeyValuePair.Create(f.Key, v ?? "")))),
            };
            retry.Headers.Accept.ParseAdd("application/json");
            retry.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
                Encoding.UTF8.GetBytes(WebUtility.UrlEncode(id.ToString()) + ":" + WebUtility.UrlEncode(secret.ToString()))));
            var second = await base.SendAsync(retry, ct);
            if (second.IsSuccessStatusCode)
            {
                response.Dispose();
                response = second;
            }
            else
            {
                second.Dispose();
            }
        }

        if (response.Content.Headers.ContentType is null &&
            response.Content.Headers.TryGetValues("Content-Type", out var raw) &&
            string.Join(",", raw).TrimStart().StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            response.Content.Headers.Remove("Content-Type");
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return response;
    }
}

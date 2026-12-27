using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth.Claims;

namespace Maki.Api.Auth;

/// <summary>
/// Copies one claim from the provider's UserInfo answer onto the sign-in. The handler's own actions cover the
/// name and email claims only, so a provider that keeps groups and <c>email_verified</c> out of the ID token
/// (Authelia does) signed people in without them. A value the ID token already gave is not added twice, and its
/// claims come first, so a single-valued claim is still the token's.
/// </summary>
internal sealed class UserInfoClaimAction(string name) : ClaimAction(name, ClaimValueTypes.String)
{
    public override void Run(JsonElement userData, ClaimsIdentity identity, string issuer)
    {
        if (userData.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in userData.EnumerateObject())
        {
            if (!string.Equals(property.Name, ClaimType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in property.Value.ValueKind == JsonValueKind.Array
                         ? property.Value.EnumerateArray().ToList()
                         : [property.Value])
            {
                var text = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => value.GetRawText(),
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(text) &&
                    !identity.HasClaim(c => string.Equals(c.Type, ClaimType, StringComparison.OrdinalIgnoreCase) && c.Value == text))
                {
                    identity.AddClaim(new Claim(ClaimType, text, ValueType, issuer));
                }
            }
        }
    }
}

using Microsoft.AspNetCore.Mvc.Filters;

namespace Maki.Api.Auth;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class CookieSessionOnlyAttribute : Attribute, IAuthorizationFilter {
    public void OnAuthorization(AuthorizationFilterContext context) {
        var http = context.HttpContext;
        if (http.User.Identity?.IsAuthenticated != true) {
            // The fallback policy answers these with its own 401.
            return;
        }
        if (http.User.Identity.AuthenticationType == IdentityConstants.ApplicationScheme &&
            !http.Request.Headers.ContainsKey(ApiKeyAuthenticationHandler.HeaderName))
            return;
        var localizer = http.RequestServices.GetRequiredService<ILocalizer>();
        const string key = "error.account.sessionRequired";
        context.Result = new ObjectResult(new { code = key, error = localizer.Get(key) }) { StatusCode = StatusCodes.Status403Forbidden };
    }
}

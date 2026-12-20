using Microsoft.AspNetCore.Mvc.Filters;

namespace Maki.Api.Komga;

public sealed class KomgaAuthFilter(KomgaAuthenticator authenticator, MakiDbContext db) : IAsyncActionFilter {
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next) {
        var http = context.HttpContext;
        if (await authenticator.AuthenticateAsync(http, http.RequestAborted) is not { } access) {
            context.Result = new UnauthorizedResult();
            return;
        }
        db.Scope.SetUser(access.UserId, access.AllRootFolders);
        http.Items[typeof(OpdsAccess)] = access;
        await next();
    }
}

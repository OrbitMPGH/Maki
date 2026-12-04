using System.Collections;
using Maki.Api.Auth;
using Maki.Api.Localization;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Services;

/// <summary>
/// Runs read-only controller actions inside isolated DI scopes so composite page-bundle endpoints
/// reuse the exact wire shapes and scoping of the individual endpoints while executing concurrently.
/// </summary>
internal static class ScopedBundleRunner
{
    public static async Task<object?> RunAsync<TController>(
        IServiceScopeFactory scopeFactory,
        HttpContext parentContext,
        ICurrentUser currentUser,
        string resolvedLocale,
        Func<TController, IServiceProvider, Task<IActionResult>> invoke,
        CancellationToken ct)
        where TController : ControllerBase
    {
        using var scope = scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        ConfigureScope(sp, currentUser, resolvedLocale);

        var controller = ActivatorUtilities.CreateInstance<TController>(sp);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = sp,
                User = parentContext.User,
                RequestAborted = ct,
            },
        };

        var result = await invoke(controller, sp);
        return Unwrap(result);
    }

    /// <summary>
    /// Runs a read-only controller action sequentially on the active request scope so lightweight
    /// SQLite reads share one warm <see cref="MakiDbContext"/> instead of opening dozens of scopes.
    /// </summary>
    public static async Task<object?> RunInlineAsync<TController>(
        HttpContext parentContext,
        Func<TController, IServiceProvider, Task<IActionResult>> invoke)
        where TController : ControllerBase
    {
        var sp = parentContext.RequestServices;
        var controller = ActivatorUtilities.CreateInstance<TController>(sp);
        controller.ControllerContext = new ControllerContext { HttpContext = parentContext };
        var result = await invoke(controller, sp);
        return Unwrap(result);
    }

    public static TController CreateInline<TController>(HttpContext parentContext)
        where TController : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<TController>(parentContext.RequestServices);
        controller.ControllerContext = new ControllerContext { HttpContext = parentContext };
        return controller;
    }

    public static object? UnwrapResult(IActionResult result) => Unwrap(result);

    public static async Task<T> RunServiceAsync<T>(
        IServiceScopeFactory scopeFactory,
        ICurrentUser currentUser,
        string resolvedLocale,
        Func<IServiceProvider, Task<T>> invoke)
    {
        using var scope = scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        ConfigureScope(sp, currentUser, resolvedLocale);
        return await invoke(sp);
    }

    private static void ConfigureScope(IServiceProvider sp, ICurrentUser currentUser, string resolvedLocale)
    {
        sp.GetRequiredService<CurrentUserContext>().Set(
            currentUser.UserId,
            currentUser.UserName,
            currentUser.Permissions,
            currentUser.AllRootFolders,
            currentUser.RootFolderIds,
            currentUser.MaxContentRating);
        sp.GetRequiredService<DataScope>().SetUser(currentUser.UserId, currentUser.AllRootFolders);
        sp.GetRequiredService<RequestLocaleContext>().SetRequested(resolvedLocale, null);
    }

    private static object? Unwrap(IActionResult result)
    {
        var value = result switch
        {
            OkObjectResult ok => ok.Value,
            ObjectResult obj when obj.StatusCode is null or (>= 200 and < 300) => obj.Value,
            _ => null,
        };
        // Materialize deferred LINQ sequences before any child DI scope is disposed so serialization
        // cannot enumerate iterators that capture scoped services (e.g. ILocalizer or DbContext).
        if (value is IEnumerable seq and not string and not ICollection and not IDictionary)
        {
            var list = new List<object?>();
            foreach (var item in seq) list.Add(item);
            return list;
        }
        return value;
    }
}

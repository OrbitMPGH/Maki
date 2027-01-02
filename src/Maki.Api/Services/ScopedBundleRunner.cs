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
    private readonly record struct UserSnapshot(
        int UserId,
        string UserName,
        MakiPermission Permissions,
        bool AllRootFolders,
        IReadOnlySet<int> RootFolderIds,
        string MaxContentRating)
    {
        public static UserSnapshot From(ICurrentUser user) =>
            new(user.UserId, user.UserName, user.Permissions, user.AllRootFolders,
                new HashSet<int>(user.RootFolderIds), user.MaxContentRating);
    }

    public static Task<object?> RunAsync<TController>(
        IServiceScopeFactory scopeFactory,
        HttpContext parentContext,
        ICurrentUser currentUser,
        string resolvedLocale,
        Func<TController, IServiceProvider, Task<IActionResult>> invoke,
        CancellationToken ct)
        where TController : ControllerBase
    {
        // Snapshot request-scoped identity before offloading to the thread pool: Microsoft.Data.Sqlite
        // runs queries synchronously on the calling thread, so without Task.Run sibling bundle lanes
        // serialize on the HTTP request thread, and a lane left warming past a soft deadline must not
        // touch the parent HttpContext after the response completes.
        var snapshot = UserSnapshot.From(currentUser);
        var principal = parentContext.User;
        return Task.Run(async () =>
        {
            using var scope = scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;
            ConfigureScope(sp, snapshot, resolvedLocale);

            var controller = ActivatorUtilities.CreateInstance<TController>(sp);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = sp,
                    User = principal,
                    RequestAborted = ct,
                },
            };

            var result = await invoke(controller, sp);
            return Unwrap(result);
        }, ct);
    }

    /// <summary>
    /// A lane's result, or null when it failed, so one lane never fails the whole bundle; the page then
    /// asks for that part on its own.
    /// </summary>
    public static async Task<object?> OrNullAsync(Task<object?> lane, HttpContext context, string name, CancellationToken ct)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ScopedBundleRunner));
        try
        {
            return await lane;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Bundle lane {Lane} failed; the page loads it on its own", name);
            return null;
        }
    }

    /// <summary>Observes faults on a lane left warming in the background past a soft deadline.</summary>
    public static void ObserveFaults(Task task)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                _ = task.Exception;
            }
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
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

    public static Task<T> RunServiceAsync<T>(
        IServiceScopeFactory scopeFactory,
        ICurrentUser currentUser,
        string resolvedLocale,
        Func<IServiceProvider, Task<T>> invoke,
        CancellationToken ct = default)
    {
        var snapshot = UserSnapshot.From(currentUser);
        return Task.Run(async () =>
        {
            using var scope = scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;
            ConfigureScope(sp, snapshot, resolvedLocale);
            return await invoke(sp);
        }, ct);
    }

    private static void ConfigureScope(IServiceProvider sp, UserSnapshot snapshot, string resolvedLocale)
    {
        sp.GetRequiredService<CurrentUserContext>().Set(
            snapshot.UserId,
            snapshot.UserName,
            snapshot.Permissions,
            snapshot.AllRootFolders,
            snapshot.RootFolderIds,
            snapshot.MaxContentRating);
        sp.GetRequiredService<DataScope>().SetUser(snapshot.UserId, snapshot.AllRootFolders, snapshot.RootFolderIds);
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

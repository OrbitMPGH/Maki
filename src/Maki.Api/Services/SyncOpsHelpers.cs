using Maki.Data;

namespace Maki.Api.Services;

internal static class SyncOpsHelpers
{
    public static async Task<T> WithScopedDbAsync<T>(this IServiceScopeFactory scopes, Func<MakiDbContext, Task<T>> action)
    {
        using var scope = scopes.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<MakiDbContext>());
    }

    public static async Task WithScopedDbAsync(this IServiceScopeFactory scopes, Func<MakiDbContext, Task> action)
    {
        using var scope = scopes.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<MakiDbContext>());
    }

    public static async Task<T> WithScopedServiceAsync<TService, T>(this IServiceScopeFactory scopes, Func<TService, Task<T>> action)
        where TService : notnull
    {
        using var scope = scopes.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public static async Task WithScopedServiceAsync<TService>(this IServiceScopeFactory scopes, Func<TService, Task> action)
        where TService : notnull
    {
        using var scope = scopes.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

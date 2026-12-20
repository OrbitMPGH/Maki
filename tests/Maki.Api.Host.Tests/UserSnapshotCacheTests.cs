using System.Data.Common;
using System.Security.Claims;
using Maki.Api.Localization;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
namespace Maki.Api.Host.Tests;
[Collection(ConfigDirCollection.Name)]
public class UserSnapshotCacheTests(ConfigDirCollection.SharedHostFixture shared) {
    [Fact] public async Task Second_request_within_ttl_does_not_query_the_users_table() {
        using var fixture = new TestDb();
        var userId = fixture.SeedUser("reader", MakiPermission.None, allRootFolders: false);
        var counter = new CommandCounter();
        var options = new DbContextOptionsBuilder<MakiDbContext>(fixture.Options).AddInterceptors(counter).Options;
        var cache = new UserSnapshotCache(new MemoryCache(new MemoryCacheOptions()));
        using var services = AuthServices();
        var first = await InvokeAsync(services, () => new MakiDbContext(options), cache, userId);
        True(first.Passed);
        Contains(counter.Commands, c => c.Contains("AspNetUsers"));
        Contains(counter.Commands, c => c.Contains("UserRootFolders"));
        counter.Commands.Clear();
        var second = await InvokeAsync(services, () => new MakiDbContext(options), cache, userId);
        True(second.Passed);
        Equal(userId, second.User.UserId);
        False(second.User.AllRootFolders);
        Empty(counter.Commands);
        await using (var db = fixture.NewContext()) { await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true)); }
        cache.Evict(userId);
        var third = await InvokeAsync(services, () => new MakiDbContext(options), cache, userId);
        False(third.Passed);
        Equal(StatusCodes.Status401Unauthorized, third.StatusCode);
    }
    [Fact] public async Task Disabled_user_is_rejected_on_the_next_request_after_the_admin_disables_it() {
        shared.ResetDatabase();
        var factory = shared.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var cache = factory.Services.GetRequiredService<IUserSnapshotCache>();
        int readerId;
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var reader = new MakiUser { UserName = "snapshot-reader", NormalizedUserName = "SNAPSHOT-READER", Permissions = MakiPermission.None, AllRootFolders = true };
            db.Users.Add(reader);
            await db.SaveChangesAsync();
            readerId = reader.Id;
        }
        await CookieSession.SignInAsync(factory, client, new MakiUser { UserName = "snapshot-admin", Permissions = MakiPermission.Admin, AllRootFolders = true }, "snapshot admin password");
        True((await InvokeInHostAsync(factory, cache, readerId)).Passed);
        NotNull(cache.Get(readerId));
        var disable = await client.PutAsJsonAsync($"/api/v1/users/{readerId}", new { disabled = true });
        Equal(OK, disable.StatusCode);
        Null(cache.Get(readerId));
        var next = await InvokeInHostAsync(factory, cache, readerId);
        False(next.Passed);
        Equal(StatusCodes.Status401Unauthorized, next.StatusCode);
    }
    private static async Task<Outcome> InvokeInHostAsync(WebApplicationFactory<Program> factory, IUserSnapshotCache cache, int userId) {
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var current = sp.GetRequiredService<CurrentUserContext>();
        var passed = false;
        var context = Context(sp, userId);
        await new CurrentUserMiddleware(_ => { passed = true; return CompletedTask; }).InvokeAsync(context, current, sp.GetRequiredService<DataScope>(), sp.GetRequiredService<MakiDbContext>(), sp.GetRequiredService<ILocalizer>(), cache);
        return new Outcome(passed, context.Response.StatusCode, current);
    }
    private static async Task<Outcome> InvokeAsync(ServiceProvider services, Func<MakiDbContext> newContext, IUserSnapshotCache cache, int userId) {
        await using var db = newContext();
        var current = new CurrentUserContext();
        var passed = false;
        var context = Context(services, userId);
        await new CurrentUserMiddleware(_ => { passed = true; return CompletedTask; }).InvokeAsync(context, current, new DataScope(), db, Loc, cache);
        return new Outcome(passed, context.Response.StatusCode, current);
    }
    private static DefaultHttpContext Context(IServiceProvider services, int userId) => new() { RequestServices = services, User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test")) };
    private static ServiceProvider AuthServices() { var services = new ServiceCollection(); services.AddLogging(); services.AddAuthentication().AddCookie(IdentityConstants.ApplicationScheme); return services.BuildServiceProvider(); }
    private sealed record Outcome(bool Passed, int StatusCode, CurrentUserContext User);
    private sealed class CommandCounter : DbCommandInterceptor {
        public List<string> Commands { get; } = [];
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Commands.Add(command.CommandText); return result; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Commands.Add(command.CommandText); return ValueTask.FromResult(result); }
    }
}

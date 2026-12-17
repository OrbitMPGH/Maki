using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Api.Auth;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Maki.Api.Tests;

/// <summary>
/// <c>JsonStringEnumConverter</c> (registered in <c>Program.cs</c>) deserializes an undefined
/// numeric value into an enum without complaint, so a request body of <c>{"scope": 7}</c> becomes a
/// <see cref="UserApiKeyScope"/> that names nothing. <see cref="AccountController.CreateApiKey"/> must
/// still refuse it, the same way it already refuses <see cref="UserApiKeyScope.Opds"/>.
/// </summary>
public class AccountApiKeyScopeTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };

    private static readonly DateTimeOffset Now = new(2026, 7, 30, 0, 0, 0, TimeSpan.Zero);

    private AccountController Controller(int userId, DateTimeOffset? sessionSignedInAt = null)
    {
        var db = _db.NewContext(userId);
        var clock = new StoppedClock(Now);
        return new AccountController(
            new TestLocalizer(), db, BuildUserManager(db), null!, new TestCurrentUser(userId),
            new AuthEventLogger(db, clock), new OidcRuntimeOptions(), clock,
            new UserSnapshotCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())))
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = sessionSignedInAt is { } at
                    ? TestSessions.SignedInAt(at)
                    : new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            },
        };
    }

    private static UserManager<MakiUser> BuildUserManager(MakiDbContext db)
    {
        var store = new UserStore<MakiUser, IdentityRole<int>, MakiDbContext, int>(db);
        return new UserManager<MakiUser>(
            store,
            Options.Create(new IdentityOptions()),
            IdentityTestKit.FastHasher,
            [new UserValidator<MakiUser>()],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            NullLogger<UserManager<MakiUser>>.Instance);
    }

    private static string CodeOf(IActionResult result)
    {
        var body = Assert.IsType<BadRequestObjectResult>(result).Value!;
        return (string)body.GetType().GetProperty("code")!.GetValue(body)!;
    }

    [Fact]
    public async Task An_undefined_numeric_scope_is_rejected()
    {
        var userId = _db.SeedUser("alice");
        var request = JsonSerializer.Deserialize<CreateApiKeyRequest>(
            """{"name":"a script","scope":7}""", WireOptions)!;

        var result = await Controller(userId).CreateApiKey(request, CancellationToken.None);

        Assert.Equal("error.account.invalidScope", CodeOf(result));
    }

    [Fact]
    public async Task The_opds_scope_still_gets_its_own_dedicated_message()
    {
        var userId = _db.SeedUser("alice");
        var request = new CreateApiKeyRequest("a script", UserApiKeyScope.Opds);

        var result = await Controller(userId).CreateApiKey(request, CancellationToken.None);

        Assert.Equal("error.account.opdsKeyOnOpdsCard", CodeOf(result));
    }

    [Fact]
    public async Task An_account_with_a_password_has_to_confirm_it_to_mint_a_key()
    {
        var userId = _db.SeedUser("alice", configure: u =>
            u.PasswordHash = IdentityTestKit.FastHasher.HashPassword(u, "correct horse battery"));
        var request = new CreateApiKeyRequest("a script", UserApiKeyScope.Full);

        var result = await Controller(userId).CreateApiKey(request, CancellationToken.None);

        // A key outlives the session that minted it, so a hijacked session alone must not be enough.
        Assert.Equal("error.account.incorrectPassword", CodeOf(result));
    }

    [Fact]
    public async Task The_full_scope_is_accepted()
    {
        // A passwordless account needs a session that signed in recently.
        var userId = _db.SeedUser("alice");
        var request = new CreateApiKeyRequest("a script", UserApiKeyScope.Full);

        var result = await Controller(userId, Now.AddMinutes(-5)).CreateApiKey(request, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
    }
}

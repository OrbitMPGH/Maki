using System.Security.Claims;
using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Maki.Api.Tests;

/// <summary>
/// Single sign-on: what the settings mean, what a provider's claims are allowed to decide, and which
/// account a subject resolves to. Everything here is a decision about who somebody is or what they
/// may do, so none of it is left to an end-to-end pass against a live provider.
/// </summary>
public class OidcTests
{
    // ---- claims from UserInfo ----

    [Theory]
    [InlineData("""{"email":"other@example.com","email_verified":true}""", false)]
    [InlineData("""{"email":"ADA@example.com","email_verified":true}""", true)]
    [InlineData("""{"email_verified":true}""", true)]
    public async Task UserInfoVerifiesOnlyItsOwnAddress(string userInfo, bool verified)
    {
        using var fixture = new TestDb();
        var actions = new ClaimActionCollection();
        AuthServiceCollectionExtensions.MapUserInfoClaims(actions, await LoadAsync(fixture));
        var identity = new ClaimsIdentity([new Claim("sub", "1"), new Claim("email", "ada@example.com")]);
        using var info = System.Text.Json.JsonDocument.Parse(userInfo);

        foreach (var action in actions)
        {
            action.Run(info.RootElement, identity, "issuer");
        }

        Assert.Equal(verified, OidcClaimMapper.EmailVerified(identity.Claims.ToList()));
    }

    [Fact]
    public void AProviderThatNeverAnsweredIsNotAFailedSignIn()
    {
        Assert.Equal("providerUnreachable", SsoErrorCodes.ForFailure(new InvalidOperationException("", new HttpRequestException("refused"))));
        Assert.Equal(SsoErrorCodes.Fallback, SsoErrorCodes.ForFailure(new HttpRequestException("no", null, System.Net.HttpStatusCode.Unauthorized)));
        Assert.Equal(SsoErrorCodes.Fallback, SsoErrorCodes.ForFailure(null));
    }

    [Fact]
    public async Task ClaimsTheProviderOnlyGivesThroughUserInfoCount()
    {
        using var fixture = new TestDb();
        fixture.SetConfig(
            (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"),
            (SettingKeys.AuthOidcPermissionClaim, "roles"));
        var options = await LoadAsync(fixture);
        var actions = new ClaimActionCollection();
        actions.MapJsonKey("email", "email");
        AuthServiceCollectionExtensions.MapUserInfoClaims(actions, options);
        var identity = new ClaimsIdentity([new Claim("sub", "1"), new Claim("preferred_username", "from-token")]);
        using var info = System.Text.Json.JsonDocument.Parse(
            """{"sub":"1","email":"a@example.com","email_verified":true,"preferred_username":"other","groups":["maki-admins","x"],"roles":"AddSeries"}""");

        foreach (var action in actions)
        {
            action.Run(info.RootElement, identity, "issuer");
        }

        var claims = identity.Claims.ToList();
        Assert.True(OidcClaimMapper.EmailVerified(claims));
        Assert.Equal("from-token", OidcClaimMapper.UserName(options, claims, "1"));
        Assert.Equal(MakiPermission.Admin, OidcClaimMapper.Map(options, claims, MakiPermission.None));
        Assert.Contains(claims, c => c is { Type: "roles", Value: "AddSeries" });
    }

    // ---- settings and their gates ----

    [Fact]
    public async Task SingleSignOnIsNotEnabledUntilItIsAlsoConfigured()
    {
        using var fixture = new TestDb();
        fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true"));

        var options = await LoadAsync(fixture);

        // Switched on with no issuer and no client id. A button here would lead only to a discovery
        // failure the user cannot read.
        Assert.False(options.Enabled);
    }

    [Fact]
    public async Task RequiringSingleSignOnDoesNothingWhileSingleSignOnIsUnusable()
    {
        using var fixture = new TestDb();
        fixture.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcOnly, "true"));

        var options = await LoadAsync(fixture);

        // The failure this prevents: switch both on, get the issuer wrong, and every non-admin is
        // locked out of an instance whose only other way in does not work either.
        Assert.False(options.OidcOnly);
    }

    [Fact]
    public async Task TheAuthorityLosesItsTrailingSlash()
    {
        using var fixture = new TestDb();
        fixture.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com/realms/maki/"),
            (SettingKeys.AuthOidcClientId, "maki"));

        var options = await LoadAsync(fixture);

        // The handler builds the discovery URL by concatenation, and a doubled slash is a 404 on
        // several providers.
        Assert.Equal("https://auth.example.com/realms/maki", options.Authority);
    }

    [Theory]
    [InlineData("profile email", new[] { "profile", "email" })]
    [InlineData("profile, email, groups", new[] { "profile", "email", "groups" })]
    // openid is dropped because the handler adds it unconditionally, and some providers reject a
    // request that lists it twice.
    [InlineData("openid profile", new[] { "profile" })]
    [InlineData("", new[] { "profile", "email" })]
    public void ScopesAcceptEitherSeparatorAndNeverRepeatOpenid(string raw, string[] expected) =>
        Assert.Equal(expected, OidcRuntimeOptions.ParseScopes(raw));

    [Fact]
    public void AClaimRuleWithNoValueMatchesAnyValue()
    {
        var rule = ClaimRule.Parse("groups");

        Assert.NotNull(rule);
        Assert.Equal("groups", rule.Name);
        Assert.Null(rule.Value);
        Assert.True(rule.IsSatisfiedBy([new Claim("groups", "anything")]));
        Assert.False(rule.IsSatisfiedBy([new Claim("roles", "anything")]));
    }

    [Fact]
    public void AClaimRuleSplitsOnTheFirstEqualsOnly()
    {
        // Claim values routinely contain one — a group distinguished name, a URL.
        var rule = ClaimRule.Parse("groups=cn=admins,ou=groups");

        Assert.NotNull(rule);
        Assert.Equal("groups", rule.Name);
        Assert.Equal("cn=admins,ou=groups", rule.Value);
        Assert.True(rule.IsSatisfiedBy([new Claim("groups", "cn=admins,ou=groups")]));
        Assert.False(rule.IsSatisfiedBy([new Claim("groups", "cn=readers,ou=groups")]));
    }

    // ---- claim mapping ----

    [Fact]
    public async Task WithNoClaimMappingConfiguredTheProviderSaysNothingAboutPermissions()
    {
        var options = await OptionsAsync();

        var mapped = OidcClaimMapper.Map(
            options, [new Claim("groups", "Admin")], MakiPermission.UseOpds);

        // The common case: single sign-on replaces the password and Maki's own user list still
        // decides what anyone may do. A "groups" claim full of unrelated values must not move it.
        Assert.Equal(MakiPermission.UseOpds, mapped);
    }

    [Fact]
    public async Task TheAdminClaimGrantsAdminAndNothingElseIsStored()
    {
        var options = await OptionsAsync(
            (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"));

        var mapped = OidcClaimMapper.Map(
            options, [new Claim("groups", "maki-admins")], MakiPermission.None);

        // Admin implies every other permission, so it is stored on its own — the shape the user
        // editor produces and the one MakiPermissions.Grants is written against.
        Assert.Equal(MakiPermission.Admin, mapped);
        Assert.True(mapped.Grants(MakiPermission.DownloadChapters));
    }

    [Fact]
    public async Task ThePermissionClaimCannotGrantAdmin()
    {
        var options = await OptionsAsync(
            (SettingKeys.AuthOidcPermissionClaim, "groups"),
            (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"));

        var mapped = OidcClaimMapper.Map(
            options, [new Claim("groups", "Admin"), new Claim("groups", "DownloadChapters")],
            MakiPermission.None);

        // Otherwise any provider whose group names happen to include "Admin" hands over the whole
        // instance, and the operator who configured a separate admin claim has no way to say
        // otherwise.
        Assert.False((mapped & MakiPermission.Admin) != 0);
        Assert.True(mapped.Grants(MakiPermission.DownloadChapters));
    }

    [Theory]
    // Enum.TryParse accepts a comma-separated list and a raw number for a [Flags] enum, so each of
    // these parses to a composite that is *not equal* to MakiPermission.Admin while still carrying
    // its bit. An equality guard passes them straight through.
    [InlineData("Admin,AddSeries")]
    [InlineData("admin, downloadchapters")]
    [InlineData("3")]
    [InlineData("2047")]
    public async Task ACompositeOrNumericClaimValueCannotSmuggleTheAdminBit(string value)
    {
        var options = await OptionsAsync((SettingKeys.AuthOidcPermissionClaim, "groups"));

        var mapped = OidcClaimMapper.Map(options, [new Claim("groups", value)], MakiPermission.None);

        // The numeric forms are the dangerous ones in practice: providers that emit numeric group
        // ids (POSIX gids, GitLab group ids) would hand Admin to every user in an odd-numbered
        // group, on every sign-in, with no group anywhere named "Admin".
        Assert.Equal(MakiPermission.None, mapped & MakiPermission.Admin);
        Assert.False(mapped.Grants(MakiPermission.Admin));
    }

    [Fact]
    public async Task ValuesThatNameNoPermissionAreIgnoredRatherThanRejected()
    {
        var options = await OptionsAsync((SettingKeys.AuthOidcPermissionClaim, "groups"));

        var mapped = OidcClaimMapper.Map(
            options,
            [
                new Claim("groups", "engineering"),
                new Claim("groups", "useopds"),
                new Claim("groups", "vpn-users")
            ],
            MakiPermission.None);

        // A real groups claim is mostly values that have nothing to do with Maki; every one of them
        // has to be inert. Matching is case-insensitive because no directory writes them this way.
        Assert.Equal(MakiPermission.UseOpds, mapped);
    }

    [Fact]
    public async Task ConfiguringAMappingMakesTheProviderTheAuthority()
    {
        var options = await OptionsAsync((SettingKeys.AuthOidcPermissionClaim, "groups"));

        // Held locally, no longer claimed upstream: the permission goes away. That is the point of
        // configuring the mapping, and the reason the settings card warns that local edits will not
        // survive the next sign-in.
        var mapped = OidcClaimMapper.Map(options, [], MakiPermission.DownloadChapters);

        Assert.Equal(MakiPermission.None, mapped);
    }

    [Fact]
    public async Task AProvisionedUserNameStripsWhatIdentityWouldReject()
    {
        var options = await OptionsAsync();

        var name = OidcClaimMapper.UserName(
            options, [new Claim("preferred_username", "ada lovel!ace")], "sub-1");

        // Identity's default validator allows letters, digits and -._@+ only, and CreateAsync would
        // otherwise fail with a message about characters the user never typed.
        Assert.Equal("adalovelace", name);
    }

    [Fact]
    public async Task AUserNameFallsBackToTheSubjectWhenNothingUsableIsClaimed()
    {
        var options = await OptionsAsync();

        Assert.Equal("sub-1", OidcClaimMapper.UserName(options, [new Claim("groups", "x")], "sub-1"));
        Assert.Equal("sub-1", OidcClaimMapper.UserName(options, [new Claim("preferred_username", "!!!")], "sub-1"));
    }

    // ---- resolving a subject to an account ----

    [Fact]
    public async Task AnUnknownSubjectIsRefusedWhileAutoProvisioningIsOff()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture);

        var result = await service.SignInAsync("oidc", "sub-1", Claims(), default);

        Assert.Null(result.User);
        Assert.NotNull(result.ErrorKey);
    }

    [Fact]
    public async Task AProvisionedAccountStartsWithNoLibraryAccess()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));

        var result = await service.SignInAsync(
            "oidc", "sub-1", Claims(("preferred_username", "ada"), ("email", "ada@example.com")), default);

        Assert.NotNull(result.User);
        Assert.True(result.Provisioned);
        Assert.Equal("ada", result.User.UserName);
        // Fail closed, exactly as a hand-created account does. The provider says who somebody is,
        // never what they may read.
        Assert.False(result.User.AllRootFolders);
        Assert.Equal(MakiPermissions.DefaultForNewUser, result.User.Permissions);
        // Not the unclaimed placeholder: this account is real, it simply has no password.
        Assert.False(result.User.PendingSetup);
        Assert.Null(result.User.PasswordHash);
    }

    [Fact]
    public async Task TheSameSubjectComesBackToTheSameAccount()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));

        var first = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);

        // A second sign-in with a *different* username claim: the durable link is the subject, so
        // renaming somebody upstream must not strand them with a second empty library.
        var second = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var again = await second.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada-lovelace")), default);

        Assert.NotNull(first.User);
        Assert.NotNull(again.User);
        Assert.Equal(first.User.Id, again.User.Id);
        Assert.False(again.Provisioned);

        using var db = fixture.NewContext();
        Assert.Single(db.Users.Where(u => u.UserName != "owner"));
    }

    [Fact]
    public async Task AVerifiedEmailLinksToAnExistingLocalAccount()
    {
        using var fixture = new TestDb();
        var existing = fixture.SeedUser("ada", MakiPermission.UseOpds, configure: u =>
        {
            u.Email = "ada@example.com";
            u.NormalizedEmail = "ADA@EXAMPLE.COM";
            u.EmailConfirmed = true;
        });

        var service = await ServiceAsync(fixture);

        var result = await service.SignInAsync(
            "oidc", "sub-1",
            Claims(("email", "ada@example.com"), ("email_verified", "true")),
            default);

        // The upgrade path: an instance whose users already have passwords should not have to
        // abandon their reading history to move to single sign-on.
        Assert.NotNull(result.User);
        Assert.Equal(existing, result.User.Id);
        Assert.True(result.Linked);
        Assert.False(result.Provisioned);
    }

    [Fact]
    public async Task ADisabledAccountMatchedByEmailIsRefusedWithoutBeingLinked()
    {
        using var fixture = new TestDb();
        var existing = fixture.SeedUser("ada", configure: u =>
        {
            u.Email = "ada@example.com";
            u.NormalizedEmail = "ADA@EXAMPLE.COM";
            u.EmailConfirmed = true;
            u.Disabled = true;
        });

        var service = await ServiceAsync(fixture);

        var result = await service.SignInAsync(
            "oidc", "sub-1", Claims(("email", "ada@example.com"), ("email_verified", "true")), default);

        Assert.Null(result.User);
        using var db = fixture.NewContext();
        Assert.False(db.UserLogins.Any(l => l.UserId == existing));
    }

    [Fact]
    public async Task AnUnverifiedEmailLinksToNothing()
    {
        using var fixture = new TestDb();
        fixture.SeedUser("ada", configure: u =>
        {
            u.Email = "ada@example.com";
            u.NormalizedEmail = "ADA@EXAMPLE.COM";
            u.EmailConfirmed = true;
        });

        var service = await ServiceAsync(fixture);

        var result = await service.SignInAsync(
            "oidc", "sub-1", Claims(("email", "ada@example.com")), default);

        // Whenever a provider lets a user set an arbitrary unverified address, matching on it is
        // account takeover: claim the admin's address, sign in, inherit the library.
        Assert.Null(result.User);
    }

    [Fact]
    public async Task AnAmbiguousEmailLinksToNothing()
    {
        using var fixture = new TestDb();
        foreach (var name in new[] { "ada", "grace" })
        {
            fixture.SeedUser(name, configure: u =>
            {
                u.Email = "shared@example.com";
                u.NormalizedEmail = "SHARED@EXAMPLE.COM";
                u.EmailConfirmed = true;
            });
        }

        var service = await ServiceAsync(fixture);

        var result = await service.SignInAsync(
            "oidc", "sub-1",
            Claims(("email", "shared@example.com"), ("email_verified", "true")),
            default);

        // Email is not unique in this schema (there is no mail server to confirm one against), so
        // two accounts may legitimately share an address. Linking to a guess is a coin flip over
        // whose library the caller walks into.
        Assert.Null(result.User);
    }

    [Fact]
    public async Task AnUnconfirmedStoredEmailLinksToNothing()
    {
        using var fixture = new TestDb();
        var legacy = fixture.SeedUser("ada", configure: u =>
        {
            u.Email = "ada@example.com";
            u.NormalizedEmail = "ADA@EXAMPLE.COM";
        });

        var service = await ServiceAsync(fixture);

        var result = await service.SignInAsync(
            "oidc", "sub-1", Claims(("email", "ada@example.com"), ("email_verified", "true")), default);

        // A row stored from an unverified claim before verified storage proves nothing about who owns
        // the address.
        Assert.Null(result.User);
        using var db = fixture.NewContext();
        Assert.False(db.UserLogins.Any(l => l.UserId == legacy));
    }

    [Fact]
    public async Task OnlyTheConfirmedAccountCountsWhenAnUnconfirmedOneSharesTheAddress()
    {
        using var fixture = new TestDb();
        fixture.SeedUser("grace", configure: u =>
        {
            u.Email = "ada@example.com";
            u.NormalizedEmail = "ADA@EXAMPLE.COM";
        });
        var confirmed = fixture.SeedUser("ada", configure: u =>
        {
            u.Email = "ada@example.com";
            u.NormalizedEmail = "ADA@EXAMPLE.COM";
            u.EmailConfirmed = true;
        });

        var service = await ServiceAsync(fixture);

        var result = await service.SignInAsync(
            "oidc", "sub-1", Claims(("email", "ada@example.com"), ("email_verified", "true")), default);

        Assert.NotNull(result.User);
        Assert.Equal(confirmed, result.User.Id);
        Assert.True(result.Linked);
    }

    [Fact]
    public async Task AnUnverifiedEmailIsNotStoredOnProvisioningSoItCannotClaimSomeoneElsesLink()
    {
        using var fixture = new TestDb();
        var attackerService = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));

        var attacker = await attackerService.SignInAsync(
            "oidc", "sub-mallory",
            Claims(("preferred_username", "mallory"), ("email", "ada@example.com")),
            default);
        Assert.NotNull(attacker.User);
        Assert.True(attacker.Provisioned);

        using (var db = fixture.NewContext())
        {
            var row = db.Users.Single(u => u.Id == attacker.User.Id);
            Assert.Null(row.Email);
            Assert.Null(row.NormalizedEmail);
            Assert.False(row.EmailConfirmed);
        }

        var victimService = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var victim = await victimService.SignInAsync(
            "oidc", "sub-ada",
            Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")),
            default);

        Assert.NotNull(victim.User);
        Assert.NotEqual(attacker.User.Id, victim.User.Id);
        Assert.False(victim.Linked);
        Assert.True(victim.Provisioned);

        using var after = fixture.NewContext();
        var attackerRow = after.Users.Single(u => u.Id == attacker.User.Id);
        Assert.Equal(MakiPermissions.DefaultForNewUser, attackerRow.Permissions);
        Assert.Single(after.UserLogins.Where(l => l.UserId == attacker.User.Id));
    }

    [Fact]
    public async Task AnUnverifiedEmailClaimNeverOverwritesTheStoredOne()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync(
            "oidc", "sub-mallory",
            Claims(("preferred_username", "mallory"), ("email", "mallory@example.com"), ("email_verified", "true")),
            default);
        Assert.NotNull(created.User);

        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var unverified = await again.SignInAsync(
            "oidc", "sub-mallory",
            Claims(("preferred_username", "mallory"), ("email", "ada@example.com")),
            default);
        Assert.NotNull(unverified.User);

        var third = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var missing = await third.SignInAsync("oidc", "sub-mallory", Claims(("preferred_username", "mallory")), default);
        Assert.NotNull(missing.User);

        using var db = fixture.NewContext();
        var row = db.Users.Single(u => u.Id == created.User.Id);
        Assert.Equal("mallory@example.com", row.Email);
        Assert.Equal("MALLORY@EXAMPLE.COM", row.NormalizedEmail);
        Assert.True(row.EmailConfirmed);
    }

    [Fact]
    public async Task AVerifiedClaimConfirmsAStoredUnconfirmedAddress()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync(
            "oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")),
            default);
        Assert.NotNull(created.User);

        using (var db = fixture.NewContext())
        {
            var row = db.Users.Single(u => u.Id == created.User.Id);
            row.EmailConfirmed = false;
            db.SaveChanges();
        }

        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        await again.SignInAsync(
            "oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")),
            default);

        using var after = fixture.NewContext();
        Assert.True(after.Users.Single(u => u.Id == created.User.Id).EmailConfirmed);
    }

    [Fact]
    public async Task AnAccountAlreadyLinkedAtThisProviderDoesNotGainASecondSubjectByEmail()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync(
            "oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")),
            default);
        Assert.NotNull(created.User);

        var second = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "false"));
        var result = await second.SignInAsync(
            "oidc", "sub-2", Claims(("email", "ada@example.com"), ("email_verified", "true")), default);

        Assert.Null(result.User);
        Assert.Equal("error.auth.ssoNoAccountLinked", result.ErrorKey);
        using var db = fixture.NewContext();
        Assert.Single(db.UserLogins.Where(l => l.UserId == created.User.Id));
    }

    [Fact]
    public async Task AnAccountLinkedUnderAnOldAuthorityReLinksByVerifiedEmail()
    {
        using var fixture = new TestDb();
        var oldIdp = await ServiceAsync(fixture, "https://old-idp.example.com",
            (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await oldIdp.SignInAsync(
            "oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")),
            default);
        Assert.NotNull(created.User);

        // A passwordless SSO account has no other way back in after the authority moves.
        var newIdp = await ServiceAsync(fixture, "https://new-idp.example.com",
            (SettingKeys.AuthOidcAutoProvision, "false"));
        var result = await newIdp.SignInAsync(
            "oidc", "other-sub", Claims(("email", "ada@example.com"), ("email_verified", "true")), default);

        Assert.NotNull(result.User);
        Assert.Equal(created.User.Id, result.User.Id);
        Assert.True(result.Linked);

        using var db = fixture.NewContext();
        var keys = db.UserLogins.Where(l => l.UserId == created.User.Id).Select(l => l.ProviderKey).ToList();
        Assert.Contains("https://old-idp.example.com|sub-1", keys);
        Assert.Contains("https://new-idp.example.com|other-sub", keys);
    }

    [Fact]
    public async Task TheUnclaimedPlaceholderCannotBeTakenOverThroughSingleSignOn()
    {
        using var fixture = new TestDb();
        fixture.SeedUser("admin", MakiPermission.Admin, configure: u =>
        {
            u.PendingSetup = true;
            u.Email = "admin@example.com";
            u.NormalizedEmail = "ADMIN@EXAMPLE.COM";
            u.EmailConfirmed = true;
        });

        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));

        var result = await service.SignInAsync(
            "oidc", "sub-1",
            Claims(("email", "admin@example.com"), ("email_verified", "true"), ("preferred_username", "admin")),
            default);

        // That row owns the entire pre-upgrade library. Only POST auth/setup may claim it — otherwise
        // the first person the provider will authenticate walks into somebody else's library as an
        // admin. Here the name is taken too, so provisioning is refused as well.
        Assert.Null(result.User);
    }

    [Fact]
    public async Task ADisabledAccountIsStillRefusedAfterAValidProviderLogin()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);
        Assert.NotNull(created.User);

        using (var db = fixture.NewContext())
        {
            var row = db.Users.Single(u => u.Id == created.User.Id);
            row.Disabled = true;
            db.SaveChanges();
        }

        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var result = await again.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);

        Assert.Null(result.User);
    }

    [Fact]
    public async Task ANameCollisionIsRefusedRatherThanLinkedOrSuffixed()
    {
        using var fixture = new TestDb();
        fixture.SeedUser("ada");

        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));

        var result = await service.SignInAsync(
            "oidc", "sub-1", Claims(("preferred_username", "ada")), default);

        // Linking would hand a new subject an existing person's library; a silent "ada2" is a support
        // question nobody can answer six months later.
        Assert.Null(result.User);
        Assert.Equal("error.auth.ssoUsernameExists", result.ErrorKey);
    }

    [Fact]
    public async Task PermissionsAreReappliedOnEverySignInOnceAMappingIsConfigured()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture,
            (SettingKeys.AuthOidcAutoProvision, "true"),
            (SettingKeys.AuthOidcPermissionClaim, "groups"));

        var first = await service.SignInAsync("oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("groups", "DownloadChapters")), default);
        Assert.NotNull(first.User);
        Assert.True(first.User.Permissions.Grants(MakiPermission.DownloadChapters));

        var second = await ServiceAsync(fixture,
            (SettingKeys.AuthOidcAutoProvision, "true"),
            (SettingKeys.AuthOidcPermissionClaim, "groups"));
        var again = await second.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);

        // Dropped from the group upstream, so the permission goes here too — on the next sign-in, and
        // persisted, not merely computed for the request.
        Assert.NotNull(again.User);
        Assert.False(again.User.Permissions.Grants(MakiPermission.DownloadChapters));

        using var db = fixture.NewContext();
        Assert.False(db.Users.Single(u => u.Id == again.User.Id).Permissions
            .Grants(MakiPermission.DownloadChapters));
    }

    [Fact]
    public async Task PermissionsAreLeftAloneWhenNoMappingIsConfigured()
    {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);
        Assert.NotNull(created.User);

        using (var db = fixture.NewContext())
        {
            var row = db.Users.Single(u => u.Id == created.User.Id);
            row.Permissions = MakiPermission.DownloadChapters | MakiPermission.UseOpds;
            db.SaveChanges();
        }

        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var result = await again.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);

        // An admin's edit on the Users page has to survive the next sign-in when the provider was
        // never made the authority on permissions.
        Assert.NotNull(result.User);
        Assert.True(result.User.Permissions.Grants(MakiPermission.DownloadChapters));
    }

    [Fact]
    public async Task ClaimsCannotStripAdminFromTheLastAdministrator()
    {
        using var fixture = new TestDb();
        (string, string)[] settings =
        [
            (SettingKeys.AuthOidcAutoProvision, "true"),
            (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"),
        ];
        var first = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("groups", "maki-admins")), default);
        Assert.NotNull(first.User);
        Assert.True(first.User.Permissions.Grants(MakiPermission.Admin));

        var again = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1",
            Claims(("preferred_username", "ada")), default);

        Assert.NotNull(again.User);
        Assert.True(again.User.Permissions.Grants(MakiPermission.Admin));
        using var db = fixture.NewContext();
        Assert.True(db.Users.Single(u => u.Id == again.User.Id).Permissions.Grants(MakiPermission.Admin));
    }

    [Fact]
    public async Task ClaimsThatDemoteAnAdminRotateTheSecurityStamp()
    {
        using var fixture = new TestDb();
        fixture.SeedUser("keeper");
        (string, string)[] settings =
        [
            (SettingKeys.AuthOidcAutoProvision, "true"),
            (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"),
        ];
        var first = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("groups", "maki-admins")), default);
        Assert.NotNull(first.User);
        string? stampBefore;
        using (var db = fixture.NewContext())
        {
            stampBefore = db.Users.Single(u => u.Id == first.User.Id).SecurityStamp;
        }

        var again = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1",
            Claims(("preferred_username", "ada")), default);

        // Same as a demotion on the Users page: sessions elsewhere must not keep admin until they expire.
        Assert.NotNull(again.User);
        Assert.False(again.User.Permissions.Grants(MakiPermission.Admin));
        using (var db = fixture.NewContext())
        {
            Assert.NotEqual(stampBefore, db.Users.Single(u => u.Id == first.User.Id).SecurityStamp);
        }
    }

    [Theory]
    [InlineData("DownloadChapters", true)]
    [InlineData("DownloadChapters,UseOpds,AddSeries", false)]
    public async Task ClaimsThatRemoveAPermissionEndOtherSessionsAndDropPushSubscriptions(string later, bool removes)
    {
        using var fixture = new TestDb();
        fixture.SeedUser("keeper", MakiPermission.Admin);
        (string, string)[] settings =
        [
            (SettingKeys.AuthOidcAutoProvision, "true"),
            (SettingKeys.AuthOidcPermissionClaim, "groups"),
        ];
        var first = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1",
            Claims(("preferred_username", "ada"), ("groups", "DownloadChapters"), ("groups", "UseOpds")), default);
        Assert.NotNull(first.User);
        string? stampBefore;
        using (var db = fixture.NewContext())
        {
            db.PushSubscriptions.Add(new PushSubscription
            {
                UserId = first.User.Id, Endpoint = "https://push.example.com/phone", P256dh = "key", Auth = "secret",
                CreatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
            stampBefore = db.Users.Single(u => u.Id == first.User.Id).SecurityStamp;
        }

        var claims = later.Split(',').Select(g => ("groups", g)).Prepend(("preferred_username", "ada")).ToArray();
        var again = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1", Claims(claims), default);

        // Same as the Users page: a lost phone must not keep a session or pushes once access is taken
        // away, while widening access signs nobody out.
        Assert.NotNull(again.User);
        using (var db = fixture.NewContext())
        {
            Assert.Equal(removes, stampBefore != db.Users.Single(u => u.Id == first.User.Id).SecurityStamp);
            Assert.Equal(removes ? 0 : 1, db.PushSubscriptions.Count(p => p.UserId == first.User.Id));
        }
    }

    // ---- issuer scoping (#15) ----

    [Fact]
    public async Task ChangingTheAuthorityDoesNotResolveAnOldSubjectToTheOldAccount()
    {
        using var fixture = new TestDb();

        var originalIdp = await ServiceAsync(fixture, "https://old-idp.example.com",
            (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await originalIdp.SignInAsync(
            "oidc", "1", Claims(("preferred_username", "ada")), default);
        Assert.NotNull(created.User);

        // Same bare subject "1", but the operator repointed auth.oidcauthority at a different IdP,
        // exactly the scenario a small sequential subject id makes realistic. A lookup keyed on the
        // bare subject alone would resolve this straight to ada's account.
        var repointedIdp = await ServiceAsync(fixture, "https://new-idp.example.com",
            (SettingKeys.AuthOidcAutoProvision, "true"));
        var result = await repointedIdp.SignInAsync(
            "oidc", "1", Claims(("preferred_username", "mallory")), default);

        Assert.NotNull(result.User);
        Assert.NotEqual(created.User.Id, result.User.Id);
        Assert.True(result.Provisioned);

        using var db = fixture.NewContext();
        var keys = db.UserLogins.Where(l => l.LoginProvider == "oidc").Select(l => l.ProviderKey).ToList();
        Assert.Contains("https://old-idp.example.com|1", keys);
        Assert.Contains("https://new-idp.example.com|1", keys);
    }

    [Fact]
    public async Task TheOneTimeRewriteScopesEveryOidcLoginRowUnconditionallyAndOnlyOnce()
    {
        using var fixture = new TestDb();
        fixture.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com"),
            (SettingKeys.AuthOidcClientId, "maki"));

        var bareUserId = fixture.SeedUser("ada");
        // A subject that itself contains '|' (Auth0, Google), the case a bare-key check used to get
        // wrong: the marker gate means no scoped row can exist before this first run, so every oidc
        // row at this point is guaranteed to still be a bare subject, whatever it looks like.
        var pipeSubjectUserId = fixture.SeedUser("mallory");

        using (var seedDb = fixture.NewContext())
        {
            seedDb.UserLogins.Add(new IdentityUserLogin<int>
            {
                LoginProvider = AuthSchemes.Oidc, ProviderKey = "sub-1", ProviderDisplayName = "ada",
                UserId = bareUserId
            });
            seedDb.UserLogins.Add(new IdentityUserLogin<int>
            {
                LoginProvider = AuthSchemes.Oidc, ProviderKey = "auth0|abc123",
                ProviderDisplayName = "mallory", UserId = pipeSubjectUserId
            });
            seedDb.SaveChanges();
        }

        using (var db = fixture.NewContext())
        {
            var options = new OidcRuntimeOptions();
            await options.LoadAsync(db);
            var repair = new OidcLoginIssuerRepairService(db, options, NullLogger<OidcLoginIssuerRepairService>.Instance);
            await repair.RunOnceAsync();
        }

        using (var db = fixture.NewContext())
        {
            Assert.Equal("https://auth.example.com|sub-1",
                db.UserLogins.Single(l => l.UserId == bareUserId).ProviderKey);
            Assert.Equal("https://auth.example.com|auth0|abc123",
                db.UserLogins.Single(l => l.UserId == pipeSubjectUserId).ProviderKey);
            Assert.True(db.AppConfig.Any(c => c.Key == OidcLoginIssuerRepairService.MarkerKey));
        }

        // Marker-gated: a row added after the repair ran must not be touched by a second run.
        using (var seedDb = fixture.NewContext())
        {
            seedDb.UserLogins.Add(new IdentityUserLogin<int>
            {
                LoginProvider = AuthSchemes.Oidc, ProviderKey = "sub-3", ProviderDisplayName = "later",
                UserId = fixture.SeedUser("later")
            });
            seedDb.SaveChanges();
        }

        using (var db = fixture.NewContext())
        {
            var options = new OidcRuntimeOptions();
            await options.LoadAsync(db);
            var repair = new OidcLoginIssuerRepairService(db, options, NullLogger<OidcLoginIssuerRepairService>.Instance);
            await repair.RunOnceAsync();
        }

        using (var db = fixture.NewContext())
        {
            Assert.Equal("sub-3", db.UserLogins.Single(l => l.ProviderKey.Contains("sub-3")).ProviderKey);
        }
    }

    // ---- SSO delegates two-factor (#16) ----

    [Fact]
    public async Task EnablingTotpIsRefusedForAnOidcLinkedAccount()
    {
        using var fixture = new TestDb();
        fixture.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com"),
            (SettingKeys.AuthOidcClientId, "maki"));
        var userId = fixture.SeedUser("ada");

        using (var seedDb = fixture.NewContext())
        {
            seedDb.UserLogins.Add(new IdentityUserLogin<int>
            {
                LoginProvider = AuthSchemes.Oidc, ProviderKey = "https://auth.example.com|sub-1",
                ProviderDisplayName = "ada", UserId = userId
            });
            seedDb.SaveChanges();
        }

        using var db = fixture.NewContext();
        var clock = new StoppedClock(new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero));
        var options = new OidcRuntimeOptions();
        await options.LoadAsync(db);
        var controller = new Maki.Api.Controllers.AccountController(
            new TestLocalizer(), db, BuildUserManager(db), null!, new TestCurrentUser(userId),
            new AuthEventLogger(db, clock), options, clock,
            new UserSnapshotCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())));

        // No password on this account (SeedUser never sets one), so enrolment is refused either
        // way; this asserts the SSO-specific message is still surfaced when the account is linked.
        var setup = await controller.SetupTwoFactor();
        var setupConflict = Assert.IsType<ConflictObjectResult>(setup);
        Assert.Equal("error.account.twoFactorDelegatedToSso",
            setupConflict.Value!.GetType().GetProperty("code")!.GetValue(setupConflict.Value));

        var enable = await controller.EnableTwoFactor(new EnableTwoFactorRequest("123456"), default);
        var enableConflict = Assert.IsType<ConflictObjectResult>(enable);
        Assert.Equal("error.account.twoFactorDelegatedToSso",
            enableConflict.Value!.GetType().GetProperty("code")!.GetValue(enableConflict.Value));
    }

    [Fact]
    public async Task EnablingTotpIsAllowedForAnOidcLinkedAccountWithAWorkingPasswordLogin()
    {
        using var fixture = new TestDb();
        fixture.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com"),
            (SettingKeys.AuthOidcClientId, "maki"));
        var userId = fixture.SeedUser("ada");

        using (var seedDb = fixture.NewContext())
        {
            seedDb.UserLogins.Add(new IdentityUserLogin<int>
            {
                LoginProvider = AuthSchemes.Oidc, ProviderKey = "https://auth.example.com|sub-1",
                ProviderDisplayName = "ada", UserId = userId
            });
            seedDb.SaveChanges();
        }

        using (var setupDb = fixture.NewContext())
        {
            var user = await BuildUserManager(setupDb).FindByIdAsync(userId.ToString());
            var added = await BuildUserManager(setupDb).AddPasswordAsync(user!, "correct horse battery staple 1");
            Assert.True(added.Succeeded);
        }

        using var db = fixture.NewContext();
        var clock = new StoppedClock(new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero));
        var options = new OidcRuntimeOptions();
        await options.LoadAsync(db);
        var users = BuildUserManager(db);
        var signIn = new RefreshCountingSignInManager(users);
        var controller = new Maki.Api.Controllers.AccountController(
            new TestLocalizer(), db, users, signIn, new TestCurrentUser(userId),
            new AuthEventLogger(db, clock), options, clock,
            new UserSnapshotCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };

        // Linked to SSO, but the password path still works and auth.oidconly is off: refusing
        // enrolment here would be a security downgrade, not a consequence of SSO delegating anything.
        var setup = await controller.SetupTwoFactor();
        Assert.IsType<TwoFactorSetupDto>(Assert.IsType<OkObjectResult>(setup).Value);

        // A fresh authenticator key rotates the security stamp; without re-issuing this device's
        // cookie the user is signed out a minute later, usually while still scanning the QR code.
        Assert.Equal(1, signIn.Refreshed);
    }

    /// <summary>Counts cookie re-issues instead of performing them; there is no HTTP context here.</summary>
    private sealed class RefreshCountingSignInManager(UserManager<MakiUser> users) : SignInManager<MakiUser>(
        users,
        new Microsoft.AspNetCore.Http.HttpContextAccessor(),
        new UserClaimsPrincipalFactory<MakiUser>(users, Microsoft.Extensions.Options.Options.Create(new IdentityOptions())),
        Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
        NullLogger<SignInManager<MakiUser>>.Instance,
        null!,
        null!)
    {
        public int Refreshed { get; private set; }

        public override Task RefreshSignInAsync(MakiUser user)
        {
            Refreshed++;
            return Task.CompletedTask;
        }
    }

    // ---- fixture plumbing ----

    private static Claim[] Claims(params (string Type, string Value)[] claims) =>
        claims.Select(c => new Claim(c.Type, c.Value)).ToArray();

    internal static async Task<OidcRuntimeOptions> LoadAsync(TestDb fixture)
    {
        var options = new OidcRuntimeOptions();
        using var db = fixture.NewContext();
        await options.LoadAsync(db);
        return options;
    }

    private static async Task<OidcRuntimeOptions> OptionsAsync(params (string Key, string Value)[] settings)
    {
        using var fixture = new TestDb();
        fixture.SetConfig([
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com"),
            (SettingKeys.AuthOidcClientId, "maki"),
            .. settings
        ]);
        return await LoadAsync(fixture);
    }

    /// <summary>
    /// A real <see cref="UserManager{TUser}"/> over the fixture's database rather than a fake: the
    /// behaviour under test is mostly what Identity does with <c>AspNetUserLogins</c>, normalized
    /// names and validation, and a fake would only assert that the test's own idea of Identity is
    /// self-consistent.
    /// </summary>
    private static async Task<OidcSignInService> ServiceAsync(
        TestDb fixture, params (string Key, string Value)[] settings) =>
        await ServiceAsync(fixture, "https://auth.example.com", settings);

    /// <summary>Overload that lets a test pick the authority explicitly (repointing #15's scoping).</summary>
    private static async Task<OidcSignInService> ServiceAsync(
        TestDb fixture, string authority, params (string Key, string Value)[] settings)
    {
        var options = new OidcRuntimeOptions();
        var db = fixture.NewContext();

        if (settings.Length > 0 || authority != "https://auth.example.com")
        {
            fixture.SetConfig([
                (SettingKeys.AuthOidcEnabled, "true"),
                (SettingKeys.AuthOidcAuthority, authority),
                (SettingKeys.AuthOidcClientId, "maki"),
                .. settings
            ]);
        }

        await options.LoadAsync(db);

        return new OidcSignInService(
            db, BuildUserManager(db), options,
            new StoppedClock(new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero)),
            NullLogger<OidcSignInService>.Instance,
            new UserSnapshotCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())),
            new NoopHubContext());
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

    // ---- what the backchannel evens out between providers ----

    private sealed class Provider(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string? Authorization, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Headers.Authorization?.ToString(), body));
            return answer(request, body);
        }
    }

    private static HttpResponseMessage Json(System.Net.HttpStatusCode status, string body, string? contentType = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, null, "application/json") };
        if (contentType is not null)
        {
            response.Content.Headers.Remove("Content-Type");
            response.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        return response;
    }

    [Fact]
    public async Task AUserInfoAnswerWithTwoMediaTypesStillReadsAsJson()
    {
        const string cloudflare = "application/json; charset=utf-8, application/json";
        Assert.Null(Json(System.Net.HttpStatusCode.OK, "{}", cloudflare).Content.Headers.ContentType);
        using var client = new HttpClient(new OidcBackchannelHandler
        {
            InnerHandler = new Provider((_, _) => Json(System.Net.HttpStatusCode.OK, "{}", cloudflare)),
        });

        using var response = await client.GetAsync("https://sso.test/userinfo");

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecretRefusedInTheBodyIsSentOnceMoreAsHttpBasic(bool basicWorks)
    {
        var provider = new Provider((request, _) => request.Headers.Authorization is not null && basicWorks
            ? Json(System.Net.HttpStatusCode.OK, """{"id_token":"x"}""")
            : Json(System.Net.HttpStatusCode.Unauthorized, """{"error":"invalid_client"}"""));
        using var client = new HttpClient(new OidcBackchannelHandler { InnerHandler = provider });
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "maki", ["client_secret"] = "p@ss:word", ["code"] = "a+b/c=", ["grant_type"] = "authorization_code",
        });

        using var response = await client.PostAsync("https://sso.test/token", content);

        Assert.Equal(basicWorks, response.IsSuccessStatusCode);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal("Basic " + Convert.ToBase64String("maki:p%40ss%3Aword"u8), provider.Requests[1].Authorization);
        Assert.Equal("client_id=maki&code=a%2Bb%2Fc%3D&grant_type=authorization_code", provider.Requests[1].Body);
    }

    [Fact]
    public async Task ARefusedAuthorizationCodeIsNotSentAgain()
    {
        var provider = new Provider((_, _) => Json(System.Net.HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));
        using var client = new HttpClient(new OidcBackchannelHandler { InnerHandler = provider });
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = "maki", ["client_secret"] = "s" });

        using var response = await client.PostAsync("https://sso.test/token", content);

        Assert.Equal("""{"error":"invalid_grant"}""", await response.Content.ReadAsStringAsync());
        Assert.Single(provider.Requests);
    }
}

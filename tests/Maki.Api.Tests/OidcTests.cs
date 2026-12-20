using System.Security.Claims; using Maki.Api.Auth; using Microsoft.AspNetCore.Identity; using Microsoft.AspNetCore.Identity.EntityFrameworkCore; using Microsoft.Extensions.Options;
namespace Maki.Api.Tests;
public class OidcTests {
    [Fact] public async Task SingleSignOnIsNotEnabledUntilItIsAlsoConfigured() { using var fixture = new TestDb(); fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true")); var options = await LoadAsync(fixture); Assert.False(options.Enabled); }
    [Fact] public async Task RequiringSingleSignOnDoesNothingWhileSingleSignOnIsUnusable() { using var fixture = new TestDb(); fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcOnly, "true")); var options = await LoadAsync(fixture); Assert.False(options.OidcOnly); }
    [Fact] public async Task TheAuthorityLosesItsTrailingSlash() {
        using var fixture = new TestDb();
        fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcAuthority, "https://auth.example.com/realms/maki/"), (SettingKeys.AuthOidcClientId, "maki")); var options = await LoadAsync(fixture);
        Assert.Equal("https://auth.example.com/realms/maki", options.Authority);
    }
    [Theory] [InlineData("profile email", new[] { "profile", "email" })]
    [InlineData("profile, email, groups", new[] { "profile", "email", "groups" })]
    [InlineData("openid profile", new[] { "profile" })]
    [InlineData("", new[] { "profile", "email" })]
    public void ScopesAcceptEitherSeparatorAndNeverRepeatOpenid(string raw, string[] expected) => Assert.Equal(expected, OidcRuntimeOptions.ParseScopes(raw));
    [Fact] public void AClaimRuleWithNoValueMatchesAnyValue() { var rule = ClaimRule.Parse("groups"); Assert.NotNull(rule); Assert.Equal("groups", rule.Name); Assert.Null(rule.Value); Assert.True(rule.IsSatisfiedBy([new Claim("groups", "anything")])); Assert.False(rule.IsSatisfiedBy([new Claim("roles", "anything")])); }
    [Fact] public void AClaimRuleSplitsOnTheFirstEqualsOnly() {
        var rule = ClaimRule.Parse("groups=cn=admins,ou=groups"); Assert.NotNull(rule); Assert.Equal("groups", rule.Name); Assert.Equal("cn=admins,ou=groups", rule.Value);
        Assert.True(rule.IsSatisfiedBy([new Claim("groups", "cn=admins,ou=groups")])); Assert.False(rule.IsSatisfiedBy([new Claim("groups", "cn=readers,ou=groups")]));
    }
    [Fact] public async Task WithNoClaimMappingConfiguredTheProviderSaysNothingAboutPermissions() { var options = await OptionsAsync(); var mapped = OidcClaimMapper.Map(options, [new Claim("groups", "Admin")], MakiPermission.UseOpds); Assert.Equal(MakiPermission.UseOpds, mapped); }
    [Fact] public async Task TheAdminClaimGrantsAdminAndNothingElseIsStored() {
        var options = await OptionsAsync((SettingKeys.AuthOidcAdminClaim, "groups=maki-admins")); var mapped = OidcClaimMapper.Map(options, [new Claim("groups", "maki-admins")], MakiPermission.None);
        Assert.Equal(MakiPermission.Admin, mapped); Assert.True(mapped.Grants(MakiPermission.DownloadChapters));
    }
    [Fact] public async Task ThePermissionClaimCannotGrantAdmin() {
        var options = await OptionsAsync((SettingKeys.AuthOidcPermissionClaim, "groups"), (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"));
        var mapped = OidcClaimMapper.Map(options, [new Claim("groups", "Admin"), new Claim("groups", "DownloadChapters")], MakiPermission.None); Assert.False((mapped & MakiPermission.Admin) != 0);
        Assert.True(mapped.Grants(MakiPermission.DownloadChapters));
    }
    [Theory] [InlineData("Admin,AddSeries")]
    [InlineData("admin, downloadchapters")]
    [InlineData("3")]
    [InlineData("2047")]
    public async Task ACompositeOrNumericClaimValueCannotSmuggleTheAdminBit(string value) {
        var options = await OptionsAsync((SettingKeys.AuthOidcPermissionClaim, "groups")); var mapped = OidcClaimMapper.Map(options, [new Claim("groups", value)], MakiPermission.None);
        Assert.Equal(MakiPermission.None, mapped & MakiPermission.Admin); Assert.False(mapped.Grants(MakiPermission.Admin));
    }
    [Fact] public async Task ValuesThatNameNoPermissionAreIgnoredRatherThanRejected() {
        var options = await OptionsAsync((SettingKeys.AuthOidcPermissionClaim, "groups"));
        var mapped = OidcClaimMapper.Map(options, [new Claim("groups", "engineering"), new Claim("groups", "useopds"), new Claim("groups", "vpn-users")], MakiPermission.None); Assert.Equal(MakiPermission.UseOpds, mapped);
    }
    [Fact] public async Task ConfiguringAMappingMakesTheProviderTheAuthority() { var options = await OptionsAsync((SettingKeys.AuthOidcPermissionClaim, "groups")); var mapped = OidcClaimMapper.Map(options, [], MakiPermission.DownloadChapters); Assert.Equal(MakiPermission.None, mapped); }
    [Fact] public async Task AProvisionedUserNameStripsWhatIdentityWouldReject() { var options = await OptionsAsync(); var name = OidcClaimMapper.UserName(options, [new Claim("preferred_username", "ada lovel!ace")], "sub-1"); Assert.Equal("adalovelace", name); }
    [Fact] public async Task AUserNameFallsBackToTheSubjectWhenNothingUsableIsClaimed() { var options = await OptionsAsync(); Assert.Equal("sub-1", OidcClaimMapper.UserName(options, [new Claim("groups", "x")], "sub-1")); Assert.Equal("sub-1", OidcClaimMapper.UserName(options, [new Claim("preferred_username", "!!!")], "sub-1")); }
    [Fact] public async Task AnUnknownSubjectIsRefusedWhileAutoProvisioningIsOff() { using var fixture = new TestDb(); var service = await ServiceAsync(fixture); var result = await service.SignInAsync("oidc", "sub-1", Claims(), default); Assert.Null(result.User); Assert.NotNull(result.ErrorKey); }
    [Fact] public async Task AProvisionedAccountStartsWithNoLibraryAccess() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var result = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("email", "ada@example.com")), default);
        Assert.NotNull(result.User); Assert.True(result.Provisioned); Assert.Equal("ada", result.User.UserName); Assert.False(result.User.AllRootFolders); Assert.Equal(MakiPermissions.DefaultForNewUser, result.User.Permissions);
        Assert.False(result.User.PendingSetup); Assert.Null(result.User.PasswordHash);
    }
    [Fact] public async Task TheSameSubjectComesBackToTheSameAccount() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var first = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);
        var second = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var again = await second.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada-lovelace")), default); Assert.NotNull(first.User);
        Assert.NotNull(again.User); Assert.Equal(first.User.Id, again.User.Id); Assert.False(again.Provisioned);
        using var db = fixture.NewContext();
        Assert.Single(db.Users.Where(u => u.UserName != "owner"));
    }
    [Fact] public async Task AVerifiedEmailLinksToAnExistingLocalAccount() {
        using var fixture = new TestDb();
        var existing = fixture.SeedUser("ada", MakiPermission.UseOpds, configure: u => { u.Email = "ada@example.com"; u.NormalizedEmail = "ADA@EXAMPLE.COM"; u.EmailConfirmed = true; });
        var service = await ServiceAsync(fixture); var result = await service.SignInAsync("oidc", "sub-1", Claims(("email", "ada@example.com"), ("email_verified", "true")), default); Assert.NotNull(result.User);
        Assert.Equal(existing, result.User.Id); Assert.True(result.Linked); Assert.False(result.Provisioned);
    }
    [Fact] public async Task ADisabledAccountMatchedByEmailIsRefusedWithoutBeingLinked() {
        using var fixture = new TestDb();
        var existing = fixture.SeedUser("ada", configure: u => { u.Email = "ada@example.com"; u.NormalizedEmail = "ADA@EXAMPLE.COM"; u.EmailConfirmed = true; u.Disabled = true; });
        var service = await ServiceAsync(fixture); var result = await service.SignInAsync("oidc", "sub-1", Claims(("email", "ada@example.com"), ("email_verified", "true")), default); Assert.Null(result.User);
        using var db = fixture.NewContext();
        Assert.False(db.UserLogins.Any(l => l.UserId == existing));
    }
    [Fact] public async Task AnUnverifiedEmailLinksToNothing() {
        using var fixture = new TestDb();
        fixture.SeedUser("ada", configure: u => { u.Email = "ada@example.com"; u.NormalizedEmail = "ADA@EXAMPLE.COM"; u.EmailConfirmed = true; });
        var service = await ServiceAsync(fixture); var result = await service.SignInAsync("oidc", "sub-1", Claims(("email", "ada@example.com")), default); Assert.Null(result.User);
    }
    [Fact] public async Task AnAmbiguousEmailLinksToNothing() {
        using var fixture = new TestDb();
        foreach (var name in new[] { "ada", "grace" }) {
            fixture.SeedUser(name, configure: u => { u.Email = "shared@example.com"; u.NormalizedEmail = "SHARED@EXAMPLE.COM"; u.EmailConfirmed = true; });
        }
        var service = await ServiceAsync(fixture); var result = await service.SignInAsync("oidc", "sub-1", Claims(("email", "shared@example.com"), ("email_verified", "true")), default); Assert.Null(result.User);
    }
    [Fact] public async Task AnUnconfirmedStoredEmailLinksToNothing() {
        using var fixture = new TestDb();
        var legacy = fixture.SeedUser("ada", configure: u => { u.Email = "ada@example.com"; u.NormalizedEmail = "ADA@EXAMPLE.COM"; });
        var service = await ServiceAsync(fixture); var result = await service.SignInAsync("oidc", "sub-1", Claims(("email", "ada@example.com"), ("email_verified", "true")), default); Assert.Null(result.User);
        using var db = fixture.NewContext();
        Assert.False(db.UserLogins.Any(l => l.UserId == legacy));
    }
    [Fact] public async Task OnlyTheConfirmedAccountCountsWhenAnUnconfirmedOneSharesTheAddress() {
        using var fixture = new TestDb();
        fixture.SeedUser("grace", configure: u => { u.Email = "ada@example.com"; u.NormalizedEmail = "ADA@EXAMPLE.COM"; });
        var confirmed = fixture.SeedUser("ada", configure: u => { u.Email = "ada@example.com"; u.NormalizedEmail = "ADA@EXAMPLE.COM"; u.EmailConfirmed = true; });
        var service = await ServiceAsync(fixture); var result = await service.SignInAsync("oidc", "sub-1", Claims(("email", "ada@example.com"), ("email_verified", "true")), default); Assert.NotNull(result.User);
        Assert.Equal(confirmed, result.User.Id); Assert.True(result.Linked);
    }
    [Fact] public async Task AnUnverifiedEmailIsNotStoredOnProvisioningSoItCannotClaimSomeoneElsesLink() {
        using var fixture = new TestDb();
        var attackerService = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var attacker = await attackerService.SignInAsync("oidc", "sub-mallory", Claims(("preferred_username", "mallory"), ("email", "ada@example.com")), default); Assert.NotNull(attacker.User); Assert.True(attacker.Provisioned);
        using (var db = fixture.NewContext()) { var row = db.Users.Single(u => u.Id == attacker.User.Id); Assert.Null(row.Email); Assert.Null(row.NormalizedEmail); Assert.False(row.EmailConfirmed); }
        var victimService = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var victim = await victimService.SignInAsync("oidc", "sub-ada", Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")), default); Assert.NotNull(victim.User);
        Assert.NotEqual(attacker.User.Id, victim.User.Id); Assert.False(victim.Linked); Assert.True(victim.Provisioned);
        using var after = fixture.NewContext();
        var attackerRow = after.Users.Single(u => u.Id == attacker.User.Id); Assert.Equal(MakiPermissions.DefaultForNewUser, attackerRow.Permissions); Assert.Single(after.UserLogins.Where(l => l.UserId == attacker.User.Id));
    }
    [Fact] public async Task AnUnverifiedEmailClaimNeverOverwritesTheStoredOne() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync("oidc", "sub-mallory", Claims(("preferred_username", "mallory"), ("email", "mallory@example.com"), ("email_verified", "true")), default); Assert.NotNull(created.User);
        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var unverified = await again.SignInAsync("oidc", "sub-mallory", Claims(("preferred_username", "mallory"), ("email", "ada@example.com")), default);
        Assert.NotNull(unverified.User); var third = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var missing = await third.SignInAsync("oidc", "sub-mallory", Claims(("preferred_username", "mallory")), default);
        Assert.NotNull(missing.User);
        using var db = fixture.NewContext();
        var row = db.Users.Single(u => u.Id == created.User.Id); Assert.Equal("mallory@example.com", row.Email); Assert.Equal("MALLORY@EXAMPLE.COM", row.NormalizedEmail); Assert.True(row.EmailConfirmed);
    }
    [Fact] public async Task AVerifiedClaimConfirmsAStoredUnconfirmedAddress() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")), default); Assert.NotNull(created.User);
        using (var db = fixture.NewContext()) { var row = db.Users.Single(u => u.Id == created.User.Id); row.EmailConfirmed = false; db.SaveChanges(); }
        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        await again.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")), default);
        using var after = fixture.NewContext();
        Assert.True(after.Users.Single(u => u.Id == created.User.Id).EmailConfirmed);
    }
    [Fact] public async Task AnAccountAlreadyLinkedAtThisProviderDoesNotGainASecondSubjectByEmail() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")), default); Assert.NotNull(created.User);
        var second = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "false")); var result = await second.SignInAsync("oidc", "sub-2", Claims(("email", "ada@example.com"), ("email_verified", "true")), default);
        Assert.Null(result.User); Assert.Equal("error.auth.ssoNoAccountLinked", result.ErrorKey);
        using var db = fixture.NewContext();
        Assert.Single(db.UserLogins.Where(l => l.UserId == created.User.Id));
    }
    [Fact] public async Task AnAccountLinkedUnderAnOldAuthorityReLinksByVerifiedEmail() {
        using var fixture = new TestDb();
        var oldIdp = await ServiceAsync(fixture, "https://old-idp.example.com", (SettingKeys.AuthOidcAutoProvision, "true"));
        var created = await oldIdp.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("email", "ada@example.com"), ("email_verified", "true")), default); Assert.NotNull(created.User);
        var newIdp = await ServiceAsync(fixture, "https://new-idp.example.com", (SettingKeys.AuthOidcAutoProvision, "false"));
        var result = await newIdp.SignInAsync("oidc", "other-sub", Claims(("email", "ada@example.com"), ("email_verified", "true")), default); Assert.NotNull(result.User); Assert.Equal(created.User.Id, result.User.Id);
        Assert.True(result.Linked);
        using var db = fixture.NewContext();
        var keys = db.UserLogins.Where(l => l.UserId == created.User.Id).Select(l => l.ProviderKey).ToList(); Assert.Contains("https://old-idp.example.com|sub-1", keys); Assert.Contains("https://new-idp.example.com|other-sub", keys);
    }
    [Fact] public async Task TheUnclaimedPlaceholderCannotBeTakenOverThroughSingleSignOn() {
        using var fixture = new TestDb();
        fixture.SeedUser("admin", MakiPermission.Admin, configure: u => { u.PendingSetup = true; u.Email = "admin@example.com"; u.NormalizedEmail = "ADMIN@EXAMPLE.COM"; u.EmailConfirmed = true; });
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"));
        var result = await service.SignInAsync("oidc", "sub-1", Claims(("email", "admin@example.com"), ("email_verified", "true"), ("preferred_username", "admin")), default); Assert.Null(result.User);
    }
    [Fact] public async Task ADisabledAccountIsStillRefusedAfterAValidProviderLogin() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var created = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default); Assert.NotNull(created.User);
        using (var db = fixture.NewContext()) { var row = db.Users.Single(u => u.Id == created.User.Id); row.Disabled = true; db.SaveChanges(); }
        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var result = await again.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default); Assert.Null(result.User);
    }
    [Fact] public async Task ANameCollisionIsRefusedRatherThanLinkedOrSuffixed() {
        using var fixture = new TestDb();
        fixture.SeedUser("ada"); var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var result = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default);
        Assert.Null(result.User); Assert.Equal("error.auth.ssoUsernameExists", result.ErrorKey);
    }
    [Fact] public async Task PermissionsAreReappliedOnEverySignInOnceAMappingIsConfigured() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"), (SettingKeys.AuthOidcPermissionClaim, "groups"));
        var first = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("groups", "DownloadChapters")), default); Assert.NotNull(first.User);
        Assert.True(first.User.Permissions.Grants(MakiPermission.DownloadChapters)); var second = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true"), (SettingKeys.AuthOidcPermissionClaim, "groups"));
        var again = await second.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default); Assert.NotNull(again.User); Assert.False(again.User.Permissions.Grants(MakiPermission.DownloadChapters));
        using var db = fixture.NewContext();
        Assert.False(db.Users.Single(u => u.Id == again.User.Id).Permissions.Grants(MakiPermission.DownloadChapters));
    }
    [Fact] public async Task PermissionsAreLeftAloneWhenNoMappingIsConfigured() {
        using var fixture = new TestDb();
        var service = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var created = await service.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default); Assert.NotNull(created.User);
        using (var db = fixture.NewContext()) { var row = db.Users.Single(u => u.Id == created.User.Id); row.Permissions = MakiPermission.DownloadChapters | MakiPermission.UseOpds; db.SaveChanges(); }
        var again = await ServiceAsync(fixture, (SettingKeys.AuthOidcAutoProvision, "true")); var result = await again.SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default); Assert.NotNull(result.User);
        Assert.True(result.User.Permissions.Grants(MakiPermission.DownloadChapters));
    }
    [Fact] public async Task ClaimsCannotStripAdminFromTheLastAdministrator() {
        using var fixture = new TestDb();
        (string, string)[] settings =
        [(SettingKeys.AuthOidcAutoProvision, "true"), (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"),];
        var first = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("groups", "maki-admins")), default); Assert.NotNull(first.User);
        Assert.True(first.User.Permissions.Grants(MakiPermission.Admin)); var again = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default); Assert.NotNull(again.User);
        Assert.True(again.User.Permissions.Grants(MakiPermission.Admin));
        using var db = fixture.NewContext();
        Assert.True(db.Users.Single(u => u.Id == again.User.Id).Permissions.Grants(MakiPermission.Admin));
    }
    [Fact] public async Task ClaimsThatDemoteAnAdminRotateTheSecurityStamp() {
        using var fixture = new TestDb();
        fixture.SeedUser("keeper");
        (string, string)[] settings =
        [(SettingKeys.AuthOidcAutoProvision, "true"), (SettingKeys.AuthOidcAdminClaim, "groups=maki-admins"),];
        var first = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("groups", "maki-admins")), default); Assert.NotNull(first.User); string? stampBefore;
        using (var db = fixture.NewContext()) { stampBefore = db.Users.Single(u => u.Id == first.User.Id).SecurityStamp; }
        var again = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada")), default); Assert.NotNull(again.User); Assert.False(again.User.Permissions.Grants(MakiPermission.Admin));
        using (var db = fixture.NewContext()) { Assert.NotEqual(stampBefore, db.Users.Single(u => u.Id == first.User.Id).SecurityStamp); }
    }
    [Theory] [InlineData("DownloadChapters", true)]
    [InlineData("DownloadChapters,UseOpds,AddSeries", false)]
    public async Task ClaimsThatRemoveAPermissionEndOtherSessionsAndDropPushSubscriptions(string later, bool removes) {
        using var fixture = new TestDb();
        fixture.SeedUser("keeper", MakiPermission.Admin);
        (string, string)[] settings =
        [(SettingKeys.AuthOidcAutoProvision, "true"), (SettingKeys.AuthOidcPermissionClaim, "groups"),];
        var first = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1", Claims(("preferred_username", "ada"), ("groups", "DownloadChapters"), ("groups", "UseOpds")), default); Assert.NotNull(first.User);
        string? stampBefore;
        using (var db = fixture.NewContext()) {
            db.PushSubscriptions.Add(new PushSubscription { UserId = first.User.Id, Endpoint = "https://push.example.com/phone", P256dh = "key", Auth = "secret", CreatedAt = DateTime.UtcNow, });
            db.SaveChanges(); stampBefore = db.Users.Single(u => u.Id == first.User.Id).SecurityStamp;
        }
        var claims = later.Split(',').Select(g => ("groups", g)).Prepend(("preferred_username", "ada")).ToArray(); var again = await (await ServiceAsync(fixture, settings)).SignInAsync("oidc", "sub-1", Claims(claims), default);
        Assert.NotNull(again.User);
        using (var db = fixture.NewContext()) { Assert.Equal(removes, stampBefore != db.Users.Single(u => u.Id == first.User.Id).SecurityStamp); Assert.Equal(removes ? 0 : 1, db.PushSubscriptions.Count(p => p.UserId == first.User.Id)); }
    }
    [Fact] public async Task ChangingTheAuthorityDoesNotResolveAnOldSubjectToTheOldAccount() {
        using var fixture = new TestDb();
        var originalIdp = await ServiceAsync(fixture, "https://old-idp.example.com", (SettingKeys.AuthOidcAutoProvision, "true")); var created = await originalIdp.SignInAsync("oidc", "1", Claims(("preferred_username", "ada")), default);
        Assert.NotNull(created.User); var repointedIdp = await ServiceAsync(fixture, "https://new-idp.example.com", (SettingKeys.AuthOidcAutoProvision, "true"));
        var result = await repointedIdp.SignInAsync("oidc", "1", Claims(("preferred_username", "mallory")), default); Assert.NotNull(result.User); Assert.NotEqual(created.User.Id, result.User.Id); Assert.True(result.Provisioned);
        using var db = fixture.NewContext();
        var keys = db.UserLogins.Where(l => l.LoginProvider == "oidc").Select(l => l.ProviderKey).ToList(); Assert.Contains("https://old-idp.example.com|1", keys); Assert.Contains("https://new-idp.example.com|1", keys);
    }
    [Fact] public async Task TheOneTimeRewriteScopesEveryOidcLoginRowUnconditionallyAndOnlyOnce() {
        using var fixture = new TestDb();
        fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcAuthority, "https://auth.example.com"), (SettingKeys.AuthOidcClientId, "maki")); var bareUserId = fixture.SeedUser("ada");
        var pipeSubjectUserId = fixture.SeedUser("mallory");
        using (var seedDb = fixture.NewContext()) {
            seedDb.UserLogins.Add(new IdentityUserLogin<int> { LoginProvider = AuthSchemes.Oidc, ProviderKey = "sub-1", ProviderDisplayName = "ada", UserId = bareUserId });
            seedDb.UserLogins.Add(new IdentityUserLogin<int> { LoginProvider = AuthSchemes.Oidc, ProviderKey = "auth0|abc123", ProviderDisplayName = "mallory", UserId = pipeSubjectUserId });
            seedDb.SaveChanges();
        }
        using (var db = fixture.NewContext()) { var options = new OidcRuntimeOptions(); await options.LoadAsync(db); var repair = new OidcLoginIssuerRepairService(db, options, NullLogger<OidcLoginIssuerRepairService>.Instance); await repair.RunOnceAsync(); }
        using (var db = fixture.NewContext()) {
            Assert.Equal("https://auth.example.com|sub-1", db.UserLogins.Single(l => l.UserId == bareUserId).ProviderKey);
            Assert.Equal("https://auth.example.com|auth0|abc123", db.UserLogins.Single(l => l.UserId == pipeSubjectUserId).ProviderKey); Assert.True(db.AppConfig.Any(c => c.Key == OidcLoginIssuerRepairService.MarkerKey));
        }
        using (var seedDb = fixture.NewContext()) {
            seedDb.UserLogins.Add(new IdentityUserLogin<int> { LoginProvider = AuthSchemes.Oidc, ProviderKey = "sub-3", ProviderDisplayName = "later", UserId = fixture.SeedUser("later") });
            seedDb.SaveChanges();
        }
        using (var db = fixture.NewContext()) { var options = new OidcRuntimeOptions(); await options.LoadAsync(db); var repair = new OidcLoginIssuerRepairService(db, options, NullLogger<OidcLoginIssuerRepairService>.Instance); await repair.RunOnceAsync(); }
        using (var db = fixture.NewContext()) { Assert.Equal("sub-3", db.UserLogins.Single(l => l.ProviderKey.Contains("sub-3")).ProviderKey); }
    }
    [Fact] public async Task EnablingTotpIsRefusedForAnOidcLinkedAccount() {
        using var fixture = new TestDb();
        fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcAuthority, "https://auth.example.com"), (SettingKeys.AuthOidcClientId, "maki")); var userId = fixture.SeedUser("ada");
        using (var seedDb = fixture.NewContext()) {
            seedDb.UserLogins.Add(new IdentityUserLogin<int> { LoginProvider = AuthSchemes.Oidc, ProviderKey = "https://auth.example.com|sub-1", ProviderDisplayName = "ada", UserId = userId });
            seedDb.SaveChanges();
        }
        using var db = fixture.NewContext();
        var clock = new StoppedClock(new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero)); var options = new OidcRuntimeOptions(); await options.LoadAsync(db);
        var controller = new Maki.Api.Controllers.AccountController(new TestLocalizer(), db, BuildUserManager(db), null!, new TestCurrentUser(userId), new AuthEventLogger(db, clock), options, clock, new UserSnapshotCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())));
        var setup = await controller.SetupTwoFactor(); var setupConflict = Assert.IsType<ConflictObjectResult>(setup);
        Assert.Equal("error.account.twoFactorDelegatedToSso", setupConflict.Value!.GetType().GetProperty("code")!.GetValue(setupConflict.Value)); var enable = await controller.EnableTwoFactor(new EnableTwoFactorRequest("123456"), default);
        var enableConflict = Assert.IsType<ConflictObjectResult>(enable); Assert.Equal("error.account.twoFactorDelegatedToSso", enableConflict.Value!.GetType().GetProperty("code")!.GetValue(enableConflict.Value));
    }
    [Fact] public async Task EnablingTotpIsAllowedForAnOidcLinkedAccountWithAWorkingPasswordLogin() {
        using var fixture = new TestDb();
        fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcAuthority, "https://auth.example.com"), (SettingKeys.AuthOidcClientId, "maki")); var userId = fixture.SeedUser("ada");
        using (var seedDb = fixture.NewContext()) {
            seedDb.UserLogins.Add(new IdentityUserLogin<int> { LoginProvider = AuthSchemes.Oidc, ProviderKey = "https://auth.example.com|sub-1", ProviderDisplayName = "ada", UserId = userId });
            seedDb.SaveChanges();
        }
        using (var setupDb = fixture.NewContext()) { var user = await BuildUserManager(setupDb).FindByIdAsync(userId.ToString()); var added = await BuildUserManager(setupDb).AddPasswordAsync(user!, "correct horse battery staple 1"); Assert.True(added.Succeeded); }
        using var db = fixture.NewContext();
        var clock = new StoppedClock(new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero)); var options = new OidcRuntimeOptions(); await options.LoadAsync(db); var users = BuildUserManager(db);
        var signIn = new RefreshCountingSignInManager(users);
        var controller = new Maki.Api.Controllers.AccountController(new TestLocalizer(), db, users, signIn, new TestCurrentUser(userId), new AuthEventLogger(db, clock), options, clock, new UserSnapshotCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()))) {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        var setup = await controller.SetupTwoFactor(); Assert.IsType<TwoFactorSetupDto>(Assert.IsType<OkObjectResult>(setup).Value); Assert.Equal(1, signIn.Refreshed);
    }
    private sealed class RefreshCountingSignInManager(UserManager<MakiUser> users) : SignInManager<MakiUser>(users, new Microsoft.AspNetCore.Http.HttpContextAccessor(), new UserClaimsPrincipalFactory<MakiUser>(users, Microsoft.Extensions.Options.Options.Create(new IdentityOptions())), Microsoft.Extensions.Options.Options.Create(new IdentityOptions()), NullLogger<SignInManager<MakiUser>>.Instance,
        null!,
        null!) {
        public int Refreshed { get; private set; }
        public override Task RefreshSignInAsync(MakiUser user) { Refreshed++; return Task.CompletedTask; }
    }
    private static Claim[] Claims(params (string Type, string Value)[] claims) => claims.Select(c => new Claim(c.Type, c.Value)).ToArray();
    internal static async Task<OidcRuntimeOptions> LoadAsync(TestDb fixture) { var options = new OidcRuntimeOptions(); using var db = fixture.NewContext(); await options.LoadAsync(db); return options; }
    private static async Task<OidcRuntimeOptions> OptionsAsync(params (string Key, string Value)[] settings) { using var fixture = new TestDb(); fixture.SetConfig([(SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcAuthority, "https://auth.example.com"), (SettingKeys.AuthOidcClientId, "maki"),.. settings]); return await LoadAsync(fixture); }
    private static async Task<OidcSignInService> ServiceAsync(TestDb fixture, params (string Key, string Value)[] settings) => await ServiceAsync(fixture, "https://auth.example.com", settings);
    private static async Task<OidcSignInService> ServiceAsync(TestDb fixture, string authority, params (string Key, string Value)[] settings) {
        var options = new OidcRuntimeOptions(); var db = fixture.NewContext();
        if (settings.Length > 0 || authority != "https://auth.example.com") { fixture.SetConfig([(SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcAuthority, authority), (SettingKeys.AuthOidcClientId, "maki"),.. settings]); }
        await options.LoadAsync(db);
        return new OidcSignInService(db, BuildUserManager(db), options, new StoppedClock(new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero)), NullLogger<OidcSignInService>.Instance, new UserSnapshotCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new NoopHubContext());
    }
    private static UserManager<MakiUser> BuildUserManager(MakiDbContext db) {
        var store = new UserStore<MakiUser, IdentityRole<int>, MakiDbContext, int>(db);
        return new UserManager<MakiUser>(store, Options.Create(new IdentityOptions()), IdentityTestKit.FastHasher, [new UserValidator<MakiUser>()], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<MakiUser>>.Instance);
    }
}

using Maki.Core.Opds;
namespace Maki.Api.Tests;
public sealed class OpdsAccessTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private Task<OpdsAccess?> ResolveAsync(string? token) => new OpdsAccessService(_db.NewContext(), TimeProvider.System).ResolveAsync(token, CancellationToken.None);
    private void EnableCatalogue(int userId, bool trackProgress = true) => _db.SetUserConfig(userId, (SettingKeys.OpdsEnabled, "true"), (SettingKeys.OpdsTrackProgress, trackProgress ? "true" : "false"));
    [Fact] public async Task ResolvesOnAContextScopedToNobody() {
        var userId = _db.SeedUser(); var token = _db.SeedApiKey(userId, UserApiKeyScope.Opds); EnableCatalogue(userId); var nobody = new DataScope(); nobody.SetNobody();
        using var db = new MakiDbContext(_db.Options, nobody);
        var access = await new OpdsAccessService(db, TimeProvider.System).ResolveAsync(token, CancellationToken.None); Assert.NotNull(access); Assert.Equal(userId, access.UserId); Assert.True(access.TrackProgress);
    }
    [Fact] public async Task ADisabledCatalogueResolvesNothingEvenWithAValidToken() { var token = _db.SeedApiKey(_db.SeedUser(), UserApiKeyScope.Opds); _db.SetConfig(); Assert.Null(await ResolveAsync(token)); }
    [Theory] [InlineData("")]
    [InlineData(null)]
    [InlineData("deadbeef")]
    public async Task AnUnknownTokenIsRejected(string? provided) { var userId = _db.SeedUser(); _db.SeedApiKey(userId, UserApiKeyScope.Opds); EnableCatalogue(userId); Assert.Null(await ResolveAsync(provided)); }
    [Fact] public async Task TokenComparisonIsCaseSensitive() { var userId = _db.SeedUser(); var token = _db.SeedApiKey(userId, UserApiKeyScope.Opds); EnableCatalogue(userId); Assert.Null(await ResolveAsync(token.ToUpperInvariant())); }
    [Fact] public async Task ARevokedTokenIsRejected() { var userId = _db.SeedUser(); var token = _db.SeedApiKey(userId, UserApiKeyScope.Opds, revoked: true); EnableCatalogue(userId); Assert.Null(await ResolveAsync(token)); }
    [Fact] public async Task AFullScopeApiKeyCannotBeUsedAsAnOpdsToken() { var userId = _db.SeedUser(); var token = _db.SeedApiKey(userId, UserApiKeyScope.Full); EnableCatalogue(userId); Assert.Null(await ResolveAsync(token)); }
    [Fact] public async Task ATokenBelongingToADisabledUserIsRejected() { var userId = _db.SeedUser(configure: u => u.Disabled = true); var token = _db.SeedApiKey(userId, UserApiKeyScope.Opds); EnableCatalogue(userId); Assert.Null(await ResolveAsync(token)); }
    [Fact] public async Task ATokenBelongingToAUserWithoutTheOpdsPermissionIsRejected() { var userId = _db.SeedUser(permissions: MakiPermission.UseTrackers); var token = _db.SeedApiKey(userId, UserApiKeyScope.Opds); EnableCatalogue(userId); Assert.Null(await ResolveAsync(token)); }
    [Fact] public async Task ProgressTrackingIsOnUnlessExplicitlyDisabled() {
        var userId = _db.SeedUser(); var token = _db.SeedApiKey(userId, UserApiKeyScope.Opds); _db.SetUserConfig(userId, (SettingKeys.OpdsEnabled, "true")); Assert.True((await ResolveAsync(token))!.TrackProgress);
        EnableCatalogue(userId, trackProgress: false); Assert.False((await ResolveAsync(token))!.TrackProgress);
    }
    [Fact] public void FetchingTheLastPageOfAnUnopenedChapterDoesNotCompleteIt() { Assert.False(OpdsProgressPolicy.CompletionFor(hasProgressRow: false, page: 9, pageCount: 10)); }
    [Fact] public void FetchingTheLastPageOfAnOpenedChapterFollowsTheNormalRule() { Assert.Null(OpdsProgressPolicy.CompletionFor(hasProgressRow: true, page: 9, pageCount: 10)); }
    [Fact] public void AnyEarlierPageFollowsTheNormalRule() { Assert.Null(OpdsProgressPolicy.CompletionFor(hasProgressRow: false, page: 0, pageCount: 10)); Assert.Null(OpdsProgressPolicy.CompletionFor(hasProgressRow: false, page: 8, pageCount: 10)); }
    [Fact] public void ASinglePageChapterIsAlsoCoveredByTheGuard() { Assert.False(OpdsProgressPolicy.CompletionFor(hasProgressRow: false, page: 0, pageCount: 1)); Assert.Null(OpdsProgressPolicy.CompletionFor(hasProgressRow: true, page: 0, pageCount: 1)); }
}

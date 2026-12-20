namespace Maki.Api.Dtos;

public record LoginRequest(string? Username, string? Password);
public record TwoFactorRequest(string? Code, bool RememberMachine);
public record SetupRequest(string? Username, string? Password, string? DisplayName);
public record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public record EnableTwoFactorRequest(string? Code, string? Password = null);
public record DisableTwoFactorRequest(string? Password);
public record CreateApiKeyRequest(string? Name, UserApiKeyScope Scope, string? Password = null);
public record ConfirmPasswordRequest(string? Password);
public record MintProofDto(MintProof Proof, int RecentSignInSecondsLeft, bool CanSignInAgain);

public record MeDto(
    int Id, string UserName, string? DisplayName, MakiPermission Permissions, IReadOnlyList<string> PermissionNames, bool IsAdmin,
    string MaxContentRating, bool AllRootFolders, IReadOnlyList<int> RootFolderIds, bool TwoFactorEnabled, bool OidcLinked,
    string? OidcUserName, bool SingleUser, bool LoginNamesVisible);

public record UserSummaryDto(
    int Id, string UserName, string? DisplayName, MakiPermission Permissions, IReadOnlyList<string> PermissionNames, bool IsAdmin,
    string MaxContentRating, bool AllRootFolders, IReadOnlyList<int> RootFolderIds, bool Disabled, bool PendingSetup,
    bool TwoFactorEnabled, DateTime CreatedAt, DateTime? LastLoginAt, bool OidcLinked = false);

public record SaveUserRequest(
    string? Username, string? Password, string? DisplayName, MakiPermission? Permissions, string? MaxContentRating,
    bool? AllRootFolders, IReadOnlyList<int>? RootFolderIds, bool? Disabled);

public record ApiKeyDto(int Id, string Name, string Prefix, UserApiKeyScope Scope, DateTime CreatedAt, DateTime? LastUsedAt, DateTime? RevokedAt);
public record CreatedApiKeyDto(ApiKeyDto Key, string Secret);
public record TwoFactorSetupDto(string SharedKey, string AuthenticatorUri);
public record AuthEventDto(DateTime Timestamp, AuthEventType Type, int? UserId, string UserName, string? ClientIp, string? UserAgent, string? Detail);

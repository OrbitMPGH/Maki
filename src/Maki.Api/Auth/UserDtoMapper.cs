namespace Maki.Api.Auth;

public static class UserDtoMapper {
    public static IReadOnlyList<string> Names(MakiPermission permissions) =>
        Enum.GetValues<MakiPermission>().Where(p => p != MakiPermission.None && permissions.Grants(p))
            .Select(p => p.ToString())
            .ToList();
    public static MeDto ToMe(
        MakiUser user, IReadOnlyList<int> rootFolderIds, bool oidcLinked, string? oidcUserName, bool singleUser,
        bool loginNamesVisible) => new(
        user.Id, user.UserName ?? string.Empty, user.DisplayName, user.Permissions, Names(user.Permissions),
        user.Permissions.Grants(MakiPermission.Admin), user.MaxContentRating, user.AllRootFolders, rootFolderIds,
        user.TwoFactorEnabled, oidcLinked, oidcUserName, singleUser, loginNamesVisible);
    public static UserSummaryDto ToSummary(MakiUser user, IReadOnlyList<int> rootFolderIds, bool oidcLinked = false) => new(
        user.Id, user.UserName ?? string.Empty, user.DisplayName, user.Permissions, Names(user.Permissions),
        user.Permissions.Grants(MakiPermission.Admin), user.MaxContentRating, user.AllRootFolders, rootFolderIds, user.Disabled,
        user.PendingSetup, user.TwoFactorEnabled, user.CreatedAt, user.LastLoginAt, oidcLinked);
}

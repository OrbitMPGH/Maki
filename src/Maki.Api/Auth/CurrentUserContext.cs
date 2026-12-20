namespace Maki.Api.Auth;

public sealed class CurrentUserContext : ICurrentUser {
    private static readonly IReadOnlySet<int> NoFolders = new HashSet<int>();
    public bool IsAuthenticated { get; private set; }
    public int UserId { get; private set; }
    public string UserName { get; private set; } = string.Empty;
    public MakiPermission Permissions { get; private set; } = MakiPermission.None;
    public bool AllRootFolders { get; private set; }
    public IReadOnlySet<int> RootFolderIds { get; private set; } = NoFolders;
    public string MaxContentRating { get; private set; } = string.Empty;
    public void Set(
        int userId, string userName, MakiPermission permissions, bool allRootFolders, IReadOnlySet<int> rootFolderIds,
        string maxContentRating) {
        IsAuthenticated = true;
        UserId = userId;
        UserName = userName;
        Permissions = permissions;
        AllRootFolders = allRootFolders;
        RootFolderIds = rootFolderIds;
        MaxContentRating = maxContentRating;
    }

    public void SetSystem() {
        IsAuthenticated = true;
        UserId = 0;
        UserName = "system";
        Permissions = MakiPermission.Admin;
        AllRootFolders = true;
        RootFolderIds = NoFolders;
        MaxContentRating = string.Empty;
    }
}

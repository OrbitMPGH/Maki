namespace Maki.Core.Security;

public interface ICurrentUser {
    bool IsAuthenticated { get; }
    int UserId { get; }
    string UserName { get; }
    MakiPermission Permissions { get; }
    bool AllRootFolders { get; }
    IReadOnlySet<int> RootFolderIds { get; }
    string MaxContentRating { get; }
    bool Has(MakiPermission permission) => Permissions.Grants(permission);
}

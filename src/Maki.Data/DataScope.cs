namespace Maki.Data;

public sealed class DataScope {
    public int UserId { get; private set; }
    public bool Unrestricted { get; private set; } = true;
    public bool AllRootFolders { get; private set; } = true;
    public void SetUser(int userId, bool allRootFolders) {
        UserId = userId;
        AllRootFolders = allRootFolders;
        Unrestricted = false;
    }

    public void SetNobody() => SetUser(0, allRootFolders: false);
}

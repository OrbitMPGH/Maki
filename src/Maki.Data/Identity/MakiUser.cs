using Microsoft.AspNetCore.Identity;

namespace Maki.Data.Identity;

public class MakiUser : IdentityUser<int> {
    public MakiPermission Permissions { get; set; } = MakiPermission.None;
    public string MaxContentRating { get; set; } = string.Empty;
    public bool AllRootFolders { get; set; }
    public string? DisplayName { get; set; }
    public bool Disabled { get; set; }
    public bool PendingSetup { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }
}

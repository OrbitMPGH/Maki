namespace Maki.Data.Identity;

public class UserSetting : IUserOwned {
    public int UserId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

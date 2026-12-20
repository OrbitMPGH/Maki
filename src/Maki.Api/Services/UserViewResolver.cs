namespace Maki.Api.Services;

public class UserViewResolver(ICurrentUser currentUser) {
    public bool TryResolve(int? requested, out int userId) {
        userId = requested ?? currentUser.UserId;
        return userId == currentUser.UserId || currentUser.Permissions.Grants(MakiPermission.Admin);
    }
}

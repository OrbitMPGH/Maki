namespace Maki.Api.Localization;

public interface IUserLocaleResolver {
    Task<string> ResolveAsync(int userId, CancellationToken ct = default);
    Task<string> DefaultAsync(CancellationToken ct = default);
    void Forget(int userId);
}

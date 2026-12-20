namespace Maki.Api.Auth;

public static class SsoErrorCodes {
    public const string Fallback = "signInFailed";
    private const string NamePrefix = "sso";
    private static readonly HashSet<string> Known =
    [
        "accountDisabled", "accountNotSetUp", "alreadyLinked", "alreadyLinkedOther", "challengeRejected", "incomplete",
        "linkFailed", "linkNeedsPassword", "linkNewAccountFailed", "noAccountLinked", "noSubject", "usernameExists", Fallback];
    public static string FromKey(string? key) {
        var name = key is null ? "" : key[(key.LastIndexOf('.') + 1)..];
        if (!name.StartsWith(NamePrefix, StringComparison.Ordinal) || name.Length == NamePrefix.Length) return Fallback;
        var code = char.ToLowerInvariant(name[NamePrefix.Length]) + name[(NamePrefix.Length + 1)..];
        return Known.Contains(code) ? code : Fallback;
    }
}

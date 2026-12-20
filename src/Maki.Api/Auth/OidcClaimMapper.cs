namespace Maki.Api.Auth;

public static class OidcClaimMapper {
    public static MakiPermission Map(OidcRuntimeOptions options, IReadOnlyCollection<Claim> claims, MakiPermission current) {
        if (!options.MapsPermissions) return current;
        if (options.AdminClaim?.IsSatisfiedBy(claims) == true) {

            return MakiPermission.Admin;
        }
        var mapped = MakiPermission.None;
        if (options.PermissionClaim.Length == 0) return mapped;
        foreach (var claim in claims) {
            if (!EqI(claim.Type, options.PermissionClaim)) continue;

            if (!Enum.TryParse<MakiPermission>(claim.Value, ignoreCase: true, out var permission)) continue;

            mapped |= permission & MakiPermissions.AllNonAdmin;
        }
        return mapped;
    }

    public static string UserName(OidcRuntimeOptions options, IReadOnlyCollection<Claim> claims, string subject) {
        var candidate = Find(claims, options.UsernameClaim)
            ?? Find(claims, "preferred_username") ?? Find(claims, ClaimTypes.Name) ?? Email(claims) ?? subject;

        var cleaned = new string(candidate.Where(c => char.IsLetterOrDigit(c) || "-._@+".Contains(c)).ToArray());
        return cleaned.Length > 0 ? cleaned : subject;
    }

    public static string ScopedProviderKey(OidcRuntimeOptions options, string subject) =>
        $"{NormalizeAuthority(options.Authority)}|{subject}";
    public static string NormalizeAuthority(string authority) {
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri)) return authority.TrimEnd('/');
        var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
        return $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}{port}{uri.AbsolutePath.TrimEnd('/')}";
    }

    public static string? Email(IReadOnlyCollection<Claim> claims) => Find(claims, "email") ?? Find(claims, ClaimTypes.Email);
    public static bool EmailVerified(IReadOnlyCollection<Claim> claims) =>
        string.Equals(Find(claims, "email_verified"), "true", OrdinalIgnoreCase);
    public static string? DisplayName(IReadOnlyCollection<Claim> claims) => Find(claims, "name") ?? Find(claims, ClaimTypes.Name);
    static string? Find(IReadOnlyCollection<Claim> claims, string type) {
        foreach (var claim in claims)
            if (EqI(claim.Type, type) && !Blank(claim.Value))
                return claim.Value.Trim();
        return null;
    }
}

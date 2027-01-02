using Maki.Core.Security;
using Microsoft.AspNetCore.Authorization;

namespace Maki.Api.Auth;

/// <summary>
/// Authorization policy names. One policy per <see cref="MakiPermission"/>, named after the enum
/// member, so registration is a loop over the enum and adding a permission never means remembering
/// to add a matching policy.
/// </summary>
public static class Policies
{
    /// <summary>
    /// Instance administration: settings, root folders, notifications, backups, user management.
    /// The surfaces with no permission flag of their own.
    /// </summary>
    public const string Admin = nameof(MakiPermission.Admin);

    public const string AddSeries = nameof(MakiPermission.AddSeries);
    public const string DeleteSeries = nameof(MakiPermission.DeleteSeries);
    public const string DownloadChapters = nameof(MakiPermission.DownloadChapters);
    public const string ManageDownloadQueue = nameof(MakiPermission.ManageDownloadQueue);
    public const string ManageSources = nameof(MakiPermission.ManageSources);
    public const string EditMetadata = nameof(MakiPermission.EditMetadata);
    public const string ManageTags = nameof(MakiPermission.ManageTags);
    public const string ChangeContentRating = nameof(MakiPermission.ChangeContentRating);
    public const string UseTrackers = nameof(MakiPermission.UseTrackers);
    public const string UseOpds = nameof(MakiPermission.UseOpds);
    public const string ImportLibrary = nameof(MakiPermission.ImportLibrary);
    public const string ArchiveSeries = nameof(MakiPermission.ArchiveSeries);

    /// <summary>Any permission whose work starts with picking a root folder: adding, importing, moving.</summary>
    public const string PickRootFolder = nameof(PickRootFolder);

    private static readonly MakiPermission[] RootFolderPickers =
        [MakiPermission.AddSeries, MakiPermission.ImportLibrary, MakiPermission.EditMetadata];

    /// <summary>The same check as <see cref="PickRootFolder"/>, for a bundle that leaves the list out instead of refusing.</summary>
    public static bool MayPickRootFolder(this MakiPermission held) => RootFolderPickers.Any(p => held.Grants(p));

    /// <summary>Registers one policy per permission, plus the fallback "any signed-in user".</summary>
    public static void AddMakiPolicies(this AuthorizationOptions options)
    {
        foreach (var permission in Enum.GetValues<MakiPermission>())
        {
            if (permission == MakiPermission.None) continue;
            options.AddPolicy(permission.ToString(), p => p.AddRequirements(new PermissionRequirement(permission)));
        }

        options.AddPolicy(PickRootFolder, p => p.AddRequirements(new PermissionRequirement(RootFolderPickers)));

        // Every endpoint requires a signed-in user unless it opts out with [AllowAnonymous]. This is
        // the fallback rather than a convention to remember per controller: a new controller added
        // without an [Authorize] attribute is protected by default instead of wide open, which is
        // the only default that fails safe.
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    }
}

/// <summary>Met by holding any one of <paramref name="anyOf"/>.</summary>
public sealed class PermissionRequirement(params MakiPermission[] anyOf) : IAuthorizationRequirement
{
    public IReadOnlyList<MakiPermission> AnyOf { get; } = anyOf;
}

/// <summary>
/// Checks a permission against <see cref="ICurrentUser"/> — the database-backed snapshot resolved
/// for this request — rather than against a claim baked into the session cookie. Revoking a
/// permission therefore takes effect on the next request, with no security-stamp round trip and no
/// window in which a stale cookie still authorizes a write.
/// </summary>
public sealed class PermissionAuthorizationHandler(ICurrentUser user)
    : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        // Grants() and not HasFlag(): Admin implies every other permission.
        if (user.IsAuthenticated && requirement.AnyOf.Any(p => user.Permissions.Grants(p)))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

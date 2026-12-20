namespace Maki.Core.Security;

[Flags]
public enum MakiPermission {
    None = 0, Admin = 1 << 0, AddSeries = 1 << 1, DeleteSeries = 1 << 2, DownloadChapters = 1 << 3, ManageDownloadQueue = 1 << 4,
    ManageSources = 1 << 5, EditMetadata = 1 << 6, ManageTags = 1 << 7, ChangeContentRating = 1 << 8, UseTrackers = 1 << 9,
    UseOpds = 1 << 10, ImportLibrary = 1 << 11, ArchiveSeries = 1 << 12}
public static class MakiPermissions {
    public static readonly MakiPermission AllNonAdmin =
        Enum.GetValues<MakiPermission>().Aggregate(MakiPermission.None, (a, p) => a | p) & ~MakiPermission.Admin;
    public const MakiPermission DefaultForNewUser = MakiPermission.UseOpds | MakiPermission.UseTrackers;
    public static bool Grants(this MakiPermission held, MakiPermission required) =>
        (held & MakiPermission.Admin) != 0 || (held & required) == required;
}

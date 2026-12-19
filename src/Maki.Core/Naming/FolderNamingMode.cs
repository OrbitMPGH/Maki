namespace Maki.Core.Naming;

public static class FolderNamingMode
{
    public const string Rename = "rename";
    public const string KeepOriginalNewStandard = "keep-new-standard";
    public const string KeepOriginal = "keep-original";
    public const string Default = Rename;

    public static readonly string[] All = [Rename, KeepOriginalNewStandard, KeepOriginal];

    public static bool IsValid(string? mode) => mode is not null && All.Contains(mode);
}

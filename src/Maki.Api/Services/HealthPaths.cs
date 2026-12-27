using Maki.Core.Paths;
using Maki.Core.Reading;

namespace Maki.Api.Services;

public static class HealthPaths
{
    public static string Resolve(string root, string relative)
    {
        var path = LibraryPaths.Resolve(root, relative) ?? throw new InvalidOperationException("Path is outside the library root");
        if (LibraryPaths.TraversesLink(root, path))
            throw new InvalidOperationException("Symbolic links and junctions are excluded from health operations");
        return path;
    }

    /// <summary>
    /// <see cref="Archives"/> without Maki's own config folder, for a library folder that has it inside: chapters being
    /// downloaded are staged there.
    /// </summary>
    public static IEnumerable<string> ArchivesOutside(string? configDir, string root, Action<string, Exception>? unreadable = null)
    {
        var inside = ConfigInside(configDir, root);
        return Walk(root, child => inside is null || !RootFolderPathService.Under(Path.GetFullPath(child), inside), unreadable);
    }

    /// <summary>The config folder when it lies below <paramref name="root"/>, else null.</summary>
    public static string? ConfigInside(string? configDir, string root) =>
        configDir is not null && RootFolderPathService.Normalize(root) is { } full && RootFolderPathService.Normalize(configDir) is { } config &&
        RootFolderPathService.Under(config, full) && !RootFolderPathService.Under(full, config)
            ? config
            : null;

    /// <param name="unreadable">Told of each folder that could not be listed, and the walk goes on. Without it the first one throws.</param>
    public static IEnumerable<string> Archives(string root, Action<string, Exception>? unreadable = null) =>
        Walk(root, _ => true, unreadable);

    private static IEnumerable<string> Walk(string root, Func<string, bool> enter, Action<string, Exception>? unreadable) =>
        LibraryPaths.EnumerateFilesNoLinks(
                root, child => !Path.GetFileName(child).StartsWith('.') && !LibraryPaths.IsSystemFolder(child) && enter(child), unreadable)
            .Where(ComicFile.IsComic);
}

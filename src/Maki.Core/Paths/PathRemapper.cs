namespace Maki.Core.Paths;

public static class PathRemapper
{
    public static string Map(string path, string? mapFrom, string? mapTo)
    {
        if (string.IsNullOrWhiteSpace(mapFrom) || string.IsNullOrWhiteSpace(mapTo))
            return path;

        var from = mapFrom.TrimEnd('/', '\\');
        var normPath = path.Replace('\\', '/');
        var normFrom = from.Replace('\\', '/');
        // Prefix match must end on a path boundary so C:\Manga does not match C:\MangaExtra.
        if (!normPath.StartsWith(normFrom, StringComparison.OrdinalIgnoreCase)
            || (path.Length > from.Length && normPath[from.Length] != '/'))
            return path;

        var sep = mapTo.Contains('/') ? '/' : '\\';
        var tail = path[from.Length..].TrimStart('/', '\\').Replace(sep == '/' ? '\\' : '/', sep);
        var to = mapTo.TrimEnd('/', '\\');
        return tail.Length == 0 ? to : $"{to}{sep}{tail}";
    }
}

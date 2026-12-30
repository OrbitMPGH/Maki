namespace Maki.Api.Services;

/// <summary>
/// Marks what is cached by page number for an archive with pages in more than one folder. Their order changed after
/// v0.42.0 ("Ch 1" now comes before "Ch 1 extra") while the archive and its version did not, so a picture cached
/// before may be another page's. Archives with one folder keep their names, and with them what is cached.
/// </summary>
internal static class ReaderPageOrder
{
    /// <summary>For the name patterns of the caches. Raise it when the order of the folders changes again.</summary>
    internal const string Mark = "-o2";

    internal static string Tag(IReadOnlyList<string> pages)
    {
        for (var i = 1; i < pages.Count; i++)
        {
            if (!Folder(pages[i]).SequenceEqual(Folder(pages[0])))
            {
                return Mark;
            }
        }

        return string.Empty;
    }

    private static ReadOnlySpan<char> Folder(string entry) => entry.AsSpan(0, entry.AsSpan().LastIndexOfAny('/', '\\') + 1);
}

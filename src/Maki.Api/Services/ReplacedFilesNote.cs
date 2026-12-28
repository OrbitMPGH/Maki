using System.Globalization;
using System.Text.Json;
using Maki.Api.Configuration;

namespace Maki.Api.Services;

/// <summary>
/// Which file each chapter read from before a queue item's import, kept until the replaced files are in the trash. The
/// links are saved first, so a try cut off in between leaves nothing else that says which files the import replaced.
/// </summary>
internal static class ReplacedFilesNote
{
    /// <param name="QueuedAt">With the id, which item it is about: SQLite gives a deleted row's id away again.</param>
    private sealed record Note(int SeriesId, DateTime QueuedAt, Dictionary<int, int> FileByChapter);

    private const string Extension = ".replaced";

    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static string PathOf(AppPaths paths, int itemId) =>
        Path.Combine(MoveJournal.Folder(paths), itemId.ToString(CultureInfo.InvariantCulture) + Extension);

    /// <summary>The files as an earlier try of the item found them, else <paramref name="now"/>, which is written down.</summary>
    public static Dictionary<int, int> Keep(AppPaths paths, int itemId, int seriesId, DateTime queuedAt, Dictionary<int, int> now)
    {
        var path = PathOf(paths, itemId);
        if (File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<Note>(File.ReadAllText(path)) is { } earlier &&
                    earlier.SeriesId == seriesId && earlier.QueuedAt == queuedAt)
                {
                    return earlier.FileByChapter;
                }
            }
            catch (JsonException)
            {
            }
        }

        Directory.CreateDirectory(MoveJournal.Folder(paths));
        foreach (var old in Directory.GetFiles(MoveJournal.Folder(paths), "*" + Extension)
                     .Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow - Retention))
        {
            File.Delete(old);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(new Note(seriesId, queuedAt, now)));
        return now;
    }

    public static void Drop(AppPaths paths, int itemId) => File.Delete(PathOf(paths, itemId));
}

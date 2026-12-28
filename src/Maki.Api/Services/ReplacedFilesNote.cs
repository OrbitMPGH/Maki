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
    /// <param name="GroupId">What the history rows of every try share, so one revert undoes the whole import.</param>
    private sealed record Note(int SeriesId, DateTime QueuedAt, Guid GroupId, Dictionary<int, int> FileByChapter);

    private const string Extension = ".replaced";

    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static string PathOf(AppPaths paths, int itemId) =>
        Path.Combine(MoveJournal.Folder(paths), itemId.ToString(CultureInfo.InvariantCulture) + Extension);

    /// <summary>The files as an earlier try of the item found them, else <paramref name="now"/>, which is written down.</summary>
    /// <param name="fresh">Whether to pass over what an earlier try found.</param>
    public static (Guid GroupId, Dictionary<int, int> FileByChapter) Keep(
        AppPaths paths, int itemId, int seriesId, DateTime queuedAt, Dictionary<int, int> now, bool fresh = false)
    {
        var path = PathOf(paths, itemId);
        if (!fresh && File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<Note>(File.ReadAllText(path)) is { } earlier &&
                    earlier.SeriesId == seriesId && earlier.QueuedAt == queuedAt)
                {
                    return (earlier.GroupId, earlier.FileByChapter);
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

        var groupId = Guid.NewGuid();
        File.WriteAllText(path, JsonSerializer.Serialize(new Note(seriesId, queuedAt, groupId, now)));
        return (groupId, now);
    }

    /// <summary>Never fails the import, which is done: a note that stays is only read by another try of the same item.</summary>
    public static void Drop(AppPaths paths, int itemId, ILogger logger)
    {
        try
        {
            File.Delete(PathOf(paths, itemId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete the note of replaced files for queue item {Id}", itemId);
        }
    }
}

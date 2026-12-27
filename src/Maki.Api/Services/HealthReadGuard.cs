using System.Globalization;
using System.Text.Json;
using Maki.Core.Reading;

namespace Maki.Api.Services;

/// <summary>
/// Counts how often the process ended while a health scan read one file. The image and PDF libraries are native
/// code, so a bad enough file can kill Maki, and a scan resumes at startup: without this it ends on the same file
/// again after every restart. One interruption may be a power cut, so a file is passed over after two, until it
/// changes. Kept in a file beside the cache rather than in the database, which would cost a commit per file scanned.
/// </summary>
internal sealed class HealthReadGuard(string path)
{
    internal const int MaxInterrupted = 2;

    // A scan and a check of one file each have their own instance.
    private static readonly Lock Gate = new();

    /// <summary>False when the file was cut off <see cref="MaxInterrupted"/> times already and must not be read.</summary>
    public bool Start(int fileId, long size, DateTime modified)
    {
        using var held = Gate.EnterScope();
        var counts = Load();
        var key = Key(fileId, size, modified);
        var earlier = counts.GetValueOrDefault(key);
        if (earlier >= MaxInterrupted)
        {
            return false;
        }

        counts[key] = earlier + 1;
        Save(counts);
        return true;
    }

    /// <summary>The read is over, however it went: only the process ending leaves the count standing.</summary>
    public void End(int fileId, long size, DateTime modified)
    {
        using var held = Gate.EnterScope();
        var counts = Load();
        if (counts.Remove(Key(fileId, size, modified)))
        {
            Save(counts);
        }
    }

    private static string Key(int fileId, long size, DateTime modified) => string.Create(CultureInfo.InvariantCulture,
        $"{fileId}:{size}:{modified.Ticks}:{ArchiveHealthAnalyzer.IndexVersion}.{ArchiveHealthAnalyzer.VerifyVersion}");

    private Dictionary<string, int> Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void Save(Dictionary<string, int> counts)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(counts));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the count a scan still works; it only loses this protection.
        }
    }
}

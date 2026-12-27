using System.Globalization;
using Maki.Api.Configuration;
using Maki.Core.Naming;
using Maki.Core.Storage;

namespace Maki.Api.Services;

/// <summary>
/// Where a direct release waits between its download and its import: a folder of its own under the queue row's
/// download folder, which housekeeping sweeps once the row is settled. Kept while the row waits for a decision.
/// </summary>
public static class DirectStaging
{
    private const string PartialSuffix = ".part";

    private static string FolderOf(AppPaths paths, int queueItemId) => Path.Combine(
        paths.DownloadCacheDir, queueItemId.ToString(CultureInfo.InvariantCulture), "direct");

    /// <summary>The finished archive. Under the source's own file name, which the import plan parses.</summary>
    public static string FileOf(AppPaths paths, int queueItemId, string releasePath) => Path.Combine(
        FolderOf(paths, queueItemId), FileNameSanitizer.Sanitize(releasePath[(releasePath.LastIndexOf('/') + 1)..]));

    /// <summary>Runs <paramref name="download"/> unless an earlier try finished it, and returns the archive's path.</summary>
    public static async Task<string> FetchAsync(
        AppPaths paths, int queueItemId, string releasePath, Func<string, Task> download)
    {
        var target = FileOf(paths, queueItemId, releasePath);
        if (File.Exists(target))
        {
            return target;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var partial = target + PartialSuffix;
        await download(partial);
        FaultPoints.Step("fs:direct-stage-move:before");
        File.Move(partial, target, overwrite: true);
        FaultPoints.Step("fs:direct-stage-move:after");
        return target;
    }

    /// <summary>Best effort: what stays behind goes with the next housekeeping run.</summary>
    public static void Delete(AppPaths paths, int queueItemId)
    {
        try
        {
            var folder = FolderOf(paths, queueItemId);
            if (Directory.Exists(folder))
            {
                FaultPoints.Step("fs:direct-stage-delete:before");
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

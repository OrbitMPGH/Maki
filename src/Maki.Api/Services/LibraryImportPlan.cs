using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Core.Io;
using Maki.Core.Reading;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// How one comic the scan found becomes a file the import registers. Wire values; the client words
/// them. The same values describe a preview (<see cref="LibraryImportPlan"/>) and what an import did
/// (<see cref="ImportOperations"/>), so the two can be compared and undo reverses exactly the plan.
/// </summary>
public static class ImportFileAction
{
    /// <summary>A CBZ or PDF, registered where it is and never moved or copied.</summary>
    public const string Register = "register";

    /// <summary>A CBZ built beside the original: a repacked RAR, 7z or tar, a zip, or loose pages.</summary>
    public const string Build = "build";

    /// <summary>
    /// A RAR, 7z or tar under a ".cbz" name. The original is renamed to the extension its bytes call
    /// for and the CBZ is built under the old name.
    /// </summary>
    public const string RebuildInPlace = "rebuildInPlace";

    /// <summary>A file the scan could not read already holds the CBZ's name, so that file is registered.</summary>
    public const string UseExisting = "useExisting";
}

/// <summary>What a scanned folder is to the library. Wire values, append-only; the client words them.</summary>
public static class ImportCandidateKind
{
    /// <summary>No series in the library owns the folder yet.</summary>
    public const string New = "new";

    /// <summary>The folder of a series in the library with no files yet; importing links into it.</summary>
    public const string InLibrary = "inLibrary";

    /// <summary>The folder of an archived series with no files; importing restores it first.</summary>
    public const string Restore = "restore";
}

/// <summary>What happens to the scanned folder itself.</summary>
public static class ImportFolderAction
{
    /// <summary>The files stay in the folder under its current name.</summary>
    public const string Keep = "keep";

    /// <summary>The folder is renamed to the series folder format.</summary>
    public const string Rename = "rename";

    /// <summary>The folder's files are moved into the series' existing folder.</summary>
    public const string Merge = "merge";
}

/// <param name="Name">The registered file, relative to the folder the files end up in.</param>
/// <param name="Source">The archive or folder it comes from, relative to the scanned folder.</param>
/// <param name="Entry">The entry inside <paramref name="Source"/> for an archive nested in another one.</param>
/// <param name="Kind">The comic's container: cbz, zip, repack, looseImages or pdf.</param>
/// <param name="Action">One of <see cref="ImportFileAction"/>.</param>
/// <param name="Aside">For <see cref="ImportFileAction.RebuildInPlace"/>, where the original goes.</param>
/// <param name="Number">Chapter number read off the name, invariant, as the parser read it.</param>
/// <param name="Volume">Volume read off the name.</param>
/// <param name="VolumeEnd">Last volume of a range like v01-03.</param>
/// <param name="Chapters">
/// Chapter numbers this file is expected to link to. Null when linking waits for the background
/// source match, because the series has no chapters yet.
/// </param>
/// <param name="Unlinked">
/// Why the file is expected to back no chapter (an <see cref="ImportSkipReason"/>), or null.
/// </param>
/// <param name="LoneFile">
/// The folder's only comic with no number in its name: it links to the series' chapter when the
/// source lists exactly one.
/// </param>
public record LibraryImportPlanFile(
    string Name,
    string Source,
    string? Entry,
    string Kind,
    string Action,
    string? Aside,
    long Size,
    string? Number,
    int? Volume,
    int? VolumeEnd,
    IReadOnlyList<string>? Chapters,
    string? Unlinked,
    bool LoneFile = false);

/// <summary>
/// What importing one folder would do, worked out without writing anything. Built from the same
/// folder decision and the same comic plan the import itself runs, so the preview cannot drift from
/// the import.
/// </summary>
/// <param name="Error">Localized reason the import would refuse, or null.</param>
/// <param name="FolderAction">One of <see cref="ImportFolderAction"/>.</param>
/// <param name="TargetFolderName">The folder the files end up in.</param>
/// <param name="SeriesFolderName">The folder later downloads go to (differs in keep-new-standard mode).</param>
/// <param name="LinkDeferred">
/// Chapters are linked once the background source match has synced them, so
/// <see cref="LibraryImportPlanFile.Chapters"/> is null and the expected links are read off the names.
/// </param>
/// <param name="Skipped">Comics the import leaves out, with an <see cref="ImportSkipReason"/>.</param>
/// <param name="WritesCover">A cover.jpg is written into the folder.</param>
/// <param name="Kind">One of <see cref="ImportCandidateKind"/>.</param>
public record LibraryImportPlan(
    string FolderName,
    string? Error,
    string? SeriesTitle = null,
    int? ExistingSeriesId = null,
    string FolderAction = ImportFolderAction.Keep,
    string? TargetFolderName = null,
    string? SeriesFolderName = null,
    bool LinkDeferred = true,
    IReadOnlyList<LibraryImportPlanFile>? Files = null,
    IReadOnlyList<ImportSkippedFile>? Skipped = null,
    bool WritesCover = false,
    string Kind = ImportCandidateKind.New,
    int GatheredFileCount = 0);

/// <param name="Name">The CBZ Maki wrote, relative to the folder the files ended up in.</param>
/// <param name="Source">The original it was built from, relative to the same folder.</param>
/// <param name="Aside">For a rebuild in place, where the original was renamed to.</param>
/// <param name="Kind">The container the build read: zip, repack or looseImages.</param>
/// <param name="Pages">
/// The page names the build read. Undo deletes the CBZ only while every one of them is still in the
/// original, so a CBZ whose original was deleted or emptied since is kept as the only copy. Empty for
/// an archive nested in another one, whose pages cannot be listed without extracting it.
/// </param>
/// <param name="Digest">
/// <see cref="DigestOf"/> of the CBZ as built. Undo deletes it only while it still matches, so a file
/// the user put under the same name since is kept. Null on records from before it was kept.
/// </param>
public sealed record ImportBuiltFile(
    string Name, string Source, string? Entry, string Action, string? Aside, string? Kind = null,
    IReadOnlyList<string>? Pages = null, string? Digest = null)
{
    /// <summary>
    /// A hash of every page's name, CRC and length, or null when the file is not a readable zip. A
    /// ComicInfo.xml rewrite copies the pages unchanged, so it keeps the digest; another file does not.
    /// </summary>
    public static string? DigestOf(string cbzPath)
    {
        try
        {
            using var zip = LegacyText.OpenZip(cbzPath);
            var pages = zip.Entries
                .Where(e => e.Name.Length > 0 && CbzReader.IsImage(e.FullName))
                .OrderBy(e => e.FullName, StringComparer.Ordinal)
                .Select(e => $"{e.FullName}\t{e.Crc32:x8}\t{e.Length}");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', pages))));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// What one folder's import changed, stored on <c>ImportBatchFolder.OperationsJson</c>. Undo
/// reverses these and nothing else: only files listed in <see cref="Built"/> were written by Maki,
/// and everything else in the folder belonged to the user before the import.
/// </summary>
public sealed class ImportOperations
{
    /// <summary>One of <see cref="ImportFolderAction"/>.</summary>
    public string FolderAction { get; set; } = ImportFolderAction.Keep;

    /// <summary>For a merge, the files moved out of the scanned folder, relative to it.</summary>
    public List<string> Moved { get; set; } = [];

    /// <summary>
    /// Loose files the import moved from the root into the folder it then imported
    /// (<see cref="ImportBatchFolder.OriginalFolderName"/>). Undo moves them back to the root.
    /// </summary>
    public List<string> Gathered { get; set; } = [];

    public List<ImportBuiltFile> Built { get; set; } = [];

    /// <summary>The ChapterFile rows this import added.</summary>
    public List<int> RegisteredFileIds { get; set; } = [];

    /// <summary>
    /// Each registered row's path when the import wrote it, relative to the root. A row whose path
    /// changed since (a series rename) means the recorded names no longer say where the files are.
    /// </summary>
    public Dictionary<int, string> RegisteredPaths { get; set; } = [];

    /// <summary>
    /// The undo's database half is done but part of the disk half failed; another undo retries the
    /// disk half only.
    /// </summary>
    public bool DiskPending { get; set; }

    /// <summary>The import wrote cover.jpg into a folder that had none.</summary>
    public bool WroteCover { get; set; }

    /// <summary>
    /// SHA-256 of each cover.jpg Maki is known to have written there. Undo deletes cover.jpg only
    /// while it matches one; anything else is the user's.
    /// </summary>
    public List<string> CoverHashes { get; set; } = [];

    /// <summary>For an existing series, where it pointed before the import moved it.</summary>
    public string? PreviousSeriesFolderName { get; set; }

    public int? PreviousRootFolderId { get; set; }

    /// <summary>
    /// For an existing series, the chapters whose file had been removed on purpose before the
    /// import linked one to them (linking clears <c>Chapter.FileRemovedAt</c>). Undo puts the date
    /// back, so those chapters read as removed again instead of missing and nothing re-downloads them.
    /// </summary>
    public Dictionary<int, DateTime> PreviousFileRemovedAt { get; set; } = [];

    /// <summary>
    /// For an archived series the import restored, when it was archived and by whom. Undo archives it
    /// again; left restored, it started syncing and downloading a series the user had put away.
    /// </summary>
    public DateTime? PreviousArchivedAt { get; set; }

    public int? PreviousArchivedByUserId { get; set; }

    /// <summary>
    /// For an existing series, its highest chapter id before the import. A chapter above it that only the
    /// import's files back and no source lists was built from those files by the link, and undo removes it.
    /// Null on records written before this was kept: undo then removes no chapter.
    /// </summary>
    public int? ChapterIdFloor { get; set; }

    /// <summary>
    /// The series' highest chapter id once the import's link stage finished, there or later in the deferred link.
    /// Undo removes only chapters up to it, so one somebody added by hand afterwards and linked to an imported file
    /// stays. Null while the deferred link has not run, and on older records: undo then goes by the floor alone.
    /// </summary>
    public int? ChapterIdCeiling { get; set; }

    /// <summary>
    /// Sets <see cref="ChapterIdCeiling"/> on the series' import records still waiting for it, once a deferred link
    /// has run. The caller saves.
    /// </summary>
    internal static async Task SetChapterIdCeilingAsync(
        Maki.Data.MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var rows = await db.ImportBatchFolders
            .Where(r => r.SeriesId == seriesId && r.UndoneAt == null && !r.CreatedSeries)
            .ToListAsync(ct);
        int? ceiling = null;
        foreach (var row in rows)
        {
            var operations = Parse(row.OperationsJson);
            if (operations.ChapterIdFloor is null || operations.ChapterIdCeiling is not null)
            {
                continue;
            }

            ceiling ??= await db.Chapters.Where(c => c.SeriesId == seriesId).MaxAsync(c => (int?)c.Id, ct) ?? 0;
            operations.ChapterIdCeiling = ceiling;
            row.OperationsJson = operations.Serialize();
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    public static ImportOperations Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ImportOperations();
        }

        try
        {
            return JsonSerializer.Deserialize<ImportOperations>(json, Json) ?? new ImportOperations();
        }
        catch (JsonException)
        {
            return new ImportOperations();
        }
    }
}

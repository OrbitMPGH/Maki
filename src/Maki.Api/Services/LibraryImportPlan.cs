using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Core.Reading;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class ImportFileAction
{
    public const string Register = "register";

    public const string Build = "build";

    public const string RebuildInPlace = "rebuildInPlace";

    public const string UseExisting = "useExisting";
}

public static class ImportCandidateKind
{
    public const string New = "new";

    public const string InLibrary = "inLibrary";

    public const string Restore = "restore";
}

public static class ImportFolderAction
{
    public const string Keep = "keep";

    public const string Rename = "rename";

    public const string Merge = "merge";
}

public record LibraryImportPlanFile(string Name, string Source, string? Entry, string Kind, string Action,
    string? Aside, long Size, string? Number, int? Volume, int? VolumeEnd, IReadOnlyList<string>? Chapters,
    string? Unlinked, bool LoneFile = false);

public record LibraryImportPlan(string FolderName, string? Error, string? SeriesTitle = null,
    int? ExistingSeriesId = null, string FolderAction = ImportFolderAction.Keep, string? TargetFolderName = null,
    string? SeriesFolderName = null, bool LinkDeferred = true, IReadOnlyList<LibraryImportPlanFile>? Files = null,
    IReadOnlyList<ImportSkippedFile>? Skipped = null, bool WritesCover = false, string Kind = ImportCandidateKind.New,
    int GatheredFileCount = 0);

public sealed record ImportBuiltFile(
    string Name, string Source, string? Entry, string Action, string? Aside, string? Kind = null,
    IReadOnlyList<string>? Pages = null, string? Digest = null)
{
    public static string? DigestOf(string cbzPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(cbzPath);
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

public sealed class ImportOperations
{
    public string FolderAction { get; set; } = ImportFolderAction.Keep;
    public List<string> Moved { get; set; } = [];
    public List<string> Gathered { get; set; } = [];
    public List<ImportBuiltFile> Built { get; set; } = [];
    public List<int> RegisteredFileIds { get; set; } = [];
    public Dictionary<int, string> RegisteredPaths { get; set; } = [];
    public bool DiskPending { get; set; }
    public bool WroteCover { get; set; }
    public List<string> CoverHashes { get; set; } = [];
    public string? PreviousSeriesFolderName { get; set; }
    public int? PreviousRootFolderId { get; set; }
    public Dictionary<int, DateTime> PreviousFileRemovedAt { get; set; } = [];
    public DateTime? PreviousArchivedAt { get; set; }
    public int? PreviousArchivedByUserId { get; set; }
    public int? ChapterIdFloor { get; set; }
    public int? ChapterIdCeiling { get; set; }

    internal static async Task SetChapterIdCeilingAsync(
        Maki.Data.MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var rows = await db.ImportBatchFolders
            .Where(r => r.SeriesId == seriesId && r.UndoneAt == null && !r.CreatedSeries).ToListAsync(ct);
        int? ceiling = null;
        foreach (var row in rows)
        {
            var operations = Parse(row.OperationsJson);
            if (operations.ChapterIdFloor is null || operations.ChapterIdCeiling is not null) continue;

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
        if (string.IsNullOrWhiteSpace(json)) return new ImportOperations();

        try { return JsonSerializer.Deserialize<ImportOperations>(json, Json) ?? new ImportOperations(); }
        catch (JsonException)
        {
            return new ImportOperations();
        }
    }
}

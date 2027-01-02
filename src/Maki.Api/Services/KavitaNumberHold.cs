using System.Globalization;
using Maki.Core.ComicInfo;
using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Series whose chapters were renumbered while their files still carry the old numbers. Kavita reads the
/// numbers from the files, so until those are rewritten and scanned its chapter 60 is another episode than
/// Maki's, and no reading progress of the series goes either way.
/// <para>
/// One AppConfig row per series: <see cref="OldNumbers"/>, then <see cref="Written"/>, then the time the hold
/// ends, set when Kavita has been asked to scan. Read from the table, never through <c>SettingsService</c>.
/// </para>
/// </summary>
public static class KavitaNumberHold
{
    public const string KeyPrefix = "kavita.numberhold.";
    private const string OldReadsPrefix = "kavita.oldreads.";
    private const string OldNumbers = "old";
    private const string Written = "written";

    /// <summary>Kavita starts a requested scan after about a minute, and a long series takes a while to read.</summary>
    internal static readonly TimeSpan ScanTime = TimeSpan.FromMinutes(5);

    private static string Key(int seriesId) => KeyPrefix + seriesId.ToString(CultureInfo.InvariantCulture);

    public static AppConfigEntry For(int seriesId) => new() { Key = Key(seriesId), Value = OldNumbers };

    public static async Task<bool> HoldsAsync(MakiDbContext db, int seriesId, CancellationToken ct)
    {
        var key = Key(seriesId);
        return Holds(await db.AppConfig.Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(ct));
    }

    public static async Task<HashSet<int>> HeldAsync(MakiDbContext db, CancellationToken ct) =>
        (await db.AppConfig.AsNoTracking().Where(c => c.Key.StartsWith(KeyPrefix)).ToListAsync(ct))
        .Where(c => Holds(c.Value))
        .Select(c => int.Parse(c.Key.AsSpan(KeyPrefix.Length), CultureInfo.InvariantCulture))
        .ToHashSet();

    /// <summary>
    /// The highest number any reader had finished under the old numbering. Kavita keeps its read marks by number,
    /// so after the hold it still reports chapters up to there as read, whoever they are now.
    /// </summary>
    public static AppConfigEntry OldReads(int seriesId, decimal highest) =>
        new() { Key = OldReadsKey(seriesId), Value = highest.ToString(CultureInfo.InvariantCulture) };

    private static string OldReadsKey(int seriesId) => OldReadsPrefix + seriesId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether what Kavita reports can be marks from before the renumbering: it has nothing read beyond them.</summary>
    public static async Task<bool> MayBeOldAsync(MakiDbContext db, int seriesId, double reported, CancellationToken ct)
    {
        var key = OldReadsKey(seriesId);
        var old = await db.AppConfig.Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(ct);
        return old is not null && reported <= double.Parse(old, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The highest chapter Kavita may raise the reader's mark to, once its reads are recorded: not past what they
    /// have read here while its report may be from before the renumbering.
    /// </summary>
    public static async Task<double> HighestReadAsync(
        MakiDbContext db, int userId, int seriesId, double reported, CancellationToken ct)
    {
        if (!await MayBeOldAsync(db, seriesId, reported, ct))
        {
            return reported;
        }

        var read = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UserId == userId && p.SeriesId == seriesId && p.Completed)
            .Join(db.Chapters.IgnoreQueryFilters(), p => p.ChapterId, c => c.Id, (_, c) => c.Number)
            .ToListAsync(ct);
        return Math.Min(reported, (double)(read.Max() ?? 0));
    }

    /// <summary>The held series whose files are done but whose scan Kavita never accepted, with their folders.</summary>
    public static async Task<List<(int SeriesId, string Folder)>> UnscannedAsync(MakiDbContext db, CancellationToken ct)
    {
        var ids = (await db.AppConfig.AsNoTracking()
                .Where(c => c.Key.StartsWith(KeyPrefix) && c.Value == Written).Select(c => c.Key).ToListAsync(ct))
            .Select(k => int.Parse(k.AsSpan(KeyPrefix.Length), CultureInfo.InvariantCulture)).ToList();
        return ids.Count == 0
            ? []
            : (await db.Series.IgnoreQueryFilters().Where(s => ids.Contains(s.Id))
                .Select(s => new { s.Id, s.RootFolder!.Path, s.FolderName }).ToListAsync(ct))
            .ConvertAll(s => (s.Id, Path.Combine(s.Path, s.FolderName)));
    }

    private static bool Holds(string? state) =>
        state is not null &&
        !(DateTime.TryParse(state, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until) &&
          until <= DateTime.UtcNow);

    /// <summary>
    /// After an Update ComicInfo: when every file carries its chapter's number now, asks Kavita for a scan,
    /// which ends the hold (<see cref="ScanAskedAsync"/>).
    /// </summary>
    public static async Task ComicInfoUpdatedAsync(
        MakiDbContext db, KavitaScanService scans, Series series, CancellationToken ct)
    {
        if (!await HoldsAsync(db, series.Id, ct) || await AnyFileWithOldNumberAsync(db, series, ct))
        {
            return;
        }

        var key = Key(series.Id);
        await db.AppConfig.Where(c => c.Key == key).ExecuteUpdateAsync(s => s.SetProperty(c => c.Value, Written), ct);
        // Asked again even when nothing was rewritten: an earlier scan request may have been lost.
        scans.QueueScan(Path.Combine(series.RootFolder!.Path, series.FolderName), series.Id);
    }

    /// <summary>Kavita accepted a scan of the series.</summary>
    public static Task ScanAskedAsync(MakiDbContext db, int seriesId, DateTime now, CancellationToken ct)
    {
        var key = Key(seriesId);
        var until = (now + ScanTime).ToString("O", CultureInfo.InvariantCulture);
        return db.AppConfig.Where(c => c.Key == key && c.Value == Written)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Value, until), ct);
    }

    /// <summary>
    /// Read from the files, since the update skips one that is hardlinked, out of reach or unreadable. Only files
    /// from Tapas: another source's were never named after the old numbers.
    /// </summary>
    private static async Task<bool> AnyFileWithOldNumberAsync(MakiDbContext db, Series series, CancellationToken ct)
    {
        var files = (await db.Chapters
                .Where(c => c.SeriesId == series.Id && c.ChapterFile != null &&
                            c.ChapterFile.SourceName == TapasChapterRenumberRepairService.TapasSourceName)
                .Select(c => new { c.ChapterFileId, c.ChapterFile!.RelativePath, c.Number })
                .ToListAsync(ct))
            .GroupBy(c => c.ChapterFileId)
            .Where(g => g.Count() == 1)
            .Select(g => g.Single());
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var path = LibraryPaths.ResolveNoLinks(series.RootFolder!.Path, file.RelativePath);
            if (path is null || !File.Exists(path))
            {
                return true;
            }

            try
            {
                var written = ComicInfoUpdater.Read(path)?.Number;
                if ((string.IsNullOrEmpty(written) ? null : written) != file.Number?.ToString("0.###", CultureInfo.InvariantCulture))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }
}

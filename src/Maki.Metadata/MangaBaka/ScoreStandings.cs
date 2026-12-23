using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Maki.Core.Io;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Maki.Metadata.MangaBaka;

/// <summary>
/// Where one series' score sits among the popular series of its type: the share of that group it
/// scores above, the group's size, and how the group's scores spread from 5 to 10 in half-point
/// bins. <paramref name="Group"/> is the dump's type, or <see cref="ScoreStandings.AllGroup"/> when
/// the type has too few popular series to compare against on its own.
/// </summary>
public sealed record ScoreStanding(string Group, int GroupSize, double Percentile, IReadOnlyList<int> Histogram);

/// <summary>
/// Share of all popular series (the <see cref="ScoreStandings.AllGroup"/> group) scoring at or above
/// each whole point of the dump's 0-100 scale, as a percentage: <c>AtOrAbove[70]</c> is the share
/// rated 7.0 or more. Labels the minimum-rating filter in the same terms the detail card uses.
/// </summary>
public sealed record ScoreShares(int GroupSize, IReadOnlyList<double> AtOrAbove);

/// <summary>
/// Puts a MangaBaka score in context for the Discover detail card. Scores cluster tightly (half of
/// all rated series sit between 6.0 and 6.9), so the number alone hardly separates a good series
/// from an ordinary one.
/// <para>
/// The comparison group is the most popular <see cref="PopularShare"/> of each type, ranked by the
/// dump's popularity within that type. Popularity stands in for a rating count, which the dump does
/// not carry: the long tail of barely rated series piles up around 6.0 to 6.5 and would make any
/// typical score look strong. Taking the same share of every type keeps the bar comparable between
/// types, and a type too small for that falls back to all popular series together.
/// </para>
/// <para>
/// Built once per dump file and kept until the file changes, the same stamp the catalogue indexes
/// use. The build is one scan of the browse table, over a second from a cold disk, so the result is
/// also saved beside the catalogue snapshot: a restart reads that file instead. After a dump install
/// <c>ScoreStandingsWarmJob</c> builds it so a detail card never waits on the scan.
/// </para>
/// </summary>
public class ScoreStandings(
    MangaBakaDumpOptions options, int minGroupSize = ScoreStandings.MinGroupSize)
{
    public const double PopularShare = 0.2;
    public const int MinGroupSize = 1000;
    public const string AllGroup = "all";

    /// <summary>Half-point bins from 5.0 to 10.0. Scores under 5 are counted in the group but drawn in no bin.</summary>
    public const int Bins = 10;

    private sealed record Snapshot(
        IReadOnlyDictionary<string, double[]> Groups,
        IReadOnlyDictionary<string, int[]> Histograms,
        long StampTicks,
        long StampLength);

    private const ulong SnapshotMagic = 0x5344_4E41_5453_4B4D; // "MKSTANDS"

    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile Snapshot? _snapshot;

    internal string SnapshotPath =>
        Path.Combine(options.SnapshotDirectory ?? Path.GetDirectoryName(options.DatabasePath) ?? ".",
            Path.GetFileNameWithoutExtension(options.DatabasePath) + ".standings");

    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;

    /// <summary>SQLite busy timeout for the browse scan (matches Microsoft.Data.Sqlite's 30 s default).</summary>
    internal int BusyTimeoutMs { get; init; } = RawSql.StandingsBusyTimeoutMs;

    /// <summary>Test hook: runs once a build has acquired <see cref="_lock"/>, before scanning SQLite.</summary>
    internal Action? OnBuildLockAcquiredForTest { get; set; }

    public virtual async Task<ScoreStanding?> GetAsync(string? type, double? rating, CancellationToken ct = default)
    {
        if (rating is not double score)
        {
            return null;
        }

        var snapshot = await LoadAsync(ct);
        if (snapshot is null)
        {
            return null;
        }

        var group = type is not null && snapshot.Groups.ContainsKey(type) ? type : AllGroup;
        if (!snapshot.Groups.TryGetValue(group, out var sorted) || sorted.Length == 0)
        {
            return null;
        }

        var below = LowerBound(sorted, score);
        return new ScoreStanding(group, sorted.Length, 100.0 * below / sorted.Length, snapshot.Histograms[group]);
    }

    /// <summary>
    /// Builds the snapshot ahead of the first detail card; a no-op while it is current. A build here
    /// drops the dump from the page cache afterwards, since no search is reading it at startup or
    /// after an install; an on-demand build keeps the pages a search session is using.
    /// </summary>
    public Task WarmAsync(CancellationToken ct = default) => LoadAsync(ct, dropAfterBuild: true);

    public virtual async Task<ScoreShares?> GetSharesAsync(CancellationToken ct = default)
    {
        var snapshot = await LoadAsync(ct);
        if (snapshot is null || !snapshot.Groups.TryGetValue(AllGroup, out var sorted) || sorted.Length == 0)
        {
            return null;
        }

        var shares = new double[101];
        for (var point = 0; point <= 100; point++)
        {
            shares[point] = 100.0 * (sorted.Length - LowerBound(sorted, point)) / sorted.Length;
        }

        return new ScoreShares(sorted.Length, shares);
    }

    private async Task<Snapshot?> LoadAsync(CancellationToken ct, bool dropAfterBuild = false)
    {
        var info = new FileInfo(options.DatabasePath);
        if (!info.Exists)
        {
            return null;
        }

        if (_snapshot is { } cached && Matches(cached, info))
        {
            return cached;
        }

        await _lock.WaitAsync(ct);
        try
        {
            info.Refresh();
            if (!info.Exists)
            {
                return null;
            }

            if (_snapshot is { } raced && Matches(raced, info))
            {
                return raced;
            }

            if (TryReadSaved(info) is { } saved)
            {
                _snapshot = saved;
                return saved;
            }

            try
            {
                OnBuildLockAcquiredForTest?.Invoke();
                var built = await Task.Run(() => Build(info, ct), ct);
                _snapshot = built;
                info.Refresh();
                if (info.Exists && Matches(built, info))
                {
                    TrySave(built);
                }

                return built;
            }
            finally
            {
                if (dropAfterBuild)
                {
                    DropCache(options.DatabasePath);
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static bool Matches(Snapshot snapshot, FileInfo info) =>
        info.LastWriteTimeUtc.Ticks == snapshot.StampTicks && info.Length == snapshot.StampLength;

    private string SnapshotKey(long stampTicks, long stampLength) => string.Create(
        CultureInfo.InvariantCulture,
        $"{SnapshotFormats.Standings}|{stampTicks}:{stampLength}|{minGroupSize}");

    private Snapshot? TryReadSaved(FileInfo info)
    {
        try
        {
            var groups = SnapshotFile.Load(
                SnapshotPath, SnapshotMagic, SnapshotKey(info.LastWriteTimeUtc.Ticks, info.Length), ReadGroups);
            return groups is null ? null : ToSnapshot(groups, info.LastWriteTimeUtc.Ticks, info.Length);
        }
        catch (Exception)
        {
            // Damage can surface as nearly anything, a FormatException from a string's length included.
            return null;
        }
    }

    /// <summary>A folder that refuses the write only costs the next start the scan.</summary>
    private void TrySave(Snapshot built)
    {
        try
        {
            SnapshotFile.Save(SnapshotPath, SnapshotMagic, SnapshotKey(built.StampTicks, built.StampLength), writer =>
            {
                writer.Write(built.Groups.Count);
                foreach (var (group, ratings) in built.Groups)
                {
                    writer.Write(group);
                    writer.Write(ratings.Length);
                    writer.Write(MemoryMarshal.AsBytes(ratings.AsSpan()));
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static Dictionary<string, double[]> ReadGroups(BinaryReader reader)
    {
        var count = SnapshotFile.ReadCount(reader);
        var groups = new Dictionary<string, double[]>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var group = reader.ReadString();
            var length = SnapshotFile.ReadCount(reader);
            if ((long)length * sizeof(double) > reader.BaseStream.Length - reader.BaseStream.Position)
            {
                throw new InvalidDataException("The snapshot is shorter than its header says");
            }

            var ratings = new double[length];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(ratings.AsSpan()));
            groups[group] = ratings;
        }

        return groups;
    }

    private static Snapshot ToSnapshot(Dictionary<string, double[]> groups, long stampTicks, long stampLength) =>
        new(groups, groups.ToDictionary(g => g.Key, g => Histogram(g.Value), StringComparer.Ordinal), stampTicks, stampLength);

    private Snapshot Build(FileInfo info, CancellationToken ct)
    {
        var byType = new Dictionary<string, List<(long Rank, int Order, double Rating)>>(StringComparer.Ordinal);
        using (var conn = new SqliteConnection($"Data Source={options.DatabasePath};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            var source = MangaBakaDumpService.BrowseSource(conn);
            // Without NOT INDEXED the planner walks the partial title index and reads each row by id,
            // random reads across the table that take seconds on a cold disk. Storage order is one pass.
            var sql = $"""
                SELECT type, rating, popularity_type_current FROM {source} NOT INDEXED
                WHERE state = 'active' AND type IS NOT NULL AND type != 'novel'
                  AND rating IS NOT NULL AND popularity_type_current IS NOT NULL
                """;
            var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
            raw.sqlite3_busy_timeout(handle, BusyTimeoutMs);
            if (ct.CanBeCanceled)
            {
                raw.sqlite3_progress_handler(handle, 1000, static state => ((CancellationToken)state!).IsCancellationRequested ? 1 : 0, ct);
            }

            try
            {
                using var query = RawSql.Prepare(handle, sql, ct);
                var stmt = query.Handle;
                while (query.Step())
                {
                    ct.ThrowIfCancellationRequested();
                    var text = raw.sqlite3_column_text(stmt, 0);
                    var len = raw.sqlite3_column_bytes(stmt, 0);
                    var type = InternTypeUtf8(text, len);
                    if (!byType.TryGetValue(type, out var rows))
                    {
                        byType[type] = rows = [];
                    }

                    rows.Add((raw.sqlite3_column_int64(stmt, 2), rows.Count, raw.sqlite3_column_double(stmt, 1)));
                }
            }
            finally
            {
                if (ct.CanBeCanceled)
                {
                    raw.sqlite3_progress_handler(handle, 0, null, null);
                }
            }
        }

        var groups = new Dictionary<string, double[]>(StringComparer.Ordinal);
        var all = new List<double>();
        foreach (var (type, rows) in byType)
        {
            var keep = (int)Math.Ceiling(rows.Count * PopularShare);
            var span = CollectionsMarshal.AsSpan(rows);
            span.Sort(default(RankOrder));
            var popular = new double[keep];
            for (var i = 0; i < keep; i++)
            {
                popular[i] = span[i].Rating;
            }

            all.AddRange(popular);
            if (popular.Length >= minGroupSize)
            {
                Array.Sort(popular);
                groups[type] = popular;
            }
        }

        var allSorted = all.ToArray();
        Array.Sort(allSorted);
        groups[AllGroup] = allSorted;

        return ToSnapshot(groups, info.LastWriteTimeUtc.Ticks, info.Length);
    }

    private readonly struct RankOrder : IComparer<(long Rank, int Order, double Rating)>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare((long Rank, int Order, double Rating) a, (long Rank, int Order, double Rating) b)
        {
            var byRank = a.Rank.CompareTo(b.Rank);
            return byRank != 0 ? byRank : a.Order.CompareTo(b.Order);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string InternTypeUtf8(utf8z text, int len)
    {
        if (len <= 0)
        {
            return string.Empty;
        }

        ref readonly var first = ref text.GetPinnableReference();
        var utf8 = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in first), len);
        if (utf8.SequenceEqual("manga"u8)) return "manga";
        if (utf8.SequenceEqual("manhwa"u8)) return "manhwa";
        if (utf8.SequenceEqual("manhua"u8)) return "manhua";
        if (utf8.SequenceEqual("oel"u8)) return "oel";
        if (utf8.SequenceEqual("one-shot"u8)) return "one-shot";
        if (utf8.SequenceEqual("doujinshi"u8)) return "doujinshi";
        return Encoding.UTF8.GetString(utf8);
    }

    private static int[] Histogram(double[] ratings)
    {
        var bins = new int[Bins];
        foreach (var rating in ratings)
        {
            if (rating < 50)
            {
                continue;
            }

            bins[Math.Min(Bins - 1, (int)((rating - 50) / 5))]++;
        }

        return bins;
    }

    private static int LowerBound(double[] sorted, double value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (sorted[mid] < value)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}

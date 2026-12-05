using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLitePCL;

namespace Maki.Metadata.Catalogue;

/// <summary>
/// Which credit a name holds on a series. "Studio" in the UI is <see cref="Publisher"/>: MangaBaka
/// carries publishers, not studios, and they are the nearest thing manga has.
/// </summary>
[Flags]
public enum CreditRole : byte
{
    None = 0,
    Author = 1,
    Artist = 2,
    Publisher = 4,
    Creator = Author | Artist,
    Any = Author | Artist | Publisher,
}

/// <summary>A resolved credit: which name, how far off the query was, and how much they made.</summary>
public readonly record struct CreditMatch(int NameId, int Distance, int WorkCount);

/// <summary>
/// Every author, artist and publisher in the dump, in memory, with the series each one is credited
/// on. This is what lets a search answer "junji ito" and what a creator page reads.
///
/// <para>
/// It is held in RAM rather than indexed into the dump because the whole thing is cheap: one scan
/// of <c>series</c> reads 275,197 rows in 2.9 s and yields 906,463 (name, series) pairs over
/// 128,841 distinct names and 1.5 MB of name text. Building it here means the dump's prepare step
/// is untouched and the dumps people already have on disk need no migration.
/// </para>
///
/// <para>
/// Credits are parsed with <c>System.Text.Json</c>, never in SQL. SQLite's <c>json_each</c> throws
/// <c>malformed JSON</c> on some rows of these columns while <c>System.Text.Json</c> read all
/// 275,197 without a single failure, so a SQL-side parse would silently drop creators.
/// </para>
///
/// <para>
/// Names are keyed by <see cref="CatalogueText.RomanizationKey"/>, not by their raw text, so word
/// order, punctuation and romanized long vowels stop splitting one person into several. "Ito,
/// Junji", "Junji Ito" and "Junji Itou" are one creator with one work list rather than three with a
/// fraction each.
/// </para>
///
/// <para>
/// That merge is measured, not assumed. Against the shipped dump it collapses 1,414 names out of
/// 111,631, and the largest merges are all one person written two ways: Gou Nagai with NAGAI Go
/// (250 works between them), Shoutarou Ishinomori with Ishinomori Shotaro (245), Takao Saitou with
/// SAITO Takao (107), Junji Itou with ITO Junji (84). Without it, opening Berserk and clicking
/// "MIURA Kentaro" led to a Kentarou Miura page that did not list Berserk, because the two
/// spellings held different halves of his bibliography. The known cost is that two genuinely
/// different people whose names differ only by a long vowel would merge; single-token pseudonyms
/// like "Yuuki" and "Yuki" are the realistic case, and they were already ambiguous.
/// </para>
///
/// <para>
/// Works are stored in popularity order, which is what a creator page wants by default and what
/// makes capping a huge publisher's list principled rather than arbitrary.
/// </para>
///
/// <para>
/// The three spellings of every name live in <see cref="TextBlob"/>s and the key lookup is a binary
/// search over the keys in sorted order, not a dictionary: three arrays of 111k short strings and a
/// 111k-entry dictionary were most of this index's 33.5 MB.
/// </para>
/// </summary>
public sealed class CreditIndex
{
    /// <summary>Popularity rank standing in for "the dump does not know", so it sorts last.</summary>
    private const int UnknownPopularity = int.MaxValue;

    public static readonly CreditIndex Empty = new(
        TextBlob.Empty, TextBlob.Empty, TextBlob.Empty, [], [], [0], [], [], 0);

    private readonly TextBlob _names;

    /// <summary>Display names folded once at build time, so autocomplete is a scan and not 129k re-folds per keystroke.</summary>
    private readonly TextBlob _normalized;

    private readonly TextBlob _keys;

    /// <summary>Name ids ordered by key, for <see cref="TryResolve"/>'s binary search.</summary>
    private readonly Column<int> _keyOrder;

    private readonly Column<CreditRole> _roles;

    /// <summary>Concatenated work lists; name <c>i</c> owns <c>[_workOffsets[i], _workOffsets[i+1])</c>.</summary>
    private readonly Column<int> _workOffsets;

    /// <summary>MangaBaka ids, which are six figures and fit an int.</summary>
    private readonly Column<int> _works;

    /// <summary>The role held on each entry of <see cref="_works"/>, so <c>artist:</c> can exclude writing credits.</summary>
    private readonly Column<CreditRole> _workRoles;

    private CreditIndex(
        TextBlob names, TextBlob normalized, TextBlob keys, Column<int> keyOrder, Column<CreditRole> roles,
        Column<int> workOffsets, Column<int> works, Column<CreditRole> workRoles, long maxSeriesId)
    {
        _names = names;
        _normalized = normalized;
        _keys = keys;
        _keyOrder = keyOrder;
        _roles = roles;
        _workOffsets = workOffsets;
        _works = works;
        _workRoles = workRoles;
        MaxSeriesId = maxSeriesId;
    }

    internal void WriteTo(BinaryWriter writer)
    {
        _names.WriteTo(writer);
        _normalized.WriteTo(writer);
        _keys.WriteTo(writer);
        SnapshotFile.WriteArray(writer, _keyOrder.AsSpan());
        SnapshotFile.WriteArray(writer, _roles.AsSpan());
        SnapshotFile.WriteArray(writer, _workOffsets.AsSpan());
        SnapshotFile.WriteArray(writer, _works.AsSpan());
        SnapshotFile.WriteArray(writer, _workRoles.AsSpan());
        writer.Write(MaxSeriesId);
    }

    internal static CreditIndex? ReadFrom(BinaryReader reader)
    {
        var names = TextBlob.ReadFrom(reader);
        var normalized = TextBlob.ReadFrom(reader);
        var keys = TextBlob.ReadFrom(reader);
        var keyOrder = SnapshotFile.ReadArray<int>(reader);
        var roles = SnapshotFile.ReadArray<CreditRole>(reader);
        var workOffsets = SnapshotFile.ReadArray<int>(reader);
        var works = SnapshotFile.ReadArray<int>(reader);
        var workRoles = SnapshotFile.ReadArray<CreditRole>(reader);
        var maxSeriesId = reader.ReadInt64();
        var count = names.Count;
        if (normalized.Count != count || keys.Count != count || keyOrder.Length != count
            || roles.Length != count || workOffsets.Length != count + 1
            || workRoles.Length != works.Length || maxSeriesId < 0)
        {
            return null;
        }

        var workOffsetsSpan = workOffsets.AsSpan();
        if (workOffsetsSpan[0] != 0 || workOffsetsSpan[^1] != works.Length)
        {
            return null;
        }

        for (var i = 1; i < workOffsetsSpan.Length; i++)
        {
            if (workOffsetsSpan[i] < workOffsetsSpan[i - 1])
            {
                return null;
            }
        }

        var computedMax = 0;
        foreach (var work in works.Span)
        {
            if (work > computedMax)
            {
                computedMax = work;
            }
        }

        if (computedMax != maxSeriesId || (count == 0 && works.Length != 0))
        {
            return null;
        }

        var keyOrderSpan = keyOrder.AsSpan();
        for (var i = 0; i < count; i++)
        {
            var id = keyOrderSpan[i];
            if ((uint)id >= (uint)count)
            {
                return null;
            }

            if (i > 0 && keys[keyOrderSpan[i - 1]].SequenceCompareTo(keys[id]) >= 0)
            {
                return null;
            }
        }

        return new CreditIndex(names, normalized, keys, keyOrder, roles, workOffsets, works, workRoles, maxSeriesId);
    }

    /// <summary>
    /// The highest MangaBaka id credited to anybody. MangaBaka numbers series as they are added, so
    /// this is how far into the catalogue the index reaches, and anything above a previous value is new.
    /// </summary>
    public long MaxSeriesId { get; }

    public int NameCount => _names.Count;

    /// <summary>True when the work lists are read from a mapped snapshot.</summary>
    internal bool IsMapped => _workOffsets.IsMapped;

    /// <summary>True when the sorted key order is read from a mapped snapshot.</summary>
    internal bool IsKeyOrderMapped => _keyOrder.IsMapped;

    public int PairCount => _works.Length;

    public bool IsEmpty => _names.Count == 0;

    public string NameAt(int nameId) => new(_names[nameId]);

    public CreditRole RolesAt(int nameId) => _roles[nameId];

    /// <summary>
    /// Reads every credit out of the dump. One scan, one pass of parsing, no SQL JSON.
    /// </summary>
    public static CreditIndex Build(SqliteConnection conn, ILogger logger, CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        var scan = ScanDump(conn, ct);
        using var entries = scan.Entries;
        using var roles = scan.Roles;
        if (entries.Count == 0)
        {
            logger.LogInformation("No credits in the dump ({Rows} series scanned)", scan.Rows);
            return Empty;
        }

        var names = scan.Names;
        var keys = scan.Keys;
        var packed = entries.AsSpan();
        var (merged, maxSeriesId) = DeduplicateEntries(packed);

        var workOffsets = new int[names.Count + 1];
        var works = new int[merged];
        var workRoles = new CreditRole[merged];
        SortGroupsAndComputeOffsets(packed[..merged], names.Count, workOffsets);
        for (var i = 0; i < merged; i++)
        {
            works[i] = packed[i].SeriesId;
            workRoles[i] = packed[i].Role;
        }

        var keyOrder = new int[keys.Count];
        FillAndSortKeyOrder(keyOrder, keys);

        var normalized = new string[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            normalized[i] = CatalogueText.Normalize(names[i]);
        }

        logger.LogInformation(
            "Built the credit index: {Names} names over {Pairs} credits from {Rows} series in {Elapsed:F1}s",
            names.Count, merged, scan.Rows, (DateTime.UtcNow - started).TotalSeconds);

        return new CreditIndex(
            new TextBlob(names), new TextBlob(normalized), new TextBlob(keys), keyOrder,
            roles.AsSpan().ToArray(), workOffsets, works, workRoles, maxSeriesId);
    }

    /// <summary>
    /// Builds the credit index directly into a snapshot stream section by section, keeping transient
    /// arrays off the managed LOH and freeing each section's buffers before moving on.
    /// </summary>
    internal static void StreamBuildTo(
        SqliteConnection conn, BinaryWriter writer, ILogger logger, CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        var scan = ScanDump(conn, ct);
        using var entries = scan.Entries;
        using var roles = scan.Roles;
        if (entries.Count == 0)
        {
            logger.LogInformation("No credits in the dump ({Rows} series scanned)", scan.Rows);
            Empty.WriteTo(writer);
            return;
        }

        var names = scan.Names;
        var keys = scan.Keys;
        var nameCount = names.Count;

        // 1. Stream _names and _normalized, then drop the display name strings immediately.
        TextBlob.WriteFromStrings(writer, names);
        TextBlob.WriteNormalizedFromStrings(writer, names);
        names.Clear();

        // 2. Stream _keys and _keyOrder (sorted in a native buffer), then drop keys immediately.
        TextBlob.WriteFromStrings(writer, keys);
        using (var keyOrderBuf = NativeBuffer.Alloc((long)nameCount * sizeof(int)))
        {
            var keyOrderSpan = keyOrderBuf.AsSpan<int>(nameCount);
            FillAndSortKeyOrder(keyOrderSpan, keys);
            keys.Clear();
            SnapshotFile.WriteArray(writer, keyOrderSpan);
        }

        // 3. Stream _roles, then release native roles buffer immediately.
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<CreditRole>)roles.AsSpan());
        roles.Dispose();

        // 4. Deduplicate, sort each creator's works by popularity, and stream offsets/works/workRoles.
        var packed = entries.AsSpan();
        var (merged, maxSeriesId) = DeduplicateEntries(packed);
        var mergedSpan = packed[..merged];

        using (var workOffsetsBuf = NativeBuffer.Alloc((long)(nameCount + 1) * sizeof(int)))
        {
            var workOffsetsSpan = workOffsetsBuf.AsSpan<int>(nameCount + 1);
            SortGroupsAndComputeOffsets(mergedSpan, nameCount, workOffsetsSpan);
            SnapshotFile.WriteArray(writer, workOffsetsSpan);
        }

        StreamWorksAndRoles(writer, mergedSpan);
        writer.Write(maxSeriesId);

        logger.LogInformation(
            "Built the credit index: {Names} names over {Pairs} credits from {Rows} series in {Elapsed:F1}s",
            nameCount, merged, scan.Rows, (DateTime.UtcNow - started).TotalSeconds);
    }

    private readonly record struct DumpScanResult(
        PagedList<string> Names, PagedList<string> Keys, NativeList<CreditRole> Roles, NativeList<Entry> Entries, int Rows);

    private static DumpScanResult ScanDump(SqliteConnection conn, CancellationToken ct)
    {
        NativeList<CreditRole>? roles = null;
        NativeList<Entry>? entries = null;
        NativeList<int>? bestSpelling = null;
        try
        {
            var byKey = new ShardedStringMap<int>(512);
            var names = new PagedList<string>();
            var keys = new PagedList<string>();
            roles = new NativeList<CreditRole>(4096);
            entries = new NativeList<Entry>(65_536);
            bestSpelling = new NativeList<int>(4096);
            // ~657k credits are ~120k distinct trimmed spellings written over and over. Keying by
            // trimmed spelling lets one map both cache RomanizationKey/IsPerson and count how often
            // each spelling of a merged name appears, so the display name is the most common one.
            var seenSpelling = new ShardedStringMap<int>(600);
            var rawCredits = new PagedList<RawCredit>();
            var charScratch = new char[1024];
            var parsedSpans = new List<(int Start, int Length)>(16);
            var fallbackScratch = new List<string>(16);
            var rows = 0;

            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA temp_store = MEMORY";
                pragma.ExecuteNonQuery();
            }

            var source = MangaBakaDumpService.BrowseSource(conn);
            // This build needs every eligible row's credit JSON. A title-index walk turns that
            // into random reads across the multi-GB dump; scan the table in storage order instead.
            // Sort the projected rows afterward to retain title order, which breaks ties between
            // equally common display spellings and assigns name ids used by autocomplete.
            var sql = $"""
                SELECT id, authors, artists, publishers, popularity_global_current
                FROM {source} NOT INDEXED
                WHERE state = 'active' AND type != 'novel'
                ORDER BY title COLLATE NOCASE
                """;
            var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
            raw.sqlite3_busy_timeout(handle, 600_000);
            var prepRc = raw.sqlite3_prepare_v2(handle, sql, out var stmt);
            if (prepRc != raw.SQLITE_OK)
            {
                throw new SqliteException(raw.sqlite3_errmsg(handle).utf8_to_string(), prepRc);
            }

            try
            {
                int stepRc;
                while ((stepRc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    ct.ThrowIfCancellationRequested();
                    rows++;

                    var seriesId = raw.sqlite3_column_int64(stmt, 0);
                    var popularity = raw.sqlite3_column_type(stmt, 4) == raw.SQLITE_NULL
                        ? UnknownPopularity
                        : raw.sqlite3_column_int(stmt, 4);

                    CollectColumn(stmt, 1, publishers: false, CreditRole.Author);
                    CollectColumn(stmt, 2, publishers: false, CreditRole.Artist);
                    CollectColumn(stmt, 3, publishers: true, CreditRole.Publisher);

                    void CollectColumn(sqlite3_stmt s, int col, bool publishers, CreditRole role)
                    {
                        var utf8 = ColumnUtf8(s, col);
                        if (utf8.IsEmpty)
                        {
                            return;
                        }

                        var scratchLen = 0;
                        parsedSpans.Clear();
                        if (TryParseUtf8Spans(utf8, publishers, ref charScratch, ref scratchLen, parsedSpans))
                        {
                            for (var i = 0; i < parsedSpans.Count; i++)
                            {
                                var (start, len) = parsedSpans[i];
                                CollectSpan(charScratch.AsSpan(start, len), role);
                            }

                            return;
                        }

                        // Malformed JSON or invalid UTF-8 fallback: decode with U+FFFD replacement
                        // and re-parse, matching the previous string fallback.
                        ParseCreditsInto(Encoding.UTF8.GetString(utf8), publishers, fallbackScratch);
                        for (var i = 0; i < fallbackScratch.Count; i++)
                        {
                            CollectSpan(fallbackScratch[i].AsSpan().Trim(), role);
                        }
                    }

                    void CollectSpan(ReadOnlySpan<char> spellingSpan, CreditRole role)
                    {
                        if (spellingSpan.IsEmpty)
                        {
                            return;
                        }

                        if (!seenSpelling.TryGetValue(spellingSpan, out var creditIdx))
                        {
                            var spelling = new string(spellingSpan);
                            creditIdx = rawCredits.Count;
                            rawCredits.Add(new RawCredit(
                                spelling,
                                MangaBaka.CreditNames.IsPerson(spelling),
                                CatalogueText.RomanizationKey(spelling)));
                            seenSpelling.Set(spelling, creditIdx);
                        }

                        ref var credit = ref rawCredits.RefAt(creditIdx);

                        // A publisher is never a person, so the placeholder list only applies to the
                        // writer and artist columns.
                        if (role != CreditRole.Publisher && !credit.IsPerson)
                        {
                            return;
                        }

                        if (credit.Key.Length == 0)
                        {
                            return;
                        }

                        // The name is registered on the first credit that is kept, never on one
                        // skipped above, so ids come out in the order they did.
                        if (credit.NameId < 0)
                        {
                            if (!byKey.TryGetValue(credit.Key, out var id))
                            {
                                id = names.Count;
                                byKey.Set(credit.Key, id);
                                names.Add(credit.Spelling);
                                keys.Add(credit.Key);
                                roles.Add(CreditRole.None);
                                bestSpelling.Add(0);
                            }

                            credit.NameId = id;
                        }

                        var nameId = credit.NameId;
                        var seen = ++credit.Count;
                        ref var best = ref bestSpelling.AsSpan()[nameId];
                        if (seen > best)
                        {
                            best = seen;
                            names[nameId] = credit.Spelling;
                        }

                        roles.AsSpan()[nameId] |= role;
                        entries.Add(new Entry(nameId, checked((int)seriesId), popularity, role));
                    }
                }

                if (stepRc != raw.SQLITE_DONE)
                {
                    throw new SqliteException(raw.sqlite3_errmsg(handle).utf8_to_string(), stepRc);
                }
            }
            finally
            {
                stmt.Dispose();
            }

            return new DumpScanResult(names, keys, roles, entries, rows);
        }
        catch
        {
            entries?.Dispose();
            roles?.Dispose();
            throw;
        }
        finally
        {
            bestSpelling?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> ColumnUtf8(sqlite3_stmt stmt, int col)
    {
        if (raw.sqlite3_column_type(stmt, col) == raw.SQLITE_NULL)
        {
            return default;
        }

        // sqlite3_column_text converts UTF-16 SQLite databases to UTF-8 automatically.
        var text = raw.sqlite3_column_text(stmt, col);
        var len = raw.sqlite3_column_bytes(stmt, col);
        if (len <= 0)
        {
            return default;
        }

        ref readonly var first = ref text.GetPinnableReference();
        return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in first), len);
    }

    private static (int Merged, long MaxSeriesId) DeduplicateEntries(Span<Entry> packed)
    {
        // Group by name, then dedupe (name, series) so somebody credited as both writer and artist
        // on one title is one work with two roles rather than two works.
        packed.Sort(default(NameSeriesOrder));

        var merged = 0;
        var maxSeriesId = 0;
        for (var i = 0; i < packed.Length; i++)
        {
            if (merged > 0 &&
                packed[merged - 1].NameId == packed[i].NameId &&
                packed[merged - 1].SeriesId == packed[i].SeriesId)
            {
                packed[merged - 1] = packed[merged - 1] with { Role = packed[merged - 1].Role | packed[i].Role };
                continue;
            }

            var entry = packed[i];
            if (entry.SeriesId > maxSeriesId)
            {
                maxSeriesId = entry.SeriesId;
            }

            packed[merged++] = entry;
        }

        return (merged, maxSeriesId);
    }

    private static void SortGroupsAndComputeOffsets(Span<Entry> packed, int nameCount, Span<int> workOffsets)
    {
        var cursor = 0;
        var nextName = 0;
        while (cursor < packed.Length)
        {
            var nameId = packed[cursor].NameId;
            var end = cursor;
            while (end < packed.Length && packed[end].NameId == nameId)
            {
                end++;
            }

            // Popularity rank ascending, 1 being the most popular, unknown last. This is the order
            // a creator page shows and the order a cap keeps the head of.
            packed.Slice(cursor, end - cursor).Sort(default(PopularityOrder));

            // Names with no credits cannot happen, but the offsets still have to cover every id.
            while (nextName <= nameId)
            {
                workOffsets[nextName++] = cursor;
            }

            cursor = end;
        }

        while (nextName <= nameCount)
        {
            workOffsets[nextName++] = packed.Length;
        }
    }

    private static void FillAndSortKeyOrder(Span<int> keyOrder, PagedList<string> keys)
    {
        for (var i = 0; i < keyOrder.Length; i++)
        {
            keyOrder[i] = i;
        }

        keyOrder.Sort(new KeyOrderComparer(keys));
    }

    private static void StreamWorksAndRoles(BinaryWriter writer, ReadOnlySpan<Entry> packed)
    {
        var stream = writer.BaseStream;

        SnapshotFile.WriteArrayHeader(writer, packed.Length);
        var intBuf = new int[16 * 1024]; // 64 KB on SOH
        var offset = 0;
        while (offset < packed.Length)
        {
            var take = Math.Min(intBuf.Length, packed.Length - offset);
            for (var i = 0; i < take; i++)
            {
                intBuf[i] = packed[offset + i].SeriesId;
            }

            stream.Write(MemoryMarshal.AsBytes(intBuf.AsSpan(0, take)));
            offset += take;
        }

        SnapshotFile.WriteArrayHeader(writer, packed.Length);
        var roleBuf = new CreditRole[64 * 1024]; // 64 KB on SOH
        offset = 0;
        while (offset < packed.Length)
        {
            var take = Math.Min(roleBuf.Length, packed.Length - offset);
            for (var i = 0; i < take; i++)
            {
                roleBuf[i] = packed[offset + i].Role;
            }

            stream.Write(MemoryMarshal.AsBytes(roleBuf.AsSpan(0, take)));
            offset += take;
        }
    }

    /// <summary>How many works this name holds in any of <paramref name="roles"/>.</summary>
    public int WorkCountOf(int nameId, CreditRole roles = CreditRole.Any)
    {
        var from = _workOffsets[nameId];
        var to = _workOffsets[nameId + 1];
        if (roles == CreditRole.Any)
        {
            return to - from;
        }

        var count = 0;
        for (var i = from; i < to; i++)
        {
            if ((_workRoles[i] & roles) != 0)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>This name's MangaBaka series ids, most popular first.</summary>
    public long[] WorksOf(int nameId, CreditRole roles = CreditRole.Any)
    {
        var from = _workOffsets[nameId];
        var to = _workOffsets[nameId + 1];
        if (roles == CreditRole.Any)
        {
            var all = new long[to - from];
            for (var i = from; i < to; i++)
            {
                all[i - from] = _works[i];
            }

            return all;
        }

        var kept = new List<long>(to - from);
        for (var i = from; i < to; i++)
        {
            if ((_workRoles[i] & roles) != 0)
            {
                kept.Add(_works[i]);
            }
        }

        return [.. kept];
    }

    /// <summary>
    /// Exact match on the merged name key, so word order, punctuation and romanized long vowels do
    /// not matter.
    /// </summary>
    public bool TryResolve(string? name, CreditRole roles, out int nameId)
    {
        nameId = -1;
        var key = CatalogueText.RomanizationKey(name);
        if (key.Length == 0 || FindKey(key) is not { } candidate)
        {
            return false;
        }

        if ((_roles[candidate] & roles) == 0)
        {
            return false;
        }

        nameId = candidate;
        return true;
    }

    private int? FindKey(ReadOnlySpan<char> key)
    {
        var low = 0;
        var high = _keyOrder.Length - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            var order = _keys[_keyOrder[mid]].SequenceCompareTo(key);
            if (order == 0)
            {
                return _keyOrder[mid];
            }

            if (order < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return null;
    }

    /// <summary>
    /// <see cref="TryResolve"/>, then the nearest name within <paramref name="maxDistance"/> edits
    /// if that missed, so <c>author:junji itoo</c> still lands. Ties break on work count, since the
    /// creator somebody is more likely to have meant is the one with more to find.
    /// </summary>
    public bool TryResolveFuzzy(string? name, CreditRole roles, int maxDistance, out int nameId)
    {
        if (TryResolve(name, roles, out nameId))
        {
            return true;
        }

        nameId = -1;
        if (maxDistance <= 0 || IsEmpty)
        {
            return false;
        }

        var key = CatalogueText.RomanizationKey(name);
        if (key.Length == 0 || key.Length > CatalogueText.MaxComparableLength)
        {
            return false;
        }

        var scratch = CatalogueText.RentScratch(key.Length);
        var bestDistance = maxDistance + 1;
        var bestWorks = -1;

        for (var i = 0; i < _keys.Count; i++)
        {
            if ((_roles[i] & roles) == 0 || Math.Abs(_keys.LengthAt(i) - key.Length) > maxDistance)
            {
                continue;
            }

            var distance = CatalogueText.BoundedDistance<char>(_keys[i], key, maxDistance, scratch);
            if (distance > maxDistance)
            {
                continue;
            }

            var works = _workOffsets[i + 1] - _workOffsets[i];
            if (distance < bestDistance || (distance == bestDistance && works > bestWorks))
            {
                bestDistance = distance;
                bestWorks = works;
                nameId = i;
            }
        }

        return nameId >= 0;
    }

    /// <summary>
    /// The longest run of consecutive <paramref name="tokens"/> that names a credit.
    ///
    /// <para>
    /// Longest wins, and that is the whole point. "uzumaki junji ito" contains the run "junji ito",
    /// which resolves, while the full three-token run does not, so the query keeps its title word
    /// for the dense and lexical channels and still finds the author. A rule that only matched the
    /// whole query would miss it.
    /// </para>
    ///
    /// <para>
    /// A run shorter than <paramref name="minRunTokens"/> only counts when it is the entire query,
    /// and that rule is not optional. The dump credits people whose whole name is one ordinary
    /// word: there is a creator called "Akira" with 33 works and one called "Winter" with one, so
    /// without it "akira otomo" pulls in a stranger's bibliography instead of finding the manga,
    /// and "girls camping alone in winter near mount fuji" quietly acquires a credit channel. A
    /// single-token query is still allowed to name somebody, since that is all the user gave us.
    /// </para>
    /// </summary>
    public bool TryMatchLongestRun(
        IReadOnlyList<string> tokens, CreditRole roles, int minRunChars, int minRunTokens,
        out CreditMatch match, out int runStart, out int runLength)
    {
        match = default;
        runStart = 0;
        runLength = 0;

        for (var length = tokens.Count; length >= 1; length--)
        {
            if (length < minRunTokens && length != tokens.Count)
            {
                break;
            }

            for (var start = 0; start + length <= tokens.Count; start++)
            {
                var chars = 0;
                for (var i = start; i < start + length; i++)
                {
                    chars += tokens[i].Length;
                }

                if (chars < minRunChars)
                {
                    continue;
                }

                var run = string.Join(' ', tokens.Skip(start).Take(length));
                if (!TryResolve(run, roles, out var nameId))
                {
                    continue;
                }

                match = new CreditMatch(nameId, 0, WorkCountOf(nameId, roles));
                runStart = start;
                runLength = length;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Names to offer for a partly typed one, best first. A linear pass over ~129k short strings,
    /// which is a couple of milliseconds and cheaper than carrying a prefix structure that only
    /// this endpoint would use.
    /// </summary>
    public IReadOnlyList<CreditMatch> Suggest(string? query, CreditRole roles, int limit)
    {
        var needle = CatalogueText.Normalize(query);
        if (needle.Length == 0 || IsEmpty)
        {
            return [];
        }

        var hits = new List<(int NameId, int Rank, int Works)>();
        var wordStart = ' ' + needle;
        for (var i = 0; i < _names.Count; i++)
        {
            if ((_roles[i] & roles) == 0)
            {
                continue;
            }

            var normalized = _normalized[i];

            // Two tiers only, not one per match shape. Finer tiers rank an exact but obscure name
            // above the prolific one somebody almost certainly meant: the dump holds a one-work
            // creator called "Junji" and it was beating Junji Itou's 83, and "Urasawa Bunny" was
            // beating Naoki Urasawa because it happened to match at the start of the string.
            int rank;
            if (normalized.StartsWith(needle, StringComparison.Ordinal) ||
                normalized.Contains(wordStart, StringComparison.Ordinal))
            {
                rank = 0;
            }
            else if (normalized.Contains(needle, StringComparison.Ordinal))
            {
                rank = 1;
            }
            else
            {
                continue;
            }

            hits.Add((i, rank, _workOffsets[i + 1] - _workOffsets[i]));
        }

        hits.Sort(static (a, b) =>
        {
            var byRank = a.Rank.CompareTo(b.Rank);
            return byRank != 0 ? byRank : b.Works.CompareTo(a.Works);
        });

        return hits
            .Take(Math.Max(1, limit))
            .Select(h => new CreditMatch(h.NameId, h.Rank, WorkCountOf(h.NameId, roles)))
            .ToList();
    }

    /// <summary>What one distinct trimmed credit spelling resolves to; see the build loop.</summary>
    private struct RawCredit(string spelling, bool isPerson, string key)
    {
        public string Spelling { get; } = spelling;
        public bool IsPerson { get; } = isPerson;
        public string Key { get; } = key;
        public int NameId = -1;
        public int Count;
    }

    internal static List<string> ParseSpansForTest(ReadOnlySpan<byte> utf8, bool publishers)
    {
        var scratch = new char[64];
        var scratchLen = 0;
        var spans = new List<(int Start, int Length)>();
        var result = new List<string>();
        if (TryParseUtf8Spans(utf8, publishers, ref scratch, ref scratchLen, spans))
        {
            for (var i = 0; i < spans.Count; i++)
            {
                var (start, len) = spans[i];
                result.Add(new string(scratch.AsSpan(start, len)));
            }

            return result;
        }

        ParseCreditsInto(Encoding.UTF8.GetString(utf8), publishers, result);
        for (var i = 0; i < result.Count; i++)
        {
            result[i] = result[i].Trim();
        }

        return result;
    }

    private static bool TryParseUtf8Spans(
        ReadOnlySpan<byte> utf8,
        bool publishers,
        ref char[] scratch,
        ref int scratchLen,
        List<(int Start, int Length)> output)
    {
        output.Clear();
        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return true;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                int start = -1, len = 0;
                if (reader.TokenType == JsonTokenType.String)
                {
                    AppendJsonString(ref reader, ref scratch, ref scratchLen, out start, out len);
                }
                else if (reader.TokenType == JsonTokenType.StartObject && publishers)
                {
                    ReadLastNamePropertySpan(ref reader, ref scratch, ref scratchLen, out start, out len);
                }
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }

                if (start >= 0)
                {
                    TrimBounds(scratch, ref start, ref len);
                    if (len > 0)
                    {
                        output.Add((start, len));
                    }
                }
            }

            // Trailing content after the array is invalid JSON, which the document version refused.
            reader.Read();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            output.Clear();
            return false;
        }
    }

    private static void ReadLastNamePropertySpan(
        ref Utf8JsonReader reader,
        ref char[] scratch,
        ref int scratchLen,
        out int nameStart,
        out int nameLen)
    {
        nameStart = -1;
        nameLen = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isName = reader.ValueTextEquals("name"u8);
            reader.Read();
            if (isName)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    AppendJsonString(ref reader, ref scratch, ref scratchLen, out nameStart, out nameLen);
                }
                else
                {
                    nameStart = -1;
                    nameLen = 0;
                }
            }

            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }
        }
    }

    private static void AppendJsonString(
        ref Utf8JsonReader reader,
        ref char[] scratch,
        ref int scratchLen,
        out int start,
        out int len)
    {
        start = scratchLen;
        if (!reader.ValueIsEscaped && !reader.HasValueSequence)
        {
            var rawBytes = reader.ValueSpan;
            var maxChars = Encoding.UTF8.GetMaxCharCount(rawBytes.Length);
            EnsureScratch(ref scratch, scratchLen + maxChars);
            len = Encoding.UTF8.GetChars(rawBytes, scratch.AsSpan(scratchLen));
            scratchLen += len;
            return;
        }

        var decoded = reader.GetString();
        if (string.IsNullOrEmpty(decoded))
        {
            len = 0;
            return;
        }

        EnsureScratch(ref scratch, scratchLen + decoded.Length);
        decoded.CopyTo(scratch.AsSpan(scratchLen));
        len = decoded.Length;
        scratchLen += len;
    }

    private static void EnsureScratch(ref char[] scratch, int needed)
    {
        if (needed <= scratch.Length)
        {
            return;
        }

        var next = Math.Max(needed, scratch.Length * 2);
        Array.Resize(ref scratch, next);
    }

    private static void TrimBounds(char[] scratch, ref int start, ref int len)
    {
        var end = start + len;
        while (start < end && char.IsWhiteSpace(scratch[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(scratch[end - 1]))
        {
            end--;
        }

        len = end - start;
    }

    /// <summary><c>authors</c> and <c>artists</c> are plain JSON string arrays.</summary>
    internal static List<string> ParseNames(string? json) => ParseCredits(json, publishers: false);

    /// <summary>
    /// <c>publishers</c> holds objects (<c>{"name","note","type"}</c>), and occasionally bare
    /// strings. Mirrors <c>MangaBakaLocalStore.ParsePublishers</c>, which surfaces the same names on
    /// the detail card.
    /// </summary>
    internal static List<string> ParsePublisherNames(string? json) => ParseCredits(json, publishers: true);

    /// <summary>
    /// Streams the array with <see cref="Utf8JsonReader"/> rather than building a
    /// <see cref="JsonDocument"/> per column: the build parses about 830k of these. It answers exactly
    /// what the document version did: nothing for a value that is not an array or not valid JSON
    /// (one unreadable column of one row, not a reason to lose the row's other credits), and for a
    /// publisher object with a repeated <c>name</c>, the last one, as
    /// <see cref="JsonElement.TryGetProperty(string, out JsonElement)"/> does.
    /// </summary>
    private static List<string> ParseCredits(string? json, bool publishers)
    {
        var names = new List<string>();
        ParseCreditsInto(json, publishers, names);
        return names;
    }

    private static void ParseCreditsInto(string? json, bool publishers, List<string> names)
    {
        names.Clear();
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        var max = Encoding.UTF8.GetMaxByteCount(json.Length);
        var rented = max > 512 ? ArrayPool<byte>.Shared.Rent(max) : null;
        Span<byte> buffer = rented ?? stackalloc byte[512];
        try
        {
            if (!TryParseUtf8(buffer[..Encoding.UTF8.GetBytes(json, buffer)], publishers, names))
            {
                names.Clear();
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Parses the names in <paramref name="utf8"/> into <paramref name="names"/>; false when it is not valid JSON.</summary>
    private static bool TryParseUtf8(ReadOnlySpan<byte> utf8, bool publishers, List<string> names)
    {
        names.Clear();
        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return true;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var name = reader.TokenType switch
                {
                    JsonTokenType.String => reader.GetString(),
                    JsonTokenType.StartObject when publishers => LastNameProperty(ref reader),
                    _ => null,
                };

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }

            // Trailing content after the array is invalid JSON, which the document version refused.
            reader.Read();
            return true;
        }
        catch (JsonException)
        {
            names.Clear();
            return false;
        }
    }

    /// <summary>Reads an object through its end, returning its last <c>name</c> when that is a string.</summary>
    private static string? LastNameProperty(ref Utf8JsonReader reader)
    {
        string? name = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isName = reader.ValueTextEquals("name"u8);
            reader.Read();
            if (isName)
            {
                name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }

            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }
        }

        return name;
    }

    private readonly record struct Entry(int NameId, int SeriesId, int Popularity, CreditRole Role);

    private readonly struct NameSeriesOrder : IComparer<Entry>
    {
        public int Compare(Entry a, Entry b)
        {
            var byName = a.NameId.CompareTo(b.NameId);
            return byName != 0 ? byName : a.SeriesId.CompareTo(b.SeriesId);
        }
    }

    private readonly struct PopularityOrder : IComparer<Entry>
    {
        public int Compare(Entry a, Entry b)
        {
            var byPopularity = a.Popularity.CompareTo(b.Popularity);
            return byPopularity != 0 ? byPopularity : a.SeriesId.CompareTo(b.SeriesId);
        }
    }

    private readonly struct KeyOrderComparer(PagedList<string> keys) : IComparer<int>
    {
        public int Compare(int a, int b) => keys[a].AsSpan().SequenceCompareTo(keys[b].AsSpan());
    }

    /// <summary>Role name as it appears on the wire, for the API and the creator page.</summary>
    public static string RoleLabel(CreditRole role) => role switch
    {
        CreditRole.Author => "author",
        CreditRole.Artist => "artist",
        CreditRole.Publisher => "studio",
        _ => role.ToString().ToLowerInvariant(),
    };

    /// <summary>Parses a wire role name. Unknown or missing means every role.</summary>
    public static CreditRole ParseRole(string? role) =>
        role?.Trim().ToLowerInvariant() switch
        {
            "author" => CreditRole.Author,
            "artist" => CreditRole.Artist,
            "studio" or "publisher" => CreditRole.Publisher,
            "creator" => CreditRole.Creator,
            _ => CreditRole.Any,
        };

    /// <summary>The roles a name holds, as wire labels, for a creator header.</summary>
    public IReadOnlyList<string> RoleLabelsAt(int nameId)
    {
        var held = _roles[nameId];
        var labels = new List<string>(3);
        foreach (var role in new[] { CreditRole.Author, CreditRole.Artist, CreditRole.Publisher })
        {
            if ((held & role) != 0)
            {
                labels.Add(RoleLabel(role));
            }
        }

        return labels;
    }
}

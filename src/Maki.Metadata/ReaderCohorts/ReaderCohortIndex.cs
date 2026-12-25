using System.Runtime.InteropServices;

namespace Maki.Metadata.ReaderCohorts;

/// <summary>
/// What one reader cohort scored and finished for one series. <see cref="Mean"/> is null when the
/// cohort finished the series often enough to count but did not rate it often enough to average.
/// </summary>
public readonly record struct CohortEntry(int Cohort, int Completions, int Raters, float? Mean);

/// <summary>
/// The immutable, process-wide view of <c>reader-cohorts.db</c>: how many readers are in each
/// cohort, what each cohort finished and scored, and the same over all readers as a baseline.
///
/// <para>
/// <b>Item-major, not cohort-major.</b> Placing a reader looks up every series they have finished
/// and needs that series' row in <em>every</em> cohort at once, which is one lookup here and
/// <see cref="CohortCount"/> lookups under the obvious layout. The rail wants the opposite order,
/// but it scans the whole structure anyway, so it pays nothing for the transpose while placement —
/// which runs per request — pays a lot.
/// </para>
///
/// <para>
/// Keyed on MangaBaka ids, like every other artifact, with one slot per series in ascending id
/// order, so a lookup is a binary search rather than a dictionary. Built only by
/// <see cref="ReaderCohortIndexBuilder"/>; the columns are either heap arrays or slices of a mapped
/// snapshot (<see cref="SnapshotFile"/>). Counts pack into <c>ushort</c> when every count fits and
/// means pack into a <c>ushort</c> index over an exact <c>float32</c> dictionary when distinct
/// non-null means fit, falling back to <c>int</c> / <c>float</c> otherwise (100% bit-exact in both
/// modes.
/// </para>
/// </summary>
public sealed class ReaderCohortIndex
{
    private readonly Column<long> _ids;

    // Global row per slot. Narrow counts use ushort when every count fits (<= 65,535), else int.
    // Dict means store a 1-based ushort index into _meanDict (0 = null) when distinct non-null
    // float32 means fit in ushort, else raw float (0 = null).
    private readonly bool _isNarrowCounts;
    private readonly Column<ushort> _globalCompletionsNarrow;
    private readonly Column<ushort> _globalRatersNarrow;
    private readonly Column<int> _globalCompletionsWide;
    private readonly Column<int> _globalRatersWide;

    private readonly bool _isDictMeans;
    private readonly Column<float> _meanDict;
    private readonly Column<ushort> _globalMeanIdx;
    private readonly Column<float> _globalMeanWide;

    // CSR over the cohort rows, in slot order.
    private readonly Column<int> _offsets;
    private readonly Column<byte> _entryCohort;
    private readonly Column<ushort> _entryCompletionsNarrow;
    private readonly Column<ushort> _entryRatersNarrow;
    private readonly Column<int> _entryCompletionsWide;
    private readonly Column<int> _entryRatersWide;
    private readonly Column<ushort> _entryMeanIdx;
    private readonly Column<float> _entryMeanWide;

    internal ReaderCohortIndex(
        Column<long> ids,
        Column<int> globalCompletions,
        Column<int> globalRaters,
        Column<float> globalMean,
        Column<int> offsets,
        Column<byte> entryCohort,
        Column<int> entryCompletions,
        Column<int> entryRaters,
        Column<float> entryMean,
        int[] cohortReaders,
        int completionP99,
        DateTime? generatedAt)
        : this(
            ids,
            isNarrowCounts: false,
            default, default, globalCompletions, globalRaters,
            isDictMeans: false,
            default, default, globalMean,
            offsets, entryCohort,
            default, default, entryCompletions, entryRaters,
            default, entryMean,
            cohortReaders, completionP99, generatedAt)
    {
    }

    private ReaderCohortIndex(
        Column<long> ids,
        bool isNarrowCounts,
        Column<ushort> globalCompletionsNarrow,
        Column<ushort> globalRatersNarrow,
        Column<int> globalCompletionsWide,
        Column<int> globalRatersWide,
        bool isDictMeans,
        Column<float> meanDict,
        Column<ushort> globalMeanIdx,
        Column<float> globalMeanWide,
        Column<int> offsets,
        Column<byte> entryCohort,
        Column<ushort> entryCompletionsNarrow,
        Column<ushort> entryRatersNarrow,
        Column<int> entryCompletionsWide,
        Column<int> entryRatersWide,
        Column<ushort> entryMeanIdx,
        Column<float> entryMeanWide,
        int[] cohortReaders,
        int completionP99,
        DateTime? generatedAt)
    {
        _ids = ids;
        _isNarrowCounts = isNarrowCounts;
        _globalCompletionsNarrow = globalCompletionsNarrow;
        _globalRatersNarrow = globalRatersNarrow;
        _globalCompletionsWide = globalCompletionsWide;
        _globalRatersWide = globalRatersWide;
        _isDictMeans = isDictMeans;
        _meanDict = meanDict;
        _globalMeanIdx = globalMeanIdx;
        _globalMeanWide = globalMeanWide;
        _offsets = offsets;
        _entryCohort = entryCohort;
        _entryCompletionsNarrow = entryCompletionsNarrow;
        _entryRatersNarrow = entryRatersNarrow;
        _entryCompletionsWide = entryCompletionsWide;
        _entryRatersWide = entryRatersWide;
        _entryMeanIdx = entryMeanIdx;
        _entryMeanWide = entryMeanWide;
        CohortReaders = cohortReaders;
        CompletionP99 = completionP99;
        GeneratedAt = generatedAt;
        TotalReaders = cohortReaders.Sum();
    }

    /// <summary>Series this index carries a row of any kind for.</summary>
    public int Count => _ids.Length;

    public int CohortCount => CohortReaders.Length;

    /// <summary>How many readers each cohort holds. Index is the cohort id.</summary>
    public int[] CohortReaders { get; }

    /// <summary>Readers across every cohort, i.e. the denominator of a global completion rate.</summary>
    public int TotalReaders { get; }

    /// <summary>
    /// 99th percentile of the global completion counts, computed at build time over the whole
    /// distribution. The taste page scales against this rather than the maximum, which is one
    /// megahit.
    /// </summary>
    public int CompletionP99 { get; }

    public DateTime? GeneratedAt { get; }

    /// <summary>Cohort rows carried, summed over every series.</summary>
    public int EntryCount => _entryCohort.Length;

    /// <summary>True when the columns are read from a mapped snapshot.</summary>
    internal bool IsMapped => _offsets.IsMapped;

    internal bool IsNarrowCounts => _isNarrowCounts;

    internal bool IsDictMeans => _isDictMeans;

    public bool TryGetSlot(long mangaBakaId, out int slot)
    {
        slot = _ids.Span.BinarySearch(mangaBakaId);
        return slot >= 0;
    }

    public long IdAt(int slot) => _ids[slot];

    /// <summary>Distinct readers across every cohort who finished this series. Zero is a real answer.</summary>
    public int GlobalCompletionsAt(int slot) =>
        _isNarrowCounts ? _globalCompletionsNarrow[slot] : _globalCompletionsWide[slot];

    public int GlobalRatersAt(int slot) =>
        _isNarrowCounts ? _globalRatersNarrow[slot] : _globalRatersWide[slot];

    /// <summary>The average score every rating reader gave, or null when too few of them rated it.</summary>
    public float? GlobalMeanAt(int slot)
    {
        if (_isDictMeans)
        {
            var idx = _globalMeanIdx[slot];
            return idx > 0 ? _meanDict[idx - 1] : null;
        }

        return _globalMeanWide[slot] > 0 ? _globalMeanWide[slot] : null;
    }

    /// <summary>
    /// Share of all readers who finished this series. The denominator that turns a cohort's own
    /// rate into a lift.
    /// </summary>
    public double GlobalRateAt(int slot) =>
        TotalReaders <= 0 ? 0 : GlobalCompletionsAt(slot) / (double)TotalReaders;

    /// <summary>Where the entries of a slot start; they run up to where the next slot's do.</summary>
    public int FirstEntryAt(int slot) => _offsets[slot];

    public int EntryCohortAt(int e) => _entryCohort[e];

    public int EntryCompletionsAt(int e) =>
        _isNarrowCounts ? _entryCompletionsNarrow[e] : _entryCompletionsWide[e];

    private int EntryRatersAt(int e) =>
        _isNarrowCounts ? _entryRatersNarrow[e] : _entryRatersWide[e];

    private float? EntryMeanAt(int e)
    {
        if (_isDictMeans)
        {
            var idx = _entryMeanIdx[e];
            return idx > 0 ? _meanDict[idx - 1] : null;
        }

        return _entryMeanWide[e] > 0 ? _entryMeanWide[e] : null;
    }

    /// <summary>Every cohort that carries a row for this series. Usually a handful, never all of them.</summary>
    public IEnumerable<CohortEntry> EntriesAt(int slot)
    {
        for (var e = _offsets[slot]; e < _offsets[slot + 1]; e++)
        {
            yield return new CohortEntry(
                _entryCohort[e], EntryCompletionsAt(e), EntryRatersAt(e), EntryMeanAt(e));
        }
    }

    /// <summary>
    /// One cohort's row for one series, or null when that cohort has none. Linear over the series'
    /// own entries, which is a handful.
    /// </summary>
    public CohortEntry? EntryAt(int slot, int cohort)
    {
        for (var e = _offsets[slot]; e < _offsets[slot + 1]; e++)
        {
            if (_entryCohort[e] == cohort)
            {
                return new CohortEntry(
                    cohort, EntryCompletionsAt(e), EntryRatersAt(e), EntryMeanAt(e));
            }
        }

        return null;
    }

    /// <summary>
    /// Walks every cohort row in the index, handing back the slot it belongs to.
    /// </summary>
    public void ForEachEntry(Action<int, CohortEntry> visit)
    {
        for (var slot = 0; slot < _ids.Length; slot++)
        {
            for (var e = _offsets[slot]; e < _offsets[slot + 1]; e++)
            {
                visit(
                    slot,
                    new CohortEntry(
                        _entryCohort[e], EntryCompletionsAt(e), EntryRatersAt(e), EntryMeanAt(e)));
            }
        }
    }

    internal void WriteTo(BinaryWriter writer)
    {
        if (_isNarrowCounts || _isDictMeans)
        {
            WriteRaw(
                writer,
                _ids.AsSpan(),
                _isNarrowCounts,
                _globalCompletionsNarrow.AsSpan(),
                _globalRatersNarrow.AsSpan(),
                _globalCompletionsWide.AsSpan(),
                _globalRatersWide.AsSpan(),
                _isDictMeans,
                _meanDict.AsSpan(),
                _globalMeanIdx.AsSpan(),
                _globalMeanWide.AsSpan(),
                _offsets.AsSpan(),
                _entryCohort.AsSpan(),
                _entryCompletionsNarrow.AsSpan(),
                _entryRatersNarrow.AsSpan(),
                _entryCompletionsWide.AsSpan(),
                _entryRatersWide.AsSpan(),
                _entryMeanIdx.AsSpan(),
                _entryMeanWide.AsSpan(),
                CohortReaders,
                CompletionP99,
                GeneratedAt);
            return;
        }

        WriteCompact(
            writer,
            _ids.AsSpan(),
            _globalCompletionsWide.AsSpan(),
            _globalRatersWide.AsSpan(),
            _globalMeanWide.AsSpan(),
            _offsets.AsSpan(),
            _entryCohort.AsSpan(),
            _entryCompletionsWide.AsSpan(),
            _entryRatersWide.AsSpan(),
            _entryMeanWide.AsSpan(),
            CohortReaders,
            CompletionP99,
            GeneratedAt);
    }

    /// <summary>
    /// Writes exact compact v2 snapshot columns from wide spans, choosing narrow <c>ushort</c> counts
    /// when every count fits and an exact <c>float32</c> mean dictionary when distinct non-null
    /// means fit in <c>ushort</c>.
    /// </summary>
    internal static void WriteCompact(
        BinaryWriter writer,
        ReadOnlySpan<long> ids,
        ReadOnlySpan<int> globalCompletions,
        ReadOnlySpan<int> globalRaters,
        ReadOnlySpan<float> globalMean,
        ReadOnlySpan<int> offsets,
        ReadOnlySpan<byte> entryCohort,
        ReadOnlySpan<int> entryCompletions,
        ReadOnlySpan<int> entryRaters,
        ReadOnlySpan<float> entryMean,
        ReadOnlySpan<int> cohortReaders,
        int completionP99,
        DateTime? generatedAt)
    {
        var narrowCounts = FitsUShort(globalCompletions) && FitsUShort(globalRaters)
            && FitsUShort(entryCompletions) && FitsUShort(entryRaters);

        var meanLookup = new Dictionary<int, ushort>(4096);
        var meanDictList = new List<float>(4096);
        var useDictMeans = TryBuildMeanDict(globalMean, meanLookup, meanDictList)
            && TryBuildMeanDict(entryMean, meanLookup, meanDictList);

        SnapshotFile.WriteArray(writer, ids);
        writer.Write(narrowCounts);
        if (narrowCounts)
        {
            WriteNarrowColumn(writer, globalCompletions);
            WriteNarrowColumn(writer, globalRaters);
        }
        else
        {
            SnapshotFile.WriteArray(writer, globalCompletions);
            SnapshotFile.WriteArray(writer, globalRaters);
        }

        writer.Write(useDictMeans);
        if (useDictMeans)
        {
            SnapshotFile.WriteArray(writer, CollectionsMarshal.AsSpan(meanDictList));
            WriteMeanIndexColumn(writer, globalMean, meanLookup);
        }
        else
        {
            SnapshotFile.WriteArray(writer, globalMean);
        }

        SnapshotFile.WriteArray(writer, offsets);
        SnapshotFile.WriteArray(writer, entryCohort);
        if (narrowCounts)
        {
            WriteNarrowColumn(writer, entryCompletions);
            WriteNarrowColumn(writer, entryRaters);
        }
        else
        {
            SnapshotFile.WriteArray(writer, entryCompletions);
            SnapshotFile.WriteArray(writer, entryRaters);
        }

        if (useDictMeans)
        {
            WriteMeanIndexColumn(writer, entryMean, meanLookup);
        }
        else
        {
            SnapshotFile.WriteArray(writer, entryMean);
        }

        SnapshotFile.WriteArray(writer, cohortReaders);
        writer.Write(completionP99);
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
    }

    private static void WriteRaw(
        BinaryWriter writer,
        ReadOnlySpan<long> ids,
        bool narrowCounts,
        ReadOnlySpan<ushort> globalCompletionsNarrow,
        ReadOnlySpan<ushort> globalRatersNarrow,
        ReadOnlySpan<int> globalCompletionsWide,
        ReadOnlySpan<int> globalRatersWide,
        bool dictMeans,
        ReadOnlySpan<float> meanDict,
        ReadOnlySpan<ushort> globalMeanIdx,
        ReadOnlySpan<float> globalMeanWide,
        ReadOnlySpan<int> offsets,
        ReadOnlySpan<byte> entryCohort,
        ReadOnlySpan<ushort> entryCompletionsNarrow,
        ReadOnlySpan<ushort> entryRatersNarrow,
        ReadOnlySpan<int> entryCompletionsWide,
        ReadOnlySpan<int> entryRatersWide,
        ReadOnlySpan<ushort> entryMeanIdx,
        ReadOnlySpan<float> entryMeanWide,
        ReadOnlySpan<int> cohortReaders,
        int completionP99,
        DateTime? generatedAt)
    {
        SnapshotFile.WriteArray(writer, ids);
        writer.Write(narrowCounts);
        if (narrowCounts)
        {
            SnapshotFile.WriteArray(writer, globalCompletionsNarrow);
            SnapshotFile.WriteArray(writer, globalRatersNarrow);
        }
        else
        {
            SnapshotFile.WriteArray(writer, globalCompletionsWide);
            SnapshotFile.WriteArray(writer, globalRatersWide);
        }

        writer.Write(dictMeans);
        if (dictMeans)
        {
            SnapshotFile.WriteArray(writer, meanDict);
            SnapshotFile.WriteArray(writer, globalMeanIdx);
        }
        else
        {
            SnapshotFile.WriteArray(writer, globalMeanWide);
        }

        SnapshotFile.WriteArray(writer, offsets);
        SnapshotFile.WriteArray(writer, entryCohort);
        if (narrowCounts)
        {
            SnapshotFile.WriteArray(writer, entryCompletionsNarrow);
            SnapshotFile.WriteArray(writer, entryRatersNarrow);
        }
        else
        {
            SnapshotFile.WriteArray(writer, entryCompletionsWide);
            SnapshotFile.WriteArray(writer, entryRatersWide);
        }

        if (dictMeans)
        {
            SnapshotFile.WriteArray(writer, entryMeanIdx);
        }
        else
        {
            SnapshotFile.WriteArray(writer, entryMeanWide);
        }

        SnapshotFile.WriteArray(writer, cohortReaders);
        writer.Write(completionP99);
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
    }

    private static bool FitsUShort(ReadOnlySpan<int> values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if ((uint)values[i] > ushort.MaxValue)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryBuildMeanDict(
        ReadOnlySpan<float> values, Dictionary<int, ushort> lookup, List<float> dict)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            if (!(v > 0f))
            {
                continue;
            }

            var bits = BitConverter.SingleToInt32Bits(v);
            if (!lookup.ContainsKey(bits))
            {
                if (dict.Count >= ushort.MaxValue)
                {
                    return false;
                }

                dict.Add(v);
                lookup[bits] = (ushort)dict.Count;
            }
        }

        return true;
    }

    private static void WriteNarrowColumn(BinaryWriter writer, ReadOnlySpan<int> values)
    {
        SnapshotFile.WriteArrayHeader(writer, values.Length);
        var stream = writer.BaseStream;
        Span<ushort> buf = stackalloc ushort[4096];
        var offset = 0;
        while (offset < values.Length)
        {
            var take = Math.Min(buf.Length, values.Length - offset);
            for (var i = 0; i < take; i++)
            {
                buf[i] = (ushort)values[offset + i];
            }

            stream.Write(MemoryMarshal.AsBytes(buf[..take]));
            offset += take;
        }
    }

    private static void WriteMeanIndexColumn(
        BinaryWriter writer, ReadOnlySpan<float> values, Dictionary<int, ushort> lookup)
    {
        SnapshotFile.WriteArrayHeader(writer, values.Length);
        var stream = writer.BaseStream;
        Span<ushort> buf = stackalloc ushort[4096];
        var offset = 0;
        while (offset < values.Length)
        {
            var take = Math.Min(buf.Length, values.Length - offset);
            for (var i = 0; i < take; i++)
            {
                var v = values[offset + i];
                buf[i] = v > 0f ? lookup[BitConverter.SingleToInt32Bits(v)] : (ushort)0;
            }

            stream.Write(MemoryMarshal.AsBytes(buf[..take]));
            offset += take;
        }
    }

    internal static ReaderCohortIndex? ReadFrom(BinaryReader reader)
    {
        var ids = SnapshotFile.ReadArray<long>(reader);
        var narrowCounts = reader.ReadBoolean();
        Column<ushort> globalCompletionsNarrow = default, globalRatersNarrow = default;
        Column<int> globalCompletionsWide = default, globalRatersWide = default;
        if (narrowCounts)
        {
            globalCompletionsNarrow = SnapshotFile.ReadArray<ushort>(reader);
            globalRatersNarrow = SnapshotFile.ReadArray<ushort>(reader);
        }
        else
        {
            globalCompletionsWide = SnapshotFile.ReadArray<int>(reader);
            globalRatersWide = SnapshotFile.ReadArray<int>(reader);
        }

        var dictMeans = reader.ReadBoolean();
        Column<float> meanDict = default, globalMeanWide = default;
        Column<ushort> globalMeanIdx = default;
        if (dictMeans)
        {
            meanDict = SnapshotFile.ReadArray<float>(reader);
            globalMeanIdx = SnapshotFile.ReadArray<ushort>(reader);
        }
        else
        {
            globalMeanWide = SnapshotFile.ReadArray<float>(reader);
        }

        var offsets = SnapshotFile.ReadArray<int>(reader);
        var entryCohort = SnapshotFile.ReadArray<byte>(reader);
        Column<ushort> entryCompletionsNarrow = default, entryRatersNarrow = default;
        Column<int> entryCompletionsWide = default, entryRatersWide = default;
        if (narrowCounts)
        {
            entryCompletionsNarrow = SnapshotFile.ReadArray<ushort>(reader);
            entryRatersNarrow = SnapshotFile.ReadArray<ushort>(reader);
        }
        else
        {
            entryCompletionsWide = SnapshotFile.ReadArray<int>(reader);
            entryRatersWide = SnapshotFile.ReadArray<int>(reader);
        }

        Column<ushort> entryMeanIdx = default;
        Column<float> entryMeanWide = default;
        if (dictMeans)
        {
            entryMeanIdx = SnapshotFile.ReadArray<ushort>(reader);
        }
        else
        {
            entryMeanWide = SnapshotFile.ReadArray<float>(reader);
        }

        var cohortReaders = SnapshotFile.ReadArray<int>(reader).Span.ToArray();
        var completionP99 = reader.ReadInt32();
        var generatedAt = reader.ReadInt64();
        var hasGeneratedAt = reader.ReadBoolean();
        var rows = ids.Length;
        var entries = entryCohort.Length;
        var globalCountsOk = narrowCounts
            ? globalCompletionsNarrow.Length == rows && globalRatersNarrow.Length == rows
            : globalCompletionsWide.Length == rows && globalRatersWide.Length == rows;
        var entryCountsOk = narrowCounts
            ? entryCompletionsNarrow.Length == entries && entryRatersNarrow.Length == entries
            : entryCompletionsWide.Length == entries && entryRatersWide.Length == entries;
        var meansOk = dictMeans
            ? globalMeanIdx.Length == rows && entryMeanIdx.Length == entries
              && ValidMeanDict(meanDict.Span, globalMeanIdx.Span, entryMeanIdx.Span)
            : globalMeanWide.Length == rows && entryMeanWide.Length == entries;

        var consistent = globalCountsOk && entryCountsOk && meansOk
            && offsets.Length == rows + 1 && offsets[rows] == entries
            && cohortReaders.Length <= byte.MaxValue
            && Valid(ids.Span, offsets.Span, entryCohort.Span, cohortReaders.Length);
        return consistent
            ? new ReaderCohortIndex(
                ids,
                narrowCounts, globalCompletionsNarrow, globalRatersNarrow, globalCompletionsWide, globalRatersWide,
                dictMeans, meanDict, globalMeanIdx, globalMeanWide,
                offsets, entryCohort,
                entryCompletionsNarrow, entryRatersNarrow, entryCompletionsWide, entryRatersWide,
                entryMeanIdx, entryMeanWide,
                cohortReaders, completionP99,
                hasGeneratedAt ? DateTime.FromBinary(generatedAt) : null)
            : null;
    }

    private static bool ValidMeanDict(
        ReadOnlySpan<float> dict, ReadOnlySpan<ushort> globalIdx, ReadOnlySpan<ushort> entryIdx)
    {
        for (var i = 0; i < dict.Length; i++)
        {
            var v = dict[i];
            if (!float.IsFinite(v) || v <= 0f || v > 100f)
            {
                return false;
            }
        }

        var limit = dict.Length;
        for (var i = 0; i < globalIdx.Length; i++)
        {
            if (globalIdx[i] > limit)
            {
                return false;
            }
        }

        for (var i = 0; i < entryIdx.Length; i++)
        {
            if (entryIdx[i] > limit)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// What lookups search and index by: ids strictly ascending, offsets starting at 0 and never going
    /// back, and every entry's cohort one that <see cref="CohortReaders"/> has.
    /// </summary>
    private static bool Valid(ReadOnlySpan<long> ids, ReadOnlySpan<int> offsets, ReadOnlySpan<byte> cohorts, int cohortCount)
    {
        for (var i = 1; i < ids.Length; i++)
        {
            if (ids[i] <= ids[i - 1])
            {
                return false;
            }
        }

        if (offsets[0] != 0)
        {
            return false;
        }

        for (var i = 1; i < offsets.Length; i++)
        {
            if (offsets[i] < offsets[i - 1])
            {
                return false;
            }
        }

        foreach (var cohort in cohorts)
        {
            if (cohort >= cohortCount)
            {
                return false;
            }
        }

        return true;
    }
}

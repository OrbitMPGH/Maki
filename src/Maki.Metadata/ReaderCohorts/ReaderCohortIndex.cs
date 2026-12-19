namespace Maki.Metadata.ReaderCohorts;

public readonly record struct CohortEntry(int Cohort, int Completions, int Raters, float? Mean);

public sealed class ReaderCohortIndex
{
    private readonly Column<long> _ids;

    // Global row per slot. A mean of 0 means "no mean here": scores are 1-100, so zero cannot be a
    // real average, and a nullable float array would double the allocation for one bit.
    private readonly Column<int> _globalCompletions;
    private readonly Column<int> _globalRaters;
    private readonly Column<float> _globalMean;

    // CSR over the cohort rows, in slot order.
    private readonly Column<int> _offsets;
    private readonly Column<byte> _entryCohort;
    private readonly Column<int> _entryCompletions;
    private readonly Column<int> _entryRaters;
    private readonly Column<float> _entryMean;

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
    {
        _ids = ids;
        _globalCompletions = globalCompletions;
        _globalRaters = globalRaters;
        _globalMean = globalMean;
        _offsets = offsets;
        _entryCohort = entryCohort;
        _entryCompletions = entryCompletions;
        _entryRaters = entryRaters;
        _entryMean = entryMean;
        CohortReaders = cohortReaders;
        CompletionP99 = completionP99;
        GeneratedAt = generatedAt;
        TotalReaders = cohortReaders.Sum();
    }

    public int Count => _ids.Length;
    public int CohortCount => CohortReaders.Length;
    public int[] CohortReaders { get; }
    public int TotalReaders { get; }
    public int CompletionP99 { get; }
    public DateTime? GeneratedAt { get; }
    public int EntryCount => _entryCohort.Length;
    internal bool IsMapped => _offsets.IsMapped;

    public bool TryGetSlot(long mangaBakaId, out int slot)
    {
        slot = _ids.Span.BinarySearch(mangaBakaId);
        return slot >= 0;
    }

    public long IdAt(int slot) => _ids[slot];
    public int GlobalCompletionsAt(int slot) => _globalCompletions[slot];
    public int GlobalRatersAt(int slot) => _globalRaters[slot];
    public float? GlobalMeanAt(int slot) => _globalMean[slot] > 0 ? _globalMean[slot] : null;

    public double GlobalRateAt(int slot) =>
        TotalReaders <= 0 ? 0 : _globalCompletions[slot] / (double)TotalReaders;

    public IEnumerable<CohortEntry> EntriesAt(int slot)
    {
        for (var e = _offsets[slot]; e < _offsets[slot + 1]; e++)
        {
            yield return new CohortEntry(
                _entryCohort[e], _entryCompletions[e], _entryRaters[e],
                _entryMean[e] > 0 ? _entryMean[e] : null);
        }
    }

    public CohortEntry? EntryAt(int slot, int cohort)
    {
        for (var e = _offsets[slot]; e < _offsets[slot + 1]; e++)
        {
            if (_entryCohort[e] == cohort)
            {
                return new CohortEntry(
                    cohort, _entryCompletions[e], _entryRaters[e], _entryMean[e] > 0 ? _entryMean[e] : null);
            }
        }

        return null;
    }

    public void ForEachEntry(Action<int, CohortEntry> visit)
    {
        for (var slot = 0; slot < _ids.Length; slot++)
        {
            for (var e = _offsets[slot]; e < _offsets[slot + 1]; e++)
            {
                visit(
                    slot,
                    new CohortEntry(
                        _entryCohort[e], _entryCompletions[e], _entryRaters[e],
                        _entryMean[e] > 0 ? _entryMean[e] : null));
            }
        }
    }

    internal void WriteTo(BinaryWriter writer)
    {
        SnapshotFile.WriteArray(writer, _ids.AsSpan());
        SnapshotFile.WriteArray(writer, _globalCompletions.AsSpan());
        SnapshotFile.WriteArray(writer, _globalRaters.AsSpan());
        SnapshotFile.WriteArray(writer, _globalMean.AsSpan());
        SnapshotFile.WriteArray(writer, _offsets.AsSpan());
        SnapshotFile.WriteArray(writer, _entryCohort.AsSpan());
        SnapshotFile.WriteArray(writer, _entryCompletions.AsSpan());
        SnapshotFile.WriteArray(writer, _entryRaters.AsSpan());
        SnapshotFile.WriteArray(writer, _entryMean.AsSpan());
        SnapshotFile.WriteArray<int>(writer, CohortReaders);
        writer.Write(CompletionP99);
        writer.Write(GeneratedAt?.ToBinary() ?? 0L);
        writer.Write(GeneratedAt.HasValue);
    }

    internal static ReaderCohortIndex? ReadFrom(BinaryReader reader)
    {
        var ids = SnapshotFile.ReadArray<long>(reader);
        var globalCompletions = SnapshotFile.ReadArray<int>(reader);
        var globalRaters = SnapshotFile.ReadArray<int>(reader);
        var globalMean = SnapshotFile.ReadArray<float>(reader);
        var offsets = SnapshotFile.ReadArray<int>(reader);
        var entryCohort = SnapshotFile.ReadArray<byte>(reader);
        var entryCompletions = SnapshotFile.ReadArray<int>(reader);
        var entryRaters = SnapshotFile.ReadArray<int>(reader);
        var entryMean = SnapshotFile.ReadArray<float>(reader);
        var cohortReaders = SnapshotFile.ReadArray<int>(reader).Span.ToArray();
        var completionP99 = reader.ReadInt32();
        var generatedAt = reader.ReadInt64();
        var hasGeneratedAt = reader.ReadBoolean();
        var rows = ids.Length;
        var entries = entryCohort.Length;
        var consistent = globalCompletions.Length == rows && globalRaters.Length == rows && globalMean.Length == rows
            && offsets.Length == rows + 1 && offsets[rows] == entries
            && entryCompletions.Length == entries && entryRaters.Length == entries && entryMean.Length == entries
            && cohortReaders.Length <= byte.MaxValue
            && Valid(ids.Span, offsets.Span, entryCohort.Span, cohortReaders.Length);
        return consistent
            ? new ReaderCohortIndex(
                ids, globalCompletions, globalRaters, globalMean, offsets, entryCohort, entryCompletions,
                entryRaters, entryMean, cohortReaders, completionP99,
                hasGeneratedAt ? DateTime.FromBinary(generatedAt) : null)
            : null;
    }

    private static bool Valid(ReadOnlySpan<long> ids, ReadOnlySpan<int> offsets, ReadOnlySpan<byte> cohorts, int cohortCount)
    {
        for (var i = 1; i < ids.Length; i++)
        {
            if (ids[i] <= ids[i - 1]) return false;
        }

        if (offsets[0] != 0) return false;
        for (var i = 1; i < offsets.Length; i++)
        {
            if (offsets[i] < offsets[i - 1]) return false;
        }

        foreach (var cohort in cohorts)
        {
            if (cohort >= cohortCount) return false;
        }

        return true;
    }
}

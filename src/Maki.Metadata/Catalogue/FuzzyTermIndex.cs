using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLitePCL;

namespace Maki.Metadata.Catalogue;

/// <summary>One alternative spelling a query token could have meant.</summary>
public readonly record struct TermExpansion(string Term, int Distance, int DocFrequency);

/// <summary>
/// The title index's term dictionary, in memory, so a mistyped query can be rewritten into the
/// spellings that actually exist. This is what Elasticsearch's fuzzy query does: correct against
/// the vocabulary, then let the normal index do the retrieval, rather than building a second
/// approximate index over the documents.
///
/// <para>
/// The vocabulary is free. FTS5 exposes its own dictionary through <c>fts5vocab</c>, so this reads
/// the terms the shipped <c>maki_search</c> index already contains rather than deriving its own:
/// 684,271 terms over 5.2 MB of text, loaded in 0.63 s, against 2,180,575 title rows totalling
/// 50 MB. Indexing the titles themselves was the alternative and it is an order of magnitude more
/// memory for a worse answer.
/// </para>
///
/// <para>
/// Only ASCII terms of three characters or more are kept. A query token has to clear
/// <see cref="CatalogueText.IsExpandable"/> to be corrected at all, and an ASCII token cannot land
/// within two edits of a CJK or Cyrillic term, so those rows could never be returned and are not
/// worth the bytes. Terms are sorted by (length, ordinal) and a per-length offset table turns "all
/// candidates within k of this length" into two array slices.
/// </para>
/// </summary>
public sealed class FuzzyTermIndex
{
    /// <summary>Shortest term worth keeping: a length-5 token with a 2-edit budget reaches down to 3.</summary>
    private const int MinTermLength = 3;

    public static readonly FuzzyTermIndex Empty = new([], [0], [], [], BuildEmptyLengthStarts());

    private readonly Column<byte> _terms;
    private readonly Column<int> _offsets;
    private readonly Column<int> _docFrequency;

    /// <summary>Per-term <see cref="CatalogueText.LetterMask"/>, the prefilter that keeps the scan cheap.</summary>
    private readonly Column<uint> _charMask;

    /// <summary>
    /// <c>_lengthStart[n]</c> is the first term index whose length is at least <c>n</c>, so the
    /// terms of exactly length <c>n</c> are <c>[_lengthStart[n], _lengthStart[n + 1])</c>.
    /// </summary>
    private readonly Column<int> _lengthStart;

    private FuzzyTermIndex(
        Column<byte> terms, Column<int> offsets, Column<int> docFrequency, Column<uint> charMask, Column<int> lengthStart)
    {
        _terms = terms;
        _offsets = offsets;
        _docFrequency = docFrequency;
        _charMask = charMask;
        _lengthStart = lengthStart;
    }

    internal readonly record struct Term(int Start, int Length, int Doc);

    internal void WriteTo(BinaryWriter writer)
    {
        SnapshotFile.WriteArray(writer, _terms.AsSpan());
        SnapshotFile.WriteArray(writer, _offsets.AsSpan());
        SnapshotFile.WriteArray(writer, _docFrequency.AsSpan());
        SnapshotFile.WriteArray(writer, _charMask.AsSpan());
        SnapshotFile.WriteArray(writer, _lengthStart.AsSpan());
    }

    internal static FuzzyTermIndex? ReadFrom(BinaryReader reader)
    {
        var terms = SnapshotFile.ReadArray<byte>(reader);
        var offsets = SnapshotFile.ReadArray<int>(reader);
        var docFrequency = SnapshotFile.ReadArray<int>(reader);
        var charMask = SnapshotFile.ReadArray<uint>(reader);
        var lengthStart = SnapshotFile.ReadArray<int>(reader);
        var count = offsets.Length - 1;
        if (count < 0 || docFrequency.Length != count || charMask.Length != count
            || lengthStart.Length != CatalogueText.MaxComparableLength + 2)
        {
            return null;
        }

        var offsetsSpan = offsets.AsSpan();
        if (offsetsSpan[0] != 0 || offsetsSpan[^1] != terms.Length)
        {
            return null;
        }

        for (var i = 1; i < offsetsSpan.Length; i++)
        {
            if (offsetsSpan[i] < offsetsSpan[i - 1])
            {
                return null;
            }
        }

        var lengthStartSpan = lengthStart.AsSpan();
        if (lengthStartSpan[0] != 0 || lengthStartSpan[^1] != count)
        {
            return null;
        }

        for (var i = 1; i < lengthStartSpan.Length; i++)
        {
            if (lengthStartSpan[i] < lengthStartSpan[i - 1])
            {
                return null;
            }
        }

        return new FuzzyTermIndex(terms, offsets, docFrequency, charMask, lengthStart);
    }

    public int TermCount => _offsets.Length - 1;

    /// <summary>True when the terms are read from a mapped snapshot.</summary>
    internal bool IsMapped => _offsets.IsMapped;

    public bool IsEmpty => TermCount == 0;

    /// <summary>
    /// Reads the dictionary out of <paramref name="conn"/>'s title index.
    ///
    /// <para>
    /// A dump with no <c>maki_search</c> table returns <see cref="Empty"/> rather than throwing:
    /// missing fuzzy is a degraded search, and a search that throws is no search at all. The vocab
    /// table is created in <c>temp</c>, which a read-only main database still allows, and
    /// <c>temp_store = MEMORY</c> keeps it off disk.
    /// </para>
    /// </summary>
    public static FuzzyTermIndex Build(SqliteConnection conn, string searchTableName, ILogger logger, CancellationToken ct = default)
    {
        using var scanned = ScanAndSort(conn, searchTableName, logger, ct);
        return BuildFromScanned(scanned, logger);
    }

    internal static FuzzyTermIndex BuildFromScanned(ScannedTerms? scanned, ILogger logger)
    {
        if (scanned is null)
        {
            return Empty;
        }

        var finalizeStarted = DateTime.UtcNow;
        var termSpan = scanned.Terms.AsSpan();
        var textSpan = scanned.Text.AsSpan();
        var length = scanned.Text.Count;

        var offsets = new int[termSpan.Length + 1];
        var docs = new int[termSpan.Length];
        var packed = new byte[length];
        var masks = new uint[termSpan.Length];
        var cursor = 0;
        for (var i = 0; i < termSpan.Length; i++)
        {
            var term = termSpan[i];
            offsets[i] = cursor;
            docs[i] = term.Doc;
            textSpan.Slice(term.Start, term.Length).CopyTo(packed.AsSpan(cursor));
            masks[i] = CatalogueText.LetterMask(packed.AsSpan(cursor, term.Length));
            cursor += term.Length;
        }

        offsets[termSpan.Length] = cursor;
        var lengthStart = BuildLengthStarts(termSpan);

        logger.LogInformation(
            "Built the fuzzy term index: {Terms} terms ({Kb:F0} KB) in {Elapsed:F1}s",
            termSpan.Length, length / 1024.0, (scanned.ScanElapsed + (DateTime.UtcNow - finalizeStarted)).TotalSeconds);

        return new FuzzyTermIndex(packed, offsets, docs, masks, lengthStart);
    }

    /// <summary>
    /// Streams the fuzzy term dictionary directly into a snapshot writer using native scratch buffers
    /// and 64 KB SOH write chunks, avoiding managed LOH allocations during a cold build.
    /// </summary>
    internal static void StreamBuildTo(
        SqliteConnection conn, string searchTableName, BinaryWriter writer, ILogger logger, CancellationToken ct = default)
    {
        using var scanned = ScanAndSort(conn, searchTableName, logger, ct);
        WriteScannedTo(scanned, writer, logger);
    }

    internal static void WriteScannedTo(ScannedTerms? scanned, BinaryWriter writer, ILogger logger)
    {
        if (scanned is null)
        {
            Empty.WriteTo(writer);
            return;
        }

        var writeStarted = DateTime.UtcNow;
        var termSpan = scanned.Terms.AsSpan();
        var textSpan = scanned.Text.AsSpan();
        var count = termSpan.Length;
        var totalBytes = scanned.Text.Count;
        var stream = writer.BaseStream;

        // 1. _terms (packed ASCII bytes)
        SnapshotFile.WriteArrayHeader(writer, totalBytes);
        var byteBuf = new byte[64 * 1024];
        var bytePos = 0;
        for (var i = 0; i < count; i++)
        {
            var t = termSpan[i];
            if (bytePos + t.Length > byteBuf.Length)
            {
                stream.Write(byteBuf, 0, bytePos);
                bytePos = 0;
            }

            textSpan.Slice(t.Start, t.Length).CopyTo(byteBuf.AsSpan(bytePos, t.Length));
            bytePos += t.Length;
        }

        if (bytePos > 0)
        {
            stream.Write(byteBuf, 0, bytePos);
        }

        // 2. _offsets (count + 1 ints)
        SnapshotFile.WriteArrayHeader(writer, count + 1);
        var intBuf = new int[16 * 1024];
        var intPos = 0;
        var cursor = 0;
        for (var i = 0; i < count; i++)
        {
            intBuf[intPos++] = cursor;
            cursor += termSpan[i].Length;
            if (intPos == intBuf.Length)
            {
                stream.Write(MemoryMarshal.AsBytes(intBuf.AsSpan(0, intPos)));
                intPos = 0;
            }
        }

        intBuf[intPos++] = cursor;
        stream.Write(MemoryMarshal.AsBytes(intBuf.AsSpan(0, intPos)));

        // 3. _docFrequency (count ints)
        SnapshotFile.WriteArrayHeader(writer, count);
        intPos = 0;
        for (var i = 0; i < count; i++)
        {
            intBuf[intPos++] = termSpan[i].Doc;
            if (intPos == intBuf.Length)
            {
                stream.Write(MemoryMarshal.AsBytes(intBuf.AsSpan(0, intPos)));
                intPos = 0;
            }
        }

        if (intPos > 0)
        {
            stream.Write(MemoryMarshal.AsBytes(intBuf.AsSpan(0, intPos)));
        }

        // 4. _charMask (count uints)
        SnapshotFile.WriteArrayHeader(writer, count);
        var uintBuf = new uint[16 * 1024];
        var uintPos = 0;
        for (var i = 0; i < count; i++)
        {
            var t = termSpan[i];
            uintBuf[uintPos++] = CatalogueText.LetterMask(textSpan.Slice(t.Start, t.Length));
            if (uintPos == uintBuf.Length)
            {
                stream.Write(MemoryMarshal.AsBytes(uintBuf.AsSpan(0, uintPos)));
                uintPos = 0;
            }
        }

        if (uintPos > 0)
        {
            stream.Write(MemoryMarshal.AsBytes(uintBuf.AsSpan(0, uintPos)));
        }

        // 5. _lengthStart (small fixed array)
        SnapshotFile.WriteArray(writer, BuildLengthStarts(termSpan).AsSpan());

        logger.LogInformation(
            "Built the fuzzy term index: {Terms} terms ({Kb:F0} KB) in {Elapsed:F1}s",
            count, totalBytes / 1024.0, (scanned.ScanElapsed + (DateTime.UtcNow - writeStarted)).TotalSeconds);
    }

    internal sealed class ScannedTerms(NativeList<byte> text, NativeList<Term> terms, TimeSpan scanElapsed) : IDisposable
    {
        public NativeList<byte> Text { get; } = text;
        public NativeList<Term> Terms { get; } = terms;
        public TimeSpan ScanElapsed { get; } = scanElapsed;

        public void Dispose()
        {
            Terms.Dispose();
            Text.Dispose();
        }
    }

    internal static ScannedTerms? ScanAndSortFromPath(
        string databasePath, string searchTableName, ILogger logger, CancellationToken ct)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            return ScanAndSort(conn, searchTableName, logger, ct);
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "No usable title vocabulary in the dump; typo tolerance is off");
            return null;
        }
    }

    private static unsafe ScannedTerms? ScanAndSort(
        SqliteConnection conn, string searchTableName, ILogger logger, CancellationToken ct)
    {
        var scanStarted = DateTime.UtcNow;
        // Term bytes go straight into a native buffer as they are read, and the sort moves 12-byte
        // records over it, keeping transient vocabulary arrays off the managed LOH.
        NativeList<byte>? text = null;
        NativeList<Term>? terms = null;
        try
        {
            text = new NativeList<byte>(1024 * 1024);
            terms = new NativeList<Term>(65_536);

            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA temp_store = MEMORY";
                pragma.ExecuteNonQuery();
            }

            using (var create = conn.CreateCommand())
            {
                create.CommandText =
                    $"CREATE VIRTUAL TABLE IF NOT EXISTS temp.maki_vocab USING fts5vocab(main, {searchTableName}, 'row')";
                create.ExecuteNonQuery();
            }

            var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
            raw.sqlite3_busy_timeout(handle, 600_000);
            var prepRc = raw.sqlite3_prepare_v2(handle, "SELECT term, doc FROM temp.maki_vocab", out var stmt);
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
                    if (raw.sqlite3_column_type(stmt, 0) == raw.SQLITE_NULL)
                    {
                        continue;
                    }

                    var rawText = raw.sqlite3_column_text(stmt, 0);
                    var len = raw.sqlite3_column_bytes(stmt, 0);
                    if (len < MinTermLength || len > CatalogueText.MaxComparableLength)
                    {
                        continue;
                    }

                    ref readonly var first = ref rawText.GetPinnableReference();
                    var utf8 = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in first), len);
                    if (!CatalogueText.IsExpandable(utf8))
                    {
                        continue;
                    }

                    // IsExpandable admits ASCII letters and digits only, so the UTF-8 bytes are ASCII bytes.
                    var start = text.Count;
                    text.AddRange(utf8);
                    var doc = raw.sqlite3_column_type(stmt, 1) == raw.SQLITE_NULL
                        ? 0
                        : raw.sqlite3_column_int(stmt, 1);
                    terms.Add(new Term(start, len, doc));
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

            if (terms.Count == 0)
            {
                terms.Dispose();
                text.Dispose();
                return null;
            }

            // (length, ordinal); on ASCII a byte comparison is the ordinal one.
            terms.AsSpan().Sort(new TermOrder(text.Pointer));
            return new ScannedTerms(text, terms, DateTime.UtcNow - scanStarted);
        }
        catch (SqliteException ex)
        {
            terms?.Dispose();
            text?.Dispose();
            logger.LogWarning(ex, "No usable title vocabulary in the dump; typo tolerance is off");
            return null;
        }
        catch
        {
            terms?.Dispose();
            text?.Dispose();
            throw;
        }
    }

    private static int[] BuildLengthStarts(ReadOnlySpan<Term> terms)
    {
        var lengthStart = new int[CatalogueText.MaxComparableLength + 2];
        var index = 0;
        for (var size = 0; size <= CatalogueText.MaxComparableLength + 1; size++)
        {
            while (index < terms.Length && terms[index].Length < size)
            {
                index++;
            }

            lengthStart[size] = index;
        }

        return lengthStart;
    }

    private readonly unsafe struct TermOrder(byte* text) : IComparer<Term>
    {
        public int Compare(Term a, Term b)
        {
            var byLength = a.Length.CompareTo(b.Length);
            return byLength != 0
                ? byLength
                : new ReadOnlySpan<byte>(text + a.Start, a.Length)
                    .SequenceCompareTo(new ReadOnlySpan<byte>(text + b.Start, b.Length));
        }
    }

    /// <summary>The number of indexed titles carrying this term, or 0 when it is not in the dictionary.</summary>
    public int DocFrequency(string term)
    {
        var index = Find(term);
        return index < 0 ? 0 : _docFrequency[index];
    }

    public bool Contains(string term) => Find(term) >= 0;

    /// <summary>
    /// The spellings <paramref name="token"/> could have been, best first, never including the
    /// token itself (the caller already has that one and keeps it in its own branch of the query).
    /// Empty whenever the token is too short, not ASCII, or the options turn the pass off.
    /// </summary>
    public IReadOnlyList<TermExpansion> Expand(string token, FuzzyOptions options)
    {
        // The length ceiling is the same guard Find applies, and it has to come before the
        // stackalloc below: the token is raw query text, so a caller can hand this a megabyte of
        // letters, and a stack overflow is not an exception anything can catch. Nothing is lost by
        // rejecting it — no indexed term is longer than MaxComparableLength, so a token past it
        // could never land within budget of one anyway.
        if (IsEmpty || !options.Enabled ||
            token.Length > CatalogueText.MaxComparableLength ||
            !CatalogueText.IsExpandable(token))
        {
            return [];
        }

        var budget = options.BudgetFor(token.Length);
        if (budget == 0)
        {
            return [];
        }

        Span<byte> probe = stackalloc byte[token.Length];
        Encoding.ASCII.GetBytes(token, probe);
        LowercaseAscii(probe);
        var probeMask = CatalogueText.LetterMask(probe);

        // Distance is symmetric, so the query token is the DP's target and the scratch it needs is
        // a constant size for the whole scan instead of one allocation per candidate.
        var scratch = CatalogueText.RentScratch(token.Length);

        var found = new List<TermExpansion>(options.MaxExpansionsPerToken * 4);
        var lowest = Math.Max(MinTermLength, token.Length - budget);
        var highest = Math.Min(CatalogueText.MaxComparableLength, token.Length + budget);

        for (var length = lowest; length <= highest; length++)
        {
            var from = _lengthStart[length];
            var to = _lengthStart[length + 1];
            for (var i = from; i < to; i++)
            {
                // Expanding into a term that is already in most of the catalogue is how a rescue
                // turns into a popularity chart, so reject it before paying for the distance.
                if (_docFrequency[i] > options.MaxTermDocFrequency)
                {
                    continue;
                }

                // Two popcounts against the character bitmaps, and most of the length band is gone
                // before the DP ever runs.
                if (CatalogueText.MaskLowerBound(_charMask[i], probeMask) > budget)
                {
                    continue;
                }

                var candidate = TermAt(i);
                var distance = CatalogueText.BoundedDistance(candidate, probe, budget, scratch);
                if (distance is 0 || distance > budget)
                {
                    continue;
                }

                found.Add(new TermExpansion(Encoding.ASCII.GetString(candidate), distance, _docFrequency[i]));
            }
        }

        if (found.Count == 0)
        {
            return [];
        }

        // A correction has to be substantially more common than what was typed, or it is a
        // different word rather than a repair. See FuzzyOptions.MinCorrectionDominance.
        var ownDocs = DocFrequency(token);
        var floor = Math.Max(1, ownDocs * options.MinCorrectionDominance);
        found.RemoveAll(e => e.DocFrequency < floor);
        if (found.Count == 0)
        {
            return [];
        }

        // Closest first, then the spelling more titles actually use, which is the better guess when
        // two corrections are one edit away each.
        found.Sort(static (a, b) =>
        {
            var byDistance = a.Distance.CompareTo(b.Distance);
            if (byDistance != 0)
            {
                return byDistance;
            }

            var byDocs = b.DocFrequency.CompareTo(a.DocFrequency);
            return byDocs != 0 ? byDocs : string.CompareOrdinal(a.Term, b.Term);
        });

        return found.Count <= options.MaxExpansionsPerToken
            ? found
            : found[..options.MaxExpansionsPerToken];
    }

    private ReadOnlySpan<byte> TermAt(int index) =>
        _terms.AsSpan(_offsets[index], _offsets[index + 1] - _offsets[index]);

    /// <summary>Binary search inside the term's length bucket, or -1.</summary>
    private int Find(string term)
    {
        if (IsEmpty || term.Length < MinTermLength || term.Length > CatalogueText.MaxComparableLength)
        {
            return -1;
        }

        Span<byte> probe = stackalloc byte[term.Length];
        if (!CatalogueText.IsExpandable(term) || Encoding.ASCII.GetBytes(term, probe) != term.Length)
        {
            return -1;
        }

        LowercaseAscii(probe);

        var low = _lengthStart[term.Length];
        var high = _lengthStart[term.Length + 1] - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var comparison = TermAt(middle).SequenceCompareTo(probe);
            if (comparison == 0)
            {
                return middle;
            }

            if (comparison < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    /// <summary>
    /// ASCII-lowercases in place. The dictionary was built from an FTS5 vocabulary that is already
    /// case-folded, so a query token with any uppercase letters compared byte for byte would never
    /// match a term it is otherwise identical to.
    /// </summary>
    private static void LowercaseAscii(Span<byte> ascii)
    {
        for (var i = 0; i < ascii.Length; i++)
        {
            if (ascii[i] is >= (byte)'A' and <= (byte)'Z')
            {
                ascii[i] += 32;
            }
        }
    }

    private static int[] BuildEmptyLengthStarts() => new int[CatalogueText.MaxComparableLength + 2];
}

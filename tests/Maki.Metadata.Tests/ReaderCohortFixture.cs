using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Maki.Metadata.ReaderCohorts;

namespace Maki.Metadata.Tests;

/// <summary>
/// A fixed cohort artifact in no particular id order, with global-only and cohort-only series, a
/// cohort with no readers, rows naming cohorts that do not exist and a repeated global row, and a
/// description of an index read by id, so two indexes that answer alike describe alike whatever
/// slot each series landed in.
/// </summary>
internal static class ReaderCohortFixture
{
    public static readonly int[] CohortReaders = [100, 250, 0, 400, 50, 300];

    public static List<(long Id, int Completions, int Raters, float? Mean)> Global()
    {
        var rows = new List<(long, int, int, float?)>();
        for (var i = 0; i < 500; i++)
        {
            rows.Add((GlobalId(i), i % 37, i % 11, i % 5 == 0 ? null : 1 + (i * 13 % 99)));
        }

        rows.Add((GlobalId(17), 33, 9, 71.5f));
        return rows;
    }

    public static List<(long Id, int Cohort, int Completions, int Raters, float? Mean)> Cells()
    {
        var rows = new List<(long, int, int, int, float?)>();
        for (var i = 0; i < 1000; i++)
        {
            var id = i < 800 ? GlobalId(i % 500) : 200_000 + ((i * 37) % 997);
            var cohort = i % 53 == 0 ? -1 : i % 7;
            rows.Add((id, cohort, i % 23, i % 9, i % 4 == 0 ? null : (i * 7 % 100)));
        }

        return rows;
    }

    public static ReaderCohortIndex Build() =>
        ReaderCohortIndexBuilder.Build(Global(), Cells(), CohortReaders, 36, new DateTime(2026, 10, 26, 9, 57, 45, DateTimeKind.Utc));

    private static long GlobalId(int i) => (i * 7919L) % 100_003 + 1;

    public static IEnumerable<long> Probes() =>
        Global().Select(r => r.Id).Concat(Cells().Select(r => r.Id)).Concat([-1L, 0L, 99_999_999L]).Distinct().Order();

    public static string Describe(ReaderCohortIndex index)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{index.Count}|{index.CohortCount}|{index.EntryCount}|{index.TotalReaders}|")
            .Append(CultureInfo.InvariantCulture, $"{index.CompletionP99}|{index.GeneratedAt:O}|{string.Join(',', index.CohortReaders)}\n");
        foreach (var id in Probes())
        {
            if (!index.TryGetSlot(id, out var slot))
            {
                sb.Append(CultureInfo.InvariantCulture, $"{id}:-\n");
                continue;
            }

            sb.Append(CultureInfo.InvariantCulture, $"{id}:{index.IdAt(slot)}|{index.GlobalCompletionsAt(slot)}|{index.GlobalRatersAt(slot)}|")
                .Append(CultureInfo.InvariantCulture, $"{index.GlobalMeanAt(slot)}|{index.GlobalRateAt(slot):R}|");
            foreach (var entry in index.EntriesAt(slot))
            {
                sb.Append(CultureInfo.InvariantCulture, $"{entry.Cohort}/{entry.Completions}/{entry.Raters}/{entry.Mean};");
            }

            sb.Append('|');
            for (var cohort = -1; cohort <= index.CohortCount; cohort++)
            {
                sb.Append(index.EntryAt(slot, cohort)?.Completions.ToString(CultureInfo.InvariantCulture) ?? "n").Append(',');
            }

            sb.Append('\n');
        }

        var visited = new List<string>();
        index.ForEachEntry((slot, entry) => visited.Add(
            string.Create(CultureInfo.InvariantCulture, $"{index.IdAt(slot)}/{entry.Cohort}/{entry.Completions}/{entry.Raters}/{entry.Mean}")));
        visited.Sort(StringComparer.Ordinal);
        sb.AppendJoin(';', visited);
        return sb.ToString();
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

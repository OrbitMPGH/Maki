using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Maki.Metadata.Tests;
public class SnapshotMappingTests : IDisposable {
    private const ulong Magic = 0x5453455450414D4D;
    private readonly string _dir = Directory.CreateDirectory(Combine(GetTempPath(), "maki-map-" + Guid.NewGuid().ToString("N"))).FullName;
    private string PathOf(string name) => Combine(_dir, name);
    public void Dispose() {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) {
        }
    }
    private sealed record Holder(Column<int> Values, Column<long> Wide);
    private static void Write(string path, string key, int[] values, long[] wide) => SnapshotFile.Save(path, Magic, key, writer => { writer.Write((byte)7); SnapshotFile.WriteArray<int>(writer, values); writer.Write("between"); SnapshotFile.WriteArray<long>(writer, wide); });
    private static Holder? Read(string path, string key) => SnapshotFile.Load(path, Magic, key, reader => { reader.ReadByte(); var values = SnapshotFile.ReadArray<int>(reader); return reader.ReadString() == "between" ? new Holder(values, SnapshotFile.ReadArray<long>(reader)) : null; });
    [Fact] public void Arrays_come_back_mapped_aligned_and_equal() {
        var path = PathOf("a.snap");
        Write(path, "k", [1, 2, 3, 5, 8], [long.MaxValue, -1]);
        var holder = Read(path, "k")!;
        True(holder.Values.IsMapped);
        Equal([1, 2, 3, 5, 8], holder.Values.Span.ToArray());
        Equal([long.MaxValue, -1], holder.Wide.Span.ToArray());
        var address = Unsafe.ByteOffset(ref Unsafe.NullRef<long>(), ref MemoryMarshal.GetReference(holder.Wide.Span));
        Equal(0, (long)address % 8);
    }
    [Fact] public void A_wrong_key_reads_nothing() { var path = PathOf("b.snap"); Write(path, "k", [1], [2]); Null(Read(path, "other")); }
    [Fact] public void A_save_replaces_a_mapped_file_and_the_old_mapping_keeps_its_values() {
        var path = PathOf("c.snap");
        Write(path, "k", [1, 2, 3], [4]);
        var old = Read(path, "k")!;
        Write(path, "k", [9, 9], [9]);
        var fresh = Read(path, "k")!;
        True(old.Values.IsMapped);
        Equal([1, 2, 3], old.Values.Span.ToArray());
        Equal([9, 9], fresh.Values.Span.ToArray());
        Empty(Directory.GetFiles(_dir, "*.tmp"));
    }
    [Fact] public void A_save_deletes_temps_a_crashed_save_left_behind_but_not_a_live_one() {
        var path = PathOf("h.snap");
        var stale = $"{path}.{Guid.NewGuid():N}.tmp";
        var live = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(stale, [1]);
        File.WriteAllBytes(live, [1]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        Write(path, "k", [1], [2]);
        False(File.Exists(stale));
        True(File.Exists(live));
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public void A_committed_snapshot_that_reads_back_as_nothing_is_deleted(bool loadThrows) {
        var path = PathOf("i.snap");
        var temp = SnapshotFile.BeginSave(path, Magic, "k");
        using (temp) { temp.Writer.Write((byte)7); var loaded = SnapshotFile.PublishAndLoad<Holder>(temp, path, new object(), () => true, _ => loadThrows ? throw new EndOfStreamException() : null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "test"); Null(loaded); }
        False(File.Exists(path));
        Empty(Directory.GetFiles(_dir, "*.tmp"));
    }
    [Fact] public void An_unreachable_mapping_is_retired_rather_than_unmapped() {
        var path = PathOf("d.snap");
        Write(path, "k", [1, 2, 3], [4]);
        var before = SnapshotMapping.RetiredCount;
        var orphaned = SpanOfDropped(path);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        SnapshotMapping.Sweep();
        True(SnapshotMapping.RetiredCount > before);
        Equal([1, 2, 3], orphaned.ToArray());
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlySpan<int> SpanOfDropped(string path) { var column = Read(path, "k")!.Values; True(column.IsMapped); return column.Span; }
    [Fact] public void Only_the_last_retired_mapping_of_a_path_drops_its_pages() { var path = PathOf("e.snap"); Write(path, "k", [1, 2, 3], [4]); var first = SnapshotMapping.Open(path)!; var second = SnapshotMapping.Open(path)!; False(first.ReleaseAsRetired()); True(second.ReleaseAsRetired()); }
    [Fact] public void A_replaced_file_is_not_dropped_by_the_old_mapping() { var path = PathOf("g.snap"); Write(path, "k", [1, 2, 3], [4]); var old = SnapshotMapping.Open(path)!; Write(path, "k", [9, 9, 9, 9, 9, 9], [9, 9]); False(old.ReleaseAsRetired()); }
    [Fact] public void A_heap_reader_still_gets_arrays() {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, UTF8, leaveOpen: true)) { writer.Write((byte)1); SnapshotFile.WriteArray<int>(writer, [4, 5]); }
        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        reader.ReadByte();
        var column = SnapshotFile.ReadArray<int>(reader);
        False(column.IsMapped);
        Equal([4, 5], column.Span.ToArray());
    }
}

using Maki.Core.Storage;
namespace Maki.Api.Tests;
public sealed class UpgradeTrashReplaceTests : IDisposable {
    private readonly TempDir _dir = new();
    public UpgradeTrashReplaceTests() { Directory.CreateDirectory(Combine(_dir, "tmp")); Directory.CreateDirectory(Combine(_dir, "Series")); }
    public void Dispose() => _dir.Dispose();
    private static MoveOutcome OneVolumePerFolder(string from, string to) {
        if (GetDirectoryName(from) != GetDirectoryName(to)) { return new MoveOutcome(MoveResult.CrossVolume); }
        File.Move(from, to, overwrite: true);
        return new MoveOutcome(MoveResult.Moved);
    }
    [Fact] public void Across_volumes_the_file_is_copied_beside_the_target_and_renamed_over_it() {
        var from = Combine(_dir, "tmp", "1.cbz");
        var to = Combine(_dir, "Series", "Series 001.cbz");
        File.WriteAllText(from, "new");
        File.WriteAllText(to, "old");
        var written = Utc(2026, 1, 2, 3, 4, 5);
        File.SetLastWriteTimeUtc(from, written);
        UpgradeTrash.ReplaceFile(from, to, OneVolumePerFolder);
        Equal("new", File.ReadAllText(to));
        Equal(written, File.GetLastWriteTimeUtc(to));
        False(File.Exists(from));
        Single(Directory.EnumerateFiles(Combine(_dir, "Series")));
    }
    [Fact] public void A_rename_that_fails_throws_and_leaves_the_target_whole() {
        var from = Combine(_dir, "tmp", "1.cbz");
        var to = Combine(_dir, "Series", "Series 001.cbz");
        File.WriteAllText(from, "new");
        File.WriteAllText(to, "old");
        Throws<IOException>(() => UpgradeTrash.ReplaceFile(from, to, (_, _) => new MoveOutcome(MoveResult.Failed, new IOException("busy"))));
        Equal("old", File.ReadAllText(to));
        Equal("new", File.ReadAllText(from));
    }
}

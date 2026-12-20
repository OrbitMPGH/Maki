namespace Maki.Core.Tests;
public class FileLinkerTests : IDisposable {
    private readonly TempDir _dir = new();
    public void Dispose() {
        _dir.Dispose();GC.SuppressFinalize(this);
    }
    [Fact] public void Place_WithoutHardlink_Copies() {
        var source = Write("source.cbz", "payload");
        var target = Combine(_dir, "target.cbz");
        Equal(FilePlacement.Copied, FileLinker.Place(source, target, preferHardlink: false));
        Equal("payload", File.ReadAllText(target));
        File.WriteAllText(target, "changed");
        Equal("payload", File.ReadAllText(source));
    }
    [Fact] public void Place_WithoutHardlink_LeavesNoPartialFileAndRefusesAnExistingTarget() {
        var source = Write("source.cbz", "payload");
        var target = Write("taken.cbz", "existing");
        Throws<IOException>(() => FileLinker.Place(source, target, preferHardlink: false));
        Equal("existing", File.ReadAllText(target));
        False(File.Exists(target + ".partial"));
        var fresh = Combine(_dir, "fresh.cbz");
        FileLinker.Place(source, fresh, preferHardlink: false);
        False(File.Exists(fresh + ".partial"));
    }
    [Fact] public void Place_WithoutHardlink_WritesThroughAPartialFileSoAFailedCopyLeavesNoDestination() {
        var source = Write("source.cbz", "payload");
        var target = Combine(_dir, "target.cbz");
        Directory.CreateDirectory(target + ".partial");
        ThrowsAny<Exception>(() => FileLinker.Place(source, target, preferHardlink: false));
        False(File.Exists(target));
        True(Directory.Exists(target + ".partial"));
    }
    [Fact] public void Place_WithoutHardlink_OverwritesAStalePartialFromACrashedCopy() {
        var source = Write("source.cbz", "payload");
        var target = Combine(_dir, "target.cbz");
        File.WriteAllText(target + ".partial", "torn half of an earlier copy");
        FileLinker.Place(source, target, preferHardlink: false);
        Equal("payload", File.ReadAllText(target));
        False(File.Exists(target + ".partial"));
    }
    [Fact] public void TryHardlink_HandlesLongPathsOnWindows() {
        if (!OperatingSystem.IsWindows()) { return; }
        var nested = Combine(_dir, new string('a', 100), new string('b', 100), new string('c', 60));
        Directory.CreateDirectory(nested);
        var source = Combine(nested, "source.cbz");
        var target = Combine(nested, "linked.cbz");
        True(target.Length >= 260);
        File.WriteAllText(source, "payload");
        Equal(FilePlacement.Hardlinked, FileLinker.Place(source, target, preferHardlink: true));
        Equal("payload", File.ReadAllText(target));
    }
    [Fact] public void Place_WithHardlink_SharesContentInSameFolder() {
        var source = Write("source.cbz", "payload");
        var target = Combine(_dir, "linked.cbz");
        var placement = FileLinker.Place(source, target, preferHardlink: true);
        Equal("payload", File.ReadAllText(target));
        if (placement == FilePlacement.Hardlinked) { File.WriteAllText(source, "rewritten in place"); Equal("rewritten in place", File.ReadAllText(target)); }
    }
    [Fact] public void Hardlink_SurvivesAnAtomicRewriteOfTheOtherName() {
        var source = Write("seeding.cbz", "original");
        var target = Combine(_dir, "library.cbz");
        Equal(FilePlacement.Hardlinked, FileLinker.Place(source, target, preferHardlink: true));
        var partial = target + ".partial";
        File.WriteAllText(partial, "standardized");
        File.Move(partial, target, overwrite: true);
        Equal("standardized", File.ReadAllText(target));
        Equal("original", File.ReadAllText(source));
    }
    [Fact] public void TryHardlink_FailsWhenTargetExists() { var source = Write("source.cbz", "payload"); var target = Write("taken.cbz", "existing"); False(FileLinker.TryHardlink(source, target)); Equal("existing", File.ReadAllText(target)); }
    private string Write(string name, string content) { var path = Combine(_dir, name); File.WriteAllText(path, content); return path; }
}

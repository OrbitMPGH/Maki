using Maki.Core.Storage;
namespace Maki.Api.Tests;
public sealed class HardlinkVerdictTests : IDisposable {
    private readonly string _root = Combine(GetTempPath(), "maki-verdict-" + Guid.NewGuid().ToString("N")[..8]);
    public HardlinkVerdictTests() => Directory.CreateDirectory(Combine(_root, "Series"));
    public void Dispose() {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) {
        }
    }
    [Fact] public void A_root_is_probed_once_per_lifetime_and_only_in_its_tmp_folder() {
        var sources = new List<string>();
        var holdUp = true;
        bool Link(string source, string target) { sources.Add(source); return holdUp && FileLinker.TryHardlink(source, target); }
        long now = 1_000;
        var lifetime = (long)UpgradeTrash.HardlinkVerdictLifetime.TotalMilliseconds;
        True(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => now));
        holdUp = false;
        now += lifetime - 1;
        True(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => now));
        Single(sources);
        now += 1;
        False(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => now));
        Equal(2, sources.Count);
        All(sources, s => StartsWith(Combine(_root, ".maki", "tmp"), s));
        Empty(Directory.EnumerateFileSystemEntries(Combine(_root, "Series")));
        Empty(Directory.EnumerateFiles(Combine(_root, ".maki", "tmp")));
    }
    [Fact] public void Each_root_keeps_its_own_verdict() {
        var other = Combine(_root, "other");
        Directory.CreateDirectory(other);
        False(UpgradeTrash.HardlinksHoldUpCached(other, (_, _) => false, NullLogger.Instance, () => 0));
        True(UpgradeTrash.HardlinksHoldUpCached(_root, FileLinker.TryHardlink, NullLogger.Instance, () => 0));
        False(UpgradeTrash.HardlinksHoldUpCached(other, FileLinker.TryHardlink, NullLogger.Instance, () => 0));
    }
    [Fact] public void A_filesystem_mounted_over_the_root_is_probed_afresh() {
        var probes = 0;
        ulong device = 1;
        bool Link(string source, string target) { probes++; return device == 2 && FileLinker.TryHardlink(source, target); }
        False(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => 0, _ => device));
        False(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => 0, _ => device));
        Equal(1, probes);
        device = 2;
        True(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => 0, _ => device));
        Equal(2, probes);
        device = 1;
        False(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => 0, _ => device));
        Equal(3, probes);
    }
    [Fact] public async Task A_probe_that_hangs_holds_up_only_its_own_root() {
        var hung = Combine(_root, "hung");
        var other = Combine(_root, "other");
        Directory.CreateDirectory(hung);
        Directory.CreateDirectory(other);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var probing = Task.Run(() => UpgradeTrash.HardlinksHoldUpCached(hung, (_, _) => { entered.Set(); release.Wait(Secs(30)); return false; }, NullLogger.Instance, () => 0));
        True(entered.Wait(Secs(10)));
        try { var answer = Task.Run(() => UpgradeTrash.HardlinksHoldUpCached(other, (_, _) => false, NullLogger.Instance, () => 0)); Same(answer, await WhenAny(answer, Task.Delay(Secs(10)))); False(await answer); False(probing.IsCompleted); }
        finally { release.Set(); }
        False(await probing);
    }
    [Fact] public void A_link_left_by_an_interrupted_probe_does_not_read_as_no_hardlinks() {
        var tmp = Combine(_root, ".maki", "tmp");
        Directory.CreateDirectory(tmp);
        File.WriteAllText(Combine(tmp, "conv-hardlink.probe.link"), "left over");
        True(UpgradeTrash.HardlinksHoldUp(_root, FileLinker.TryHardlink, NullLogger.Instance));
        Empty(Directory.EnumerateFiles(tmp));
    }
}

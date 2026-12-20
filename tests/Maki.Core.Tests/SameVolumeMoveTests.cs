namespace Maki.Core.Tests;
public sealed class SameVolumeMoveTests : IDisposable {
    private readonly string _dir = Combine(GetTempPath(), $"maki-move-{Guid.NewGuid():N}");
    public SameVolumeMoveTests() => Directory.CreateDirectory(_dir);
    public void Dispose() {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) {
        }
    }
    [Fact] public void Replace_renames_over_an_existing_target_and_leaves_both_alone_when_it_cannot() {
        var a = Combine(_dir, "a.cbz");
        var b = Combine(_dir, "b.cbz");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        Equal(MoveResult.Failed, SameVolumeMove.Replace(a, Combine(_dir, "missing", "b.cbz")).Result);
        Equal("a", File.ReadAllText(a));
        Equal(MoveResult.Moved, SameVolumeMove.Replace(a, b).Result);
        False(File.Exists(a));
        Equal("a", File.ReadAllText(b));
    }
    [Fact] public void A_failed_source_unlink_takes_the_target_back_only_while_the_source_is_still_there() {
        var removed = new List<string>();
        const int enoent = 2, eio = 5;
        var stamped = new List<string>();
        var landed = SameVolumeMove.AfterFailedUnlink("from", "to", eio, _ => enoent, path => path == "to", removed.Add, stamped.Add);
        Equal(MoveResult.Moved, landed.Result);
        Empty(removed);
        var failed = SameVolumeMove.AfterFailedUnlink("from", "to", eio, _ => 0, _ => true, removed.Add, stamped.Add);
        Equal(MoveResult.Failed, failed.Result);
        False(failed.Indeterminate);
        Equal(["to"], removed);
        Empty(stamped);
    }
    [Theory] [InlineData(5)]
    public void A_source_that_cannot_be_looked_at_keeps_the_target_and_stamps_it(int lstatErrno) {
        var removed = new List<string>();
        var stamped = new List<string>();
        var outcome = SameVolumeMove.AfterFailedUnlink("from", "to", 5, _ => lstatErrno, _ => false, removed.Add, stamped.Add);
        Equal(MoveResult.Failed, outcome.Result);
        True(outcome.Indeterminate);
        Contains($"errno {lstatErrno}", outcome.Error!.Message);
        Empty(removed);
        Equal(["to"], stamped);
    }
    [Fact] public void An_indeterminate_move_is_not_done_even_when_the_source_looks_gone() {
        var a = Combine(_dir, "a.cbz");
        var b = Combine(_dir, "b.cbz");
        File.WriteAllText(b, "a");
        False(SameVolumeMove.Done(new MoveOutcome(MoveResult.Failed, Indeterminate: true), a, b));
        True(SameVolumeMove.Done(new MoveOutcome(MoveResult.Failed), a, b));
        True(SameVolumeMove.Done(new MoveOutcome(MoveResult.Moved), a, b));
    }
    [Fact] public void A_source_and_target_both_gone_is_not_a_landed_move() {
        var removed = new List<string>();
        var outcome = SameVolumeMove.AfterFailedUnlink("from", "to", 5, _ => 2, _ => false, removed.Add, _ => { });
        Equal(MoveResult.Failed, outcome.Result);
        Empty(removed);
    }
    [Fact] public void Moves_and_refuses_to_replace_an_existing_target() {
        var a = Combine(_dir, "a.cbz");
        var b = Combine(_dir, "b.cbz");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        Equal(MoveResult.TargetExists, SameVolumeMove.Move(a, b).Result);
        Equal("a", File.ReadAllText(a));
        Equal("b", File.ReadAllText(b));
        File.Delete(b);
        var outcome = SameVolumeMove.Move(a, b);
        Equal(MoveResult.Moved, outcome.Result);
        False(outcome.Racy && OperatingSystem.IsWindows());
        False(File.Exists(a));
        Equal("a", File.ReadAllText(b));
    }
    [Fact] public void Without_the_link_fallback_it_still_moves_and_refuses_an_existing_target() {
        var a = Combine(_dir, "a.cbz");
        var b = Combine(_dir, "b.cbz");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        Equal(MoveResult.TargetExists, SameVolumeMove.Move(a, b, allowLinkFallback: false).Result);
        Equal("b", File.ReadAllText(b));
        File.Delete(b);
        Equal(MoveResult.Moved, SameVolumeMove.Move(a, b, allowLinkFallback: false).Result);
        False(File.Exists(a));
        Equal("a", File.ReadAllText(b));
    }
    [Theory] [InlineData(22)]
    [InlineData(38)]
    [InlineData(95)]
    public void A_rename_the_filesystem_cannot_do_without_replacing_falls_through(int errno) => Null(SameVolumeMove.FromRenameErrno(errno));
    [Fact] public void A_rename_that_failed_for_a_reason_is_answered() { Equal(MoveResult.TargetExists, SameVolumeMove.FromRenameErrno(17)!.Value.Result); Equal(MoveResult.CrossVolume, SameVolumeMove.FromRenameErrno(18)!.Value.Result); Equal(MoveResult.Failed, SameVolumeMove.FromRenameErrno(13)!.Value.Result); }
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public void Link_then_unlink_runs_only_when_allowed(bool allowed) {
        var linked = false;
        var outcome = SameVolumeMove.Chain(() => null, () => { linked = true; return new MoveOutcome(MoveResult.Moved); }, () => new MoveOutcome(MoveResult.Moved, Racy: true), allowed);
        Equal(allowed, linked);
        Equal(!allowed, outcome.Racy);
    }
    [Fact] public void A_missing_source_fails_without_touching_the_target() { var b = Combine(_dir, "b.cbz"); Equal(MoveResult.Failed, SameVolumeMove.Move(Combine(_dir, "gone.cbz"), b).Result); False(File.Exists(b)); }
    [Fact] public void Moves_a_path_longer_than_max_path() {
        var deep = Combine(_dir, new string('d', 120), new string('e', 120));
        Directory.CreateDirectory(deep);
        var a = Combine(deep, new string('a', 30) + ".cbz");
        var b = Combine(deep, new string('b', 30) + ".cbz");
        File.WriteAllText(a, "a");
        True(b.Length > 260);
        Equal(MoveResult.Moved, SameVolumeMove.Move(a, b).Result);
        Equal("a", File.ReadAllText(b));
    }
    [Fact] public void Extended_leaves_a_short_path_alone() => Equal(@"C:\x.cbz", SameVolumeMove.Extended(@"C:\x.cbz"));
    [WindowsFact]
    public void Extended_prefixes_a_long_path() { var local = @"C:\" + new string('a', 250); Equal(@"\\?\" + local, SameVolumeMove.Extended(local)); var unc = @"\\server\share\" + new string('a', 250); Equal(@"\\?\UNC\server\share\" + new string('a', 250), SameVolumeMove.Extended(unc)); }
    [Fact] public void Landed_means_source_gone_and_target_present() { var a = Combine(_dir, "a.cbz"); var b = Combine(_dir, "b.cbz"); File.WriteAllText(b, "b"); True(SameVolumeMove.Landed(a, b)); File.WriteAllText(a, "a"); False(SameVolumeMove.Landed(a, b)); }
}

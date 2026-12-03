using Maki.Core.Storage;

namespace Maki.Core.Tests;

public sealed class SameVolumeMoveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-move-{Guid.NewGuid():N}");

    public SameVolumeMoveTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Replace_renames_over_an_existing_target_and_leaves_both_alone_when_it_cannot()
    {
        var a = Path.Combine(_dir, "a.cbz");
        var b = Path.Combine(_dir, "b.cbz");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");

        Assert.Equal(MoveResult.Failed, SameVolumeMove.Replace(a, Path.Combine(_dir, "missing", "b.cbz")).Result);
        Assert.Equal("a", File.ReadAllText(a));

        Assert.Equal(MoveResult.Moved, SameVolumeMove.Replace(a, b).Result);
        Assert.False(File.Exists(a));
        Assert.Equal("a", File.ReadAllText(b));
    }

    [Fact]
    public void A_failed_source_unlink_takes_the_target_back_only_while_the_source_is_still_there()
    {
        var removed = new List<string>();

        const int enoent = 2, eio = 5;

        var stamped = new List<string>();
        var landed = SameVolumeMove.AfterFailedUnlink("from", "to", eio, _ => enoent, path => path == "to", removed.Add, stamped.Add);
        Assert.Equal(MoveResult.Moved, landed.Result);
        Assert.Empty(removed);

        var failed = SameVolumeMove.AfterFailedUnlink("from", "to", eio, _ => 0, _ => true, removed.Add, stamped.Add);
        Assert.Equal(MoveResult.Failed, failed.Result);
        Assert.False(failed.Indeterminate);
        Assert.Equal(["to"], removed);
        Assert.Empty(stamped);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(116)]
    public void A_source_that_cannot_be_looked_at_keeps_the_target_and_stamps_it(int lstatErrno)
    {
        var removed = new List<string>();
        var stamped = new List<string>();

        var outcome = SameVolumeMove.AfterFailedUnlink("from", "to", 5, _ => lstatErrno, _ => false, removed.Add, stamped.Add);

        Assert.Equal(MoveResult.Failed, outcome.Result);
        Assert.True(outcome.Indeterminate);
        Assert.Contains($"errno {lstatErrno}", outcome.Error!.Message);
        Assert.Empty(removed);
        Assert.Equal(["to"], stamped);
    }

    [Fact]
    public void An_indeterminate_move_is_not_done_even_when_the_source_looks_gone()
    {
        var a = Path.Combine(_dir, "a.cbz");
        var b = Path.Combine(_dir, "b.cbz");
        File.WriteAllText(b, "a");

        Assert.False(SameVolumeMove.Done(new MoveOutcome(MoveResult.Failed, Indeterminate: true), a, b));
        Assert.True(SameVolumeMove.Done(new MoveOutcome(MoveResult.Failed), a, b));
        Assert.True(SameVolumeMove.Done(new MoveOutcome(MoveResult.Moved), a, b));
    }

    [Fact]
    public void A_source_and_target_both_gone_is_not_a_landed_move()
    {
        var removed = new List<string>();

        var outcome = SameVolumeMove.AfterFailedUnlink("from", "to", 5, _ => 2, _ => false, removed.Add, _ => { });

        Assert.Equal(MoveResult.Failed, outcome.Result);
        Assert.Empty(removed);
    }

    [Fact]
    public void Moves_and_refuses_to_replace_an_existing_target()
    {
        var a = Path.Combine(_dir, "a.cbz");
        var b = Path.Combine(_dir, "b.cbz");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");

        Assert.Equal(MoveResult.TargetExists, SameVolumeMove.Move(a, b).Result);
        Assert.Equal("a", File.ReadAllText(a));
        Assert.Equal("b", File.ReadAllText(b));

        File.Delete(b);
        var outcome = SameVolumeMove.Move(a, b);
        Assert.Equal(MoveResult.Moved, outcome.Result);
        Assert.False(outcome.Racy && OperatingSystem.IsWindows());
        Assert.False(File.Exists(a));
        Assert.Equal("a", File.ReadAllText(b));
    }

    [Fact]
    public void Without_the_link_fallback_it_still_moves_and_refuses_an_existing_target()
    {
        var a = Path.Combine(_dir, "a.cbz");
        var b = Path.Combine(_dir, "b.cbz");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");

        Assert.Equal(MoveResult.TargetExists, SameVolumeMove.Move(a, b, allowLinkFallback: false).Result);
        Assert.Equal("b", File.ReadAllText(b));

        File.Delete(b);
        Assert.Equal(MoveResult.Moved, SameVolumeMove.Move(a, b, allowLinkFallback: false).Result);
        Assert.False(File.Exists(a));
        Assert.Equal("a", File.ReadAllText(b));
    }

    [Theory]
    [InlineData(22)]
    [InlineData(38)]
    [InlineData(95)]
    public void A_rename_the_filesystem_cannot_do_without_replacing_falls_through(int errno) =>
        Assert.Null(SameVolumeMove.FromRenameErrno(errno));

    [Fact]
    public void A_rename_that_failed_for_a_reason_is_answered()
    {
        Assert.Equal(MoveResult.TargetExists, SameVolumeMove.FromRenameErrno(17)!.Value.Result);
        Assert.Equal(MoveResult.CrossVolume, SameVolumeMove.FromRenameErrno(18)!.Value.Result);
        Assert.Equal(MoveResult.Failed, SameVolumeMove.FromRenameErrno(13)!.Value.Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Link_then_unlink_runs_only_when_allowed(bool allowed)
    {
        var linked = false;
        var outcome = SameVolumeMove.Chain(
            () => null,
            () =>
            {
                linked = true;
                return new MoveOutcome(MoveResult.Moved);
            },
            () => new MoveOutcome(MoveResult.Moved, Racy: true),
            allowed);

        Assert.Equal(allowed, linked);
        Assert.Equal(!allowed, outcome.Racy);
    }

    [Fact]
    public void A_missing_source_fails_without_touching_the_target()
    {
        var b = Path.Combine(_dir, "b.cbz");
        Assert.Equal(MoveResult.Failed, SameVolumeMove.Move(Path.Combine(_dir, "gone.cbz"), b).Result);
        Assert.False(File.Exists(b));
    }

    [Fact]
    public void Moves_a_path_longer_than_max_path()
    {
        var deep = Path.Combine(_dir, new string('d', 120), new string('e', 120));
        Directory.CreateDirectory(deep);
        var a = Path.Combine(deep, new string('a', 30) + ".cbz");
        var b = Path.Combine(deep, new string('b', 30) + ".cbz");
        File.WriteAllText(a, "a");
        Assert.True(b.Length > 260);

        Assert.Equal(MoveResult.Moved, SameVolumeMove.Move(a, b).Result);
        Assert.Equal("a", File.ReadAllText(b));
    }

    [Fact]
    public void Extended_leaves_a_short_path_alone() =>
        Assert.Equal(@"C:\x.cbz", SameVolumeMove.Extended(@"C:\x.cbz"));

    [WindowsFact]
    public void Extended_prefixes_a_long_path()
    {
        var local = @"C:\" + new string('a', 250);
        Assert.Equal(@"\\?\" + local, SameVolumeMove.Extended(local));
        var unc = @"\\server\share\" + new string('a', 250);
        Assert.Equal(@"\\?\UNC\server\share\" + new string('a', 250), SameVolumeMove.Extended(unc));
    }

    [Fact]
    public void Landed_means_source_gone_and_target_present()
    {
        var a = Path.Combine(_dir, "a.cbz");
        var b = Path.Combine(_dir, "b.cbz");
        File.WriteAllText(b, "b");
        Assert.True(SameVolumeMove.Landed(a, b));
        File.WriteAllText(a, "a");
        Assert.False(SameVolumeMove.Landed(a, b));
    }
}

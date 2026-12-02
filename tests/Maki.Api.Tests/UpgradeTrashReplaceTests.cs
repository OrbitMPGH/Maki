using Maki.Api.Services;
using Maki.Core.Storage;

namespace Maki.Api.Tests;

/// <summary><see cref="UpgradeTrash.ReplaceFile(string, string)"/>: a rename over the target, staged beside it across volumes.</summary>
public sealed class UpgradeTrashReplaceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"maki-replace-{Guid.NewGuid():N}");

    public UpgradeTrashReplaceTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "tmp"));
        Directory.CreateDirectory(Path.Combine(_dir, "Series"));
    }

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

    /// <summary>A rename that refuses anything outside the target's folder, as one across mounts does.</summary>
    private static MoveOutcome OneVolumePerFolder(string from, string to)
    {
        if (Path.GetDirectoryName(from) != Path.GetDirectoryName(to))
        {
            return new MoveOutcome(MoveResult.CrossVolume);
        }

        File.Move(from, to, overwrite: true);
        return new MoveOutcome(MoveResult.Moved);
    }

    [Fact]
    public void Across_volumes_the_file_is_copied_beside_the_target_and_renamed_over_it()
    {
        var from = Path.Combine(_dir, "tmp", "1.cbz");
        var to = Path.Combine(_dir, "Series", "Series 001.cbz");
        File.WriteAllText(from, "new");
        File.WriteAllText(to, "old");
        var written = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(from, written);

        UpgradeTrash.ReplaceFile(from, to, OneVolumePerFolder);

        Assert.Equal("new", File.ReadAllText(to));
        Assert.Equal(written, File.GetLastWriteTimeUtc(to));
        Assert.False(File.Exists(from));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_dir, "Series")));
    }

    [Fact]
    public void A_rename_that_fails_throws_and_leaves_the_target_whole()
    {
        var from = Path.Combine(_dir, "tmp", "1.cbz");
        var to = Path.Combine(_dir, "Series", "Series 001.cbz");
        File.WriteAllText(from, "new");
        File.WriteAllText(to, "old");

        Assert.Throws<IOException>(() => UpgradeTrash.ReplaceFile(from, to,
            (_, _) => new MoveOutcome(MoveResult.Failed, new IOException("busy"))));

        Assert.Equal("old", File.ReadAllText(to));
        Assert.Equal("new", File.ReadAllText(from));
    }
}

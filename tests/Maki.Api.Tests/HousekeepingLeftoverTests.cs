using Maki.Api.Jobs;
using Maki.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// What a process killed mid-way leaves behind is swept once it is a day old, and nothing newer or of
/// another shape is touched. Before these sweeps each kill leaked its files for good.
/// </summary>
public sealed class HousekeepingLeftoverTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-leftovers-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string FileAt(string name, TimeSpan age)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, [1]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private string FolderAt(string name, TimeSpan age)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "maki.db"), [1]);
        Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    // CbzPackager writes "<id>.cbz.<guid>.partial", which the "*.cbz.partial" pattern never matched.
    [Fact]
    public void A_packager_partial_in_tmp_is_swept_unless_its_row_is_live()
    {
        var orphan = FileAt("41.cbz.0123456789abcdef0123456789abcdef.partial", TimeSpan.FromDays(2));
        var live = FileAt("42.cbz.0123456789abcdef0123456789abcdef.partial", TimeSpan.FromDays(2));

        Assert.True(HousekeepingJob.SweepTmp(_dir, new HashSet<string> { "42" }, DateTime.UtcNow, NullLogger.Instance, default));

        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(live));
    }

    [Fact]
    public void Backup_and_restore_leftovers_go_after_a_day_and_finished_backups_stay()
    {
        var day = TimeSpan.FromDays(1) + TimeSpan.FromMinutes(5);
        string[] stale =
        [
            FileAt(".0123abcd.db.tmp", day),
            FileAt(".upload-0123abcd.tmp", day),
            FileAt("maki-20261201-010000-000-auto.zip" + BackupService.PartialSuffix, day),
            FolderAt(".restore-staging-0123abcd", day),
            FolderAt(".restore-previous-0123abcd", day),
        ];
        var backup = FileAt("maki-20261201-010000-000-auto.zip", day);
        var writing = FileAt(".4567cdef.db.tmp", TimeSpan.FromMinutes(5));

        var cutoff = DateTime.UtcNow.AddDays(-1);
        HousekeepingJob.SweepLeftovers(_dir, BackupService.BackupLeftovers, cutoff, NullLogger.Instance);
        HousekeepingJob.SweepLeftovers(_dir, BackupService.RestoreLeftovers, cutoff, NullLogger.Instance);

        Assert.All(stale, path => Assert.False(Path.Exists(path), path));
        Assert.True(File.Exists(backup));
        Assert.True(File.Exists(writing));
    }
}

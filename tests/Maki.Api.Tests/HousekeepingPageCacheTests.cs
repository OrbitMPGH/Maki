using System.Data.Common;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The page-cache sweep in <see cref="HousekeepingJob"/> deletes only folders nothing is using.</summary>
public class HousekeepingPageCacheTests : IDisposable
{
    private readonly UpgradeWorld _world = new();

    public HousekeepingPageCacheTests() => _world.Seed();

    public void Dispose() => _world.Dispose();

    private int SeedRow(QueueStatus status)
    {
        using var db = _world.Db.NewContext();
        var item = new DownloadQueueItem { SeriesId = _world.SeriesId, Status = status, QueuedAt = DateTime.UtcNow };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    private string CacheDir(string name, TimeSpan age)
    {
        var dir = Path.Combine(_world.Paths.DownloadCacheDir, name);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "001.png"), [1]);
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow - age);
        return dir;
    }

    private async Task HousekeepAsync(params IInterceptor[] interceptors)
    {
        using var db = new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(_world.Db.Options).AddInterceptors(interceptors).Options);
        var job = new HousekeepingJob(db, _world.Paths,
            new UpgradeTrashService(db, _world.Settings, NullLogger<UpgradeTrashService>.Instance),
            new UpscaleCache(_world.Paths, _world.Settings, NullLogger<UpscaleCache>.Instance),
            NullLogger<HousekeepingJob>.Instance);
        await job.Execute(new TestJobContext());
    }

    [Fact]
    public async Task A_folder_written_in_the_last_hour_is_kept_and_an_older_orphan_goes()
    {
        var fresh = CacheDir("9001", TimeSpan.FromMinutes(5));
        var stale = CacheDir("9002", TimeSpan.FromHours(2));
        var probe = CacheDir("probe", TimeSpan.FromMinutes(5));

        await HousekeepAsync();

        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(probe));
        Assert.False(Directory.Exists(stale));
    }

    [Fact]
    public async Task A_row_requeued_after_the_sweep_read_the_queue_keeps_its_pages()
    {
        var id = SeedRow(QueueStatus.Failed);
        var pages = CacheDir(id.ToString(), TimeSpan.FromHours(2));
        var requeue = new AfterFirstQueueRead(
            $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.Queued} WHERE \"Id\" = {id}");

        await HousekeepAsync(requeue);

        Assert.True(requeue.Fired);
        Assert.True(Directory.Exists(pages));
    }

    /// <summary>Runs <paramref name="sql"/> just before the second query of the queue table, after the sweep took its snapshot.</summary>
    private sealed class AfterFirstQueueRead(string sql) : DbCommandInterceptor
    {
        private int _reads;

        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("FROM \"DownloadQueue\"", StringComparison.Ordinal) && ++_reads == 2)
            {
                Fired = true;
                await using var other = command.Connection!.CreateCommand();
                other.Transaction = command.Transaction;
                other.CommandText = sql;
                await other.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    // Every profile save moves its version and the scan writes a new generation of memos, so dead
    // generations piled up and every scan read them by series.
    [Fact]
    public async Task Upgrade_memos_of_an_old_profile_version_go_and_reverted_ones_stay()
    {
        var (chapterId, _) = _world.Chapter(1);
        using (var db = _world.Db.NewContext())
        {
            db.UpgradeProfiles.Single(p => p.Id == _world.ProfileId).Version = 2;
            UpgradeAttempt Memo(string id, int version, string reason) => new()
            {
                ChapterId = chapterId, SeriesId = _world.SeriesId, SourceMappingId = _world.OfficialMappingId,
                SourceChapterId = id, ProfileId = _world.ProfileId, ProfileVersion = version, Reason = reason,
            };
            db.UpgradeAttempts.AddRange(
                Memo("old", 1, Maki.Core.Quality.UpgradeReasons.ScoreNotHigher),
                Memo("current", 2, Maki.Core.Quality.UpgradeReasons.ScoreNotHigher),
                Memo("reverted", 1, Maki.Core.Quality.UpgradeReasons.RevertedByUser));
            db.SaveChanges();
        }

        await HousekeepAsync();

        using var check = _world.Db.NewContext();
        Assert.Equal(["current", "reverted"], check.UpgradeAttempts.IgnoreQueryFilters().Select(a => a.SourceChapterId).OrderBy(x => x).ToList());
    }
}

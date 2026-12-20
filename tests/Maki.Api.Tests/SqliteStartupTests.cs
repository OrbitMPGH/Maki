using Maki.Metadata;
namespace Maki.Api.Tests;
public class SqliteStartupTests : IDisposable {
    private readonly TempDir _dir = new();
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
    [Fact] public void Prepare_creates_the_database_before_the_keeper_and_sweeps_a_directory_once_per_process() {
        var paths = new AppPaths(_dir);
        var stale = Combine(_dir, "embeddings.db-shm");
        File.WriteAllBytes(stale, new byte[32768]);
        SqliteStartup.Prepare(paths, NullLogger.Instance);
        True(File.Exists(paths.DatabasePath));
        Equal(OperatingSystem.IsLinux(), SqliteKeeper.For(paths.DatabasePath).IsOpen);
        Equal(!OperatingSystem.IsLinux(), File.Exists(stale));
        File.WriteAllBytes(stale, new byte[32768]);
        SqliteStartup.Prepare(paths, NullLogger.Instance);
        True(File.Exists(stale));
        var keeper = SqliteKeeper.For(paths.DatabasePath);
        SqliteStartup.Release(paths);
        False(keeper.IsOpen);
        SqliteKeeper.For(paths.DatabasePath).Attach();
        False(SqliteKeeper.For(paths.DatabasePath).IsOpen);
    }
}

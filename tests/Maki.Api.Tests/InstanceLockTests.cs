using Maki.Api.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class InstanceLockTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("maki-instance-").FullName;
    private readonly AppPaths _paths;

    public InstanceLockTests() => _paths = new AppPaths(Path.Combine(_temp, "config"));

    public void Dispose()
    {
        InstanceLock.Release(_paths);
        Directory.Delete(_temp, recursive: true);
    }

    private string LockFile => Path.Combine(_paths.ConfigDir, "maki.lock");

    [Fact]
    public void A_second_maki_on_the_folder_does_not_start()
    {
        using (InstanceLock.Open(LockFile))
        {
            var refused = Assert.Throws<IOException>(() => InstanceLock.Take(_paths, TimeSpan.Zero, NullLogger.Instance));
            Assert.Contains(_paths.ConfigDir, refused.Message);
        }

        InstanceLock.Take(_paths, TimeSpan.Zero, NullLogger.Instance);
        Assert.Throws<IOException>(() => InstanceLock.Open(LockFile).Dispose());
    }

    [Fact]
    public async Task One_that_is_stopping_is_waited_for()
    {
        var first = InstanceLock.Open(LockFile);
        var second = Task.Run(() => InstanceLock.Take(_paths, TimeSpan.FromSeconds(30), NullLogger.Instance));
        await Task.Delay(100);
        Assert.False(second.IsCompleted);

        await first.DisposeAsync();

        await second.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void The_same_process_takes_it_again_and_a_stop_lets_go()
    {
        InstanceLock.Take(_paths, TimeSpan.Zero, NullLogger.Instance);
        InstanceLock.Take(_paths, TimeSpan.Zero, NullLogger.Instance);
        InstanceLock.Release(_paths);

        InstanceLock.Open(LockFile).Dispose();
    }

    [Fact]
    public void A_folder_that_takes_no_lock_file_starts_all_the_same()
    {
        Directory.CreateDirectory(LockFile);

        InstanceLock.Take(_paths, TimeSpan.Zero, NullLogger.Instance);
    }
}

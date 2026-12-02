using Maki.Api.Services;
using Maki.Core.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The per-root hardlink verdict behind the swaps and the moves that may link then unlink: probed in
/// <c>&lt;root&gt;/.maki/tmp</c> only, and asked again once it is older than its lifetime.
/// </summary>
public sealed class HardlinkVerdictTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-verdict-" + Guid.NewGuid().ToString("N")[..8]);

    public HardlinkVerdictTests() => Directory.CreateDirectory(Path.Combine(_root, "Series"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void A_root_is_probed_once_per_lifetime_and_only_in_its_tmp_folder()
    {
        var sources = new List<string>();
        var holdUp = true;
        bool Link(string source, string target)
        {
            sources.Add(source);
            return holdUp && FileLinker.TryHardlink(source, target);
        }

        long now = 1_000;
        var lifetime = (long)UpgradeTrash.HardlinkVerdictLifetime.TotalMilliseconds;
        Assert.True(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => now));

        holdUp = false;
        now += lifetime - 1;
        Assert.True(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => now));
        Assert.Single(sources);

        now += 1;
        Assert.False(UpgradeTrash.HardlinksHoldUpCached(_root, Link, NullLogger.Instance, () => now));
        Assert.Equal(2, sources.Count);

        Assert.All(sources, s => Assert.StartsWith(Path.Combine(_root, ".maki", "tmp"), s));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "Series")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, ".maki", "tmp")));
    }

    [Fact]
    public void Each_root_keeps_its_own_verdict()
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);

        Assert.False(UpgradeTrash.HardlinksHoldUpCached(other, (_, _) => false, NullLogger.Instance, () => 0));
        Assert.True(UpgradeTrash.HardlinksHoldUpCached(_root, FileLinker.TryHardlink, NullLogger.Instance, () => 0));
        Assert.False(UpgradeTrash.HardlinksHoldUpCached(other, FileLinker.TryHardlink, NullLogger.Instance, () => 0));
    }
}

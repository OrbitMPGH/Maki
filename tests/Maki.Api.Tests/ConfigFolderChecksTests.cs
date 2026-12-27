using Maki.Api.Configuration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class ConfigFolderChecksTests : IDisposable
{
    private readonly AppPaths _paths = new(Directory.CreateTempSubdirectory("maki-config-").FullName);

    public void Dispose() => Directory.Delete(_paths.ConfigDir, recursive: true);

    private string Protect(string text)
    {
        using var services = new ServiceCollection()
            .AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(_paths.DataProtectionKeysDir)).SetApplicationName("Maki")
            .Services.BuildServiceProvider();
        return services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect(text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(900)]
    public void A_damaged_sign_in_key_is_put_aside_and_signing_in_works_again(int zeros)
    {
        Protect("a");
        var key = Assert.Single(Directory.GetFiles(_paths.DataProtectionKeysDir, "key-*.xml"));
        var damaged = Path.Combine(_paths.DataProtectionKeysDir, $"key-{Guid.NewGuid()}.xml");
        File.WriteAllBytes(damaged, new byte[zeros]);
        Assert.ThrowsAny<Exception>(() => Protect("b"));

        ConfigFolderChecks.SetAsideBrokenKeys(_paths, NullLogger.Instance);

        Protect("c");
        Assert.True(File.Exists(key));
        Assert.True(File.Exists(damaged + ".corrupt"));
        Assert.False(File.Exists(damaged));
    }

    [Fact]
    public void Other_users_lose_access_to_secrets_and_the_group_keeps_it()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const UnixFileMode open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.WriteAllText(_paths.DatabasePath, "");
        File.SetUnixFileMode(_paths.DatabasePath, open);
        File.SetUnixFileMode(_paths.BackupDir, open | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);

        ConfigFolderChecks.CloseToOthers(_paths, NullLogger.Instance);

        Assert.Equal(open & ~UnixFileMode.OtherRead, File.GetUnixFileMode(_paths.DatabasePath));
        Assert.Equal((open & ~UnixFileMode.OtherRead) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute,
            File.GetUnixFileMode(_paths.BackupDir));
    }

    [Theory]
    [InlineData("nfs4", "NFS")]
    [InlineData("nfs", "NFS")]
    [InlineData("cifs", "SMB")]
    [InlineData("smb2", "SMB")]
    [InlineData("ext4", null)]
    [InlineData("fuse", null)]
    [InlineData("overlay", null)]
    public void Only_network_shares_are_named(string format, string? name) =>
        Assert.Equal(name, ConfigFolderChecks.NetworkName(format));
}

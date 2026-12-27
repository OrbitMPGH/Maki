using Maki.Api.Configuration;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Isolated temporary workspace backed by a real SQLite database file on disk (WAL mode)
/// and real comic directories, optionally mounted on small macOS hdiutil disk images.
/// </summary>
internal sealed class FaultWorkspace : IDisposable
{
    private readonly bool _ownsRootDir;
    private readonly List<DiskImageVolume> _volumes = [];
    private bool _disposed;

    public string RootDir { get; }
    public string ConfigDir { get; }
    public string LibraryDir { get; }
    public string SecondaryLibraryDir { get; }
    public string ExternalDir { get; }
    public string DbPath => Path.Combine(ConfigDir, "maki.db");
    public AppPaths Paths { get; }

    public DiskImageVolume? LibraryVolume { get; }
    public DiskImageVolume? ConfigVolume { get; }

    private FaultWorkspace(
        string rootDir,
        bool ownsRootDir,
        string configDir,
        string libraryDir,
        string secondaryLibraryDir,
        string externalDir,
        DiskImageVolume? libraryVolume,
        DiskImageVolume? configVolume)
    {
        RootDir = rootDir;
        _ownsRootDir = ownsRootDir;
        ConfigDir = configDir;
        LibraryDir = libraryDir;
        SecondaryLibraryDir = secondaryLibraryDir;
        ExternalDir = externalDir;
        LibraryVolume = libraryVolume;
        ConfigVolume = configVolume;
        if (libraryVolume is not null)
        {
            _volumes.Add(libraryVolume);
        }

        if (configVolume is not null)
        {
            _volumes.Add(configVolume);
        }

        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(LibraryDir);
        Directory.CreateDirectory(SecondaryLibraryDir);
        Directory.CreateDirectory(ExternalDir);
        Paths = new AppPaths(ConfigDir);
    }

    public static FaultWorkspace Create(
        bool libraryDiskImage = false,
        bool configDiskImage = false,
        int diskImageSizeMb = 6)
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"maki-fault-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDir);

        DiskImageVolume? libVol = null;
        DiskImageVolume? cfgVol = null;
        try
        {
            string libraryDir;
            if (libraryDiskImage)
            {
                libVol = DiskImageVolume.Create(Path.Combine(rootDir, "imgs"), "lib", diskImageSizeMb);
                libraryDir = Path.Combine(libVol.MountPoint, "library");
            }
            else
            {
                libraryDir = Path.Combine(rootDir, "library");
            }

            string configDir;
            if (configDiskImage)
            {
                cfgVol = DiskImageVolume.Create(Path.Combine(rootDir, "imgs"), "cfg", diskImageSizeMb);
                configDir = Path.Combine(cfgVol.MountPoint, "config");
            }
            else
            {
                configDir = Path.Combine(rootDir, "config");
            }

            var ws = new FaultWorkspace(
                rootDir,
                ownsRootDir: true,
                configDir,
                libraryDir,
                Path.Combine(rootDir, "library2"),
                Path.Combine(rootDir, "external"),
                libVol,
                cfgVol);

            ws.InitializeDatabase();
            return ws;
        }
        catch
        {
            libVol?.Dispose();
            cfgVol?.Dispose();
            TryDeleteDir(rootDir);
            throw;
        }
    }

    /// <summary>Opens an existing workspace directory from inside a Maki.FaultChild process.</summary>
    public static FaultWorkspace OpenExisting(string rootDir, string configDir, string libraryDir, string secondaryLibraryDir, string externalDir) =>
        new(rootDir, ownsRootDir: false, configDir, libraryDir, secondaryLibraryDir, externalDir, libraryVolume: null, configVolume: null);

    public void InitializeDatabase()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllBytes(DbPath, TestDb.TemplateBytes);
        using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
    }

    public DbContextOptions<MakiDbContext> CreateOptions(bool interceptFaults = false)
    {
        var builder = new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite($"Data Source={DbPath};Pooling=False")
            .UseMemoryCache(TestDb.TestQueryCache)
            .AddInterceptors(new SqlitePragmaInterceptor());

        if (interceptFaults)
        {
            builder.AddInterceptors(FaultDbInterceptor.Instance);
        }

        return builder.Options;
    }

    public MakiDbContext NewContext(bool interceptFaults = false, DataScope? scope = null) =>
        new(CreateOptions(interceptFaults), scope ?? new DataScope());

    public IServiceScopeFactory CreateScopeFactory(bool interceptFaults = false, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewContext(interceptFaults));
        services.AddSingleton(Paths);
        configure?.Invoke(services);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    public void ClearDbPools()
    {
        SqliteConnection.ClearAllPools();
    }

    /// <summary>Sets LastWriteTimeUtc of all files and directories under a directory so housekeeping age cutoffs trigger.</summary>
    public static void AgeFilesUnder(string directory, TimeSpan age)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        var stamp = DateTime.UtcNow - age;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetLastWriteTimeUtc(file, stamp);
            }
            catch
            {
            }
        }

        // Age subdirectories bottom-up so parent directory mtimes are not bumped by child updates.
        foreach (var dir in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                Directory.SetLastWriteTimeUtc(dir, stamp);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearDbPools();

        foreach (var vol in _volumes)
        {
            try { vol.Dispose(); } catch { }
        }

        if (_ownsRootDir)
        {
            TryDeleteDir(RootDir);
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                // Restore permissions in case an unreadable-folder test left chmod 000 behind.
                if (!OperatingSystem.IsWindows())
                {
                    RestorePermissions(path);
                }

                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void RestorePermissions(string dir)
    {
        try
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                RestorePermissions(sub);
            }
        }
        catch
        {
        }
    }
}

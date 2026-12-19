namespace Maki.Api.Configuration;

// State root resolution: MAKI_CONFIG_DIR, else /config (Docker), else per-user AppData\Maki.
public class AppPaths
{
    public const string SharedDumpVariable = "MAKI_SHARED_DUMP_DIR";

    public AppPaths() : this(Resolve(), Environment.GetEnvironmentVariable(SharedDumpVariable)) { }

    public AppPaths(string configDir, string? sharedDumpDir = null)
    {
        ConfigDir = configDir;
        SharesMangaBakaDump = !string.IsNullOrWhiteSpace(sharedDumpDir)
            && !string.Equals(Path.GetFullPath(sharedDumpDir).TrimEnd('\\', '/'),
                Path.GetFullPath(configDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        MangaBakaDbPath = Path.Combine(SharesMangaBakaDump ? sharedDumpDir! : ConfigDir, "mangabaka.db");

        foreach (var dir in (string[])[ConfigDir, DataProtectionKeysDir, LogDir, CacheDir, MediaCoverDir, BackupDir])
            Directory.CreateDirectory(dir);
    }

    internal static string ResolveConfigDir() => Resolve();

    private static string Resolve()
    {
        var configured = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        return Directory.Exists("/config")
            ? "/config"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Maki");
    }

    public string ConfigDir { get; }
    public string ConfigFile => Path.Combine(ConfigDir, "config.json");
    public string DatabasePath => Path.Combine(ConfigDir, "maki.db");
    public string MangaBakaDbPath { get; }
    // Worktree dev setting: read one shared dump copy without downloading, refreshing, or backfilling it.
    public bool SharesMangaBakaDump { get; }
    public string EmbeddingsDbPath => Path.Combine(ConfigDir, "embeddings.db");
    public string RecoGraphDbPath => Path.Combine(ConfigDir, "reco-edges.db");
    public string CoReadDbPath => Path.Combine(ConfigDir, "coread-edges.db");
    public string TasteVectorsDbPath => Path.Combine(ConfigDir, "taste-vectors.db");
    public string FeelVectorsDbPath => Path.Combine(ConfigDir, "feel-vectors.db");
    public string EaseDbPath => Path.Combine(ConfigDir, "ease-table.db");
    public string PageShareDbPath => Path.Combine(ConfigDir, "page-share.db");
    public string PageShareFeelDbPath => Path.Combine(ConfigDir, "page-share-feel.db");
    public string ReaderCohortsDbPath => Path.Combine(ConfigDir, "reader-cohorts.db");
    public string ModelsDir => Path.Combine(ConfigDir, "models");
    public string LogDir => Path.Combine(ConfigDir, "logs");
    public string CacheDir => Path.Combine(ConfigDir, "cache");
    public string DownloadCacheDir => Path.Combine(CacheDir, "downloads");
    public string ReaderCacheDir => Path.Combine(CacheDir, "reader");
    public string SourcePreviewDir => Path.Combine(CacheDir, "sourcepreview");
    public string SeriesPreviewDir => Path.Combine(CacheDir, "seriespreview");
    public string ConversionPreviewDir => Path.Combine(CacheDir, "conversion-preview");
    public string MediaCoverDir => Path.Combine(ConfigDir, "MediaCover");
    public string BackupDir => Path.Combine(ConfigDir, "backups");
    // Credential material (signs session cookies and antiforgery tokens); excluded from backups.
    public string DataProtectionKeysDir => Path.Combine(ConfigDir, "dataprotection-keys");
    public string RestorePendingDir => Path.Combine(ConfigDir, "restore-pending");
}

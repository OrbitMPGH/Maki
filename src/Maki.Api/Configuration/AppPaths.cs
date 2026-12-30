using Maki.Metadata.Embedding;

namespace Maki.Api.Configuration;

/// <summary>
/// Resolves where Maki keeps its state. Order: MAKI_CONFIG_DIR env var,
/// /config when it exists (Docker convention), else a per-user app-data folder.
/// </summary>
public class AppPaths
{
    public const string SharedDumpVariable = "MAKI_SHARED_DUMP_DIR";

    public AppPaths() : this(Resolve(), Environment.GetEnvironmentVariable(SharedDumpVariable))
    {
    }

    /// <summary>
    /// State under <paramref name="configDir"/>, whatever MAKI_CONFIG_DIR says. A
    /// <paramref name="sharedDumpDir"/> other than the config dir reads <c>mangabaka.db</c> from
    /// there instead and never writes it (<see cref="SharesMangaBakaDump"/>).
    /// </summary>
    public AppPaths(string configDir, string? sharedDumpDir = null)
    {
        ConfigDir = configDir;
        SharesMangaBakaDump = !string.IsNullOrWhiteSpace(sharedDumpDir)
            && !string.Equals(Path.GetFullPath(sharedDumpDir).TrimEnd('\\', '/'),
                Path.GetFullPath(configDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        MangaBakaDbPath = Path.Combine(SharesMangaBakaDump ? sharedDumpDir! : ConfigDir, "mangabaka.db");
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(DataProtectionKeysDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(MediaCoverDir);
        Directory.CreateDirectory(BackupDir);
    }

    /// <summary>The config dir this process would use, without creating anything.</summary>
    internal static string ResolveConfigDir() => Resolve();

    private static string Resolve()
    {
        var configured = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return FromSetting(configured.Trim(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }

        return Directory.Exists("/config")
            ? "/config"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Maki");
    }

    /// <summary>
    /// A leading "~/" is the home folder. A shell expands it, but a compose file or a service unit hands it over as
    /// typed, which made a folder named "~".
    /// </summary>
    internal static string ExpandHome(string path) =>
        ExpandHome(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// The folder MAKI_CONFIG_DIR names. Up to 0.42 a "~" was taken as typed, so a library that is still in that
    /// folder, with none in the home folder, stays in use instead of Maki starting empty.
    /// </summary>
    internal static string FromSetting(string path, string home, Func<string, bool>? hasDatabase = null)
    {
        hasDatabase ??= folder => File.Exists(Path.Combine(folder, "maki.db"));
        var typed = path.StartsWith('~') && hasDatabase(path);
        if (typed && string.IsNullOrEmpty(home))
        {
            return path;
        }

        var expanded = ExpandHome(path, home);
        return typed && !hasDatabase(expanded) ? path : expanded;
    }

    internal static string ExpandHome(string path, string home)
    {
        if (path != "~" && !path.StartsWith("~/", StringComparison.Ordinal) && !path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return path;
        }

        if (string.IsNullOrEmpty(home))
        {
            throw new InvalidOperationException(
                $"MAKI_CONFIG_DIR is {path}, and the user Maki runs as has no home folder. Write the whole path instead");
        }

        return path.Length == 1 ? home : home.TrimEnd('/', '\\') + path[1..];
    }

    public string ConfigDir { get; }
    public string ConfigFile => Path.Combine(ConfigDir, "config.json");
    public string DatabasePath => Path.Combine(ConfigDir, "maki.db");
    public string MangaBakaDbPath { get; }

    /// <summary>
    /// A dev setting (<see cref="SharedDumpVariable"/>) so worktree instances read one copy of the
    /// 3.7 GB dump instead of each downloading their own. Such an instance never downloads, refreshes
    /// or backfills it: the instance that owns that folder does.
    /// </summary>
    public bool SharesMangaBakaDump { get; }
    public string EmbeddingsDbPath => Path.Combine(ConfigDir, "embeddings.db");

    /// <summary>
    /// The co-recommendation edge graph. This is the folded <c>pair</c> artifact that
    /// <c>distribution/fetch-reco-graph.cs</c> exports, never its <c>reco-graph.db</c> working file.
    /// Optional: absent simply means the channel contributes nothing.
    /// </summary>
    public string RecoGraphDbPath => Path.Combine(ConfigDir, "reco-edges.db");

    /// <summary>
    /// The co-read edge artifact. Never <c>coread-graph.db</c>, which is the fetcher's working
    /// state and holds per-user reading data.
    /// </summary>
    public string CoReadDbPath => Path.Combine(ConfigDir, "coread-edges.db");

    /// <summary>
    /// The behavioural item vectors. Like both graph artifacts, absent is the normal state and the
    /// channel simply contributes nothing; unlike them this is a factor matrix rather than a pair
    /// table, so it is the vector index that loads it and the index that has to be invalidated when
    /// it changes.
    /// </summary>
    public string TasteVectorsDbPath => Path.Combine(ConfigDir, "taste-vectors.db");

    /// <summary>
    /// Recommendation-only feel vectors loaded by <c>VectorIndexCache</c> alongside the search
    /// index. Absent is the normal state: the series-page rail falls back to Arctic text vectors.
    /// </summary>
    public string FeelVectorsDbPath => Path.Combine(ConfigDir, "feel-vectors.db");

    /// <summary>Published descriptive-search profiles (<c>search-profiles.db</c>).</summary>
    public string SearchProfilesDbPath => Path.Combine(ConfigDir, "search-profiles.db");

    /// <summary>
    /// The EASE "readers who finished X also finished Y" weight table. Absent is the normal state:
    /// the channel then contributes nothing. Like the other reading-list artifacts it never holds a
    /// per-user row.
    /// </summary>
    public string EaseDbPath => Path.Combine(ConfigDir, "ease-table.db");

    /// <summary>
    /// How often each series lands on a reader's Recommended page, for the page-share penalty. Absent
    /// is the normal state until one is published: the penalty then does nothing.
    /// </summary>
    public string PageShareDbPath => Path.Combine(ConfigDir, "page-share.db");

    /// <summary>The same table built from the feel-vector engine's pages (tag <c>page-share-feel-latest</c>).</summary>
    public string PageShareFeelDbPath => Path.Combine(ConfigDir, "page-share-feel.db");

    /// <summary>The personal-shelf ranker and its page-share table (tag <c>ranker-v1-latest</c>).</summary>
    public string RankerDbPath => Path.Combine(ConfigDir, "ranker.db");

    /// <summary>
    /// The reader-cohort aggregates. Never <c>coread-graph.db</c>, which is the fetcher's working
    /// state and holds per-user reading data; this file has no user axis at all. Absent is the
    /// normal state: the hint does not render, the rail returns nothing and the taste page falls
    /// back to its popularity proxy.
    /// </summary>
    public string ReaderCohortsDbPath => Path.Combine(ConfigDir, "reader-cohorts.db");

    /// <summary>Root for embedding models; each model profile installs in its own subfolder.</summary>
    public string ModelsDir => Path.Combine(ConfigDir, "models");
    public string LogDir => Path.Combine(ConfigDir, "logs");
    public string CacheDir => Path.Combine(ConfigDir, "cache");
    /// <summary>The colour of every cover, so a restart does not decode them again. Regenerable.</summary>
    public string CoverAccentsPath => Path.Combine(CacheDir, "cover-accents.txt");
    public string DownloadCacheDir => Path.Combine(CacheDir, "downloads");
    /// <summary>Reader page thumbnails, one folder per ChapterFile. Regenerable; swept by HousekeepingJob.</summary>
    public string ReaderCacheDir => Path.Combine(CacheDir, "reader");

    /// <summary>
    /// Sample pages fetched for the source-comparison view, <c>{seriesId}/{sourceName}/000.jpg</c>.
    /// Throwaway: a job wipes its own series folder before refilling it, and HousekeepingJob drops
    /// anything left behind.
    /// </summary>
    public string SourcePreviewDir => Path.Combine(CacheDir, "sourcepreview");

    /// <summary>
    /// First chapters fetched for the Discover preview, <c>{mangaBakaId}/{token}/{sourceName}/000.jpg</c>.
    /// Throwaway, same as <see cref="SourcePreviewDir"/>.
    /// </summary>
    public string SeriesPreviewDir => Path.Combine(CacheDir, "seriespreview");

    /// <summary>
    /// Pages encoded for the page conversion wizard, keyed by file, archive size and write time, page
    /// and settings. Throwaway: HousekeepingJob drops anything written over a day ago.
    /// </summary>
    public string ConversionPreviewDir => Path.Combine(CacheDir, "conversion-preview");

    /// <summary>
    /// Volume covers for the series page's shelf, one folder per MangaDex title with its list and the
    /// pictures somebody looked at. Regenerable; HousekeepingJob keeps it under a size.
    /// </summary>
    public string VolumeCoverDir => Path.Combine(CacheDir, "volume-covers");

    /// <summary>
    /// A chapter's pages while they are hashed, one folder per chapter. Not the system temp folder, which is
    /// often memory in a container. HousekeepingJob drops what a killed run leaves.
    /// </summary>
    public string PageHashDir => Path.Combine(CacheDir, "page-hashes");
    public string MediaCoverDir => Path.Combine(ConfigDir, "MediaCover");
    public string BackupDir => Path.Combine(ConfigDir, "backups");

    /// <summary>
    /// ASP.NET data protection key ring — what signs session cookies and antiforgery tokens.
    /// <para>
    /// Kept here rather than at the framework default (<c>%LOCALAPPDATA%</c>, or a container path
    /// that does not survive recreation) so sessions live through restarts and upgrades. This is
    /// <b>credential material</b>: whoever holds these keys can mint a session cookie for any user,
    /// so it sits behind the same filesystem-permission boundary as <c>maki.db</c> and is
    /// deliberately excluded from backups.
    /// </para>
    /// </summary>
    public string DataProtectionKeysDir => Path.Combine(ConfigDir, "dataprotection-keys");

    /// <summary>Staging dir for a restore pending on next boot. Applied (and cleared) at startup
    /// before anything reads config.json or opens the DB. See <c>RestoreBootstrap</c>.</summary>
    public string RestorePendingDir => Path.Combine(ConfigDir, "restore-pending");
}

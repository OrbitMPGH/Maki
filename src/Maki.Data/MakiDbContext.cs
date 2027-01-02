using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Maki.Data;

/// <summary>
/// Derives from <see cref="IdentityUserContext{TUser,TKey}"/> rather than the role-aware
/// <c>IdentityDbContext</c>: permissions are flag bits on <see cref="MakiUser.Permissions"/>, so
/// the Roles/UserRoles/RoleClaims tables would only ever be empty. This still gives the users,
/// claims, logins (the OIDC subject link) and tokens (TOTP recovery codes) tables, and
/// <c>AddEntityFrameworkStores</c> resolves the user-only store against it.
/// </summary>
public class MakiDbContext(DbContextOptions<MakiDbContext> options, DataScope? scope = null)
    : IdentityUserContext<MakiUser, int>(options)
{
    /// <summary>
    /// Drives the global query filters. Null means nothing registered one — design-time tooling and
    /// tests, which construct the context directly and get an unrestricted scope.
    /// </summary>
    private readonly DataScope _scope = scope ?? new DataScope();

    /// <summary>
    /// The scope this context is filtering by. Exposed so a background job can widen its own scope
    /// after resolving the context, and so tests can narrow one.
    /// </summary>
    public DataScope Scope => _scope;

    public DbSet<UserApiKey> UserApiKeys => Set<UserApiKey>();
    public DbSet<UserRootFolder> UserRootFolders => Set<UserRootFolder>();
    public DbSet<UserSetting> UserSettings => Set<UserSetting>();
    public DbSet<UserSeriesState> UserSeriesStates => Set<UserSeriesState>();
    public DbSet<RatingSnapshot> RatingSnapshots => Set<RatingSnapshot>();
    public DbSet<RecommendationFeedback> RecommendationFeedback => Set<RecommendationFeedback>();
    public DbSet<RecommendationFeedbackEvent> RecommendationFeedbackEvents => Set<RecommendationFeedbackEvent>();
    public DbSet<ShortlistEntry> ShortlistEntries => Set<ShortlistEntry>();
    public DbSet<WeeklyIssue> WeeklyIssues => Set<WeeklyIssue>();
    public DbSet<WeeklyPick> WeeklyPicks => Set<WeeklyPick>();
    public DbSet<DiscoverySighting> DiscoverySightings => Set<DiscoverySighting>();
    public DbSet<RecommendationSignalOverride> RecommendationSignalOverrides => Set<RecommendationSignalOverride>();
    public DbSet<RecommendationProfileState> RecommendationProfileStates => Set<RecommendationProfileState>();
    public DbSet<RecommendationMutationReceipt> RecommendationMutationReceipts => Set<RecommendationMutationReceipt>();
    public DbSet<AnimeSignal> AnimeSignals => Set<AnimeSignal>();
    public DbSet<MangaListSignal> MangaListSignals => Set<MangaListSignal>();
    public DbSet<AnimeResumeRailDismissal> AnimeResumeRailDismissals => Set<AnimeResumeRailDismissal>();
    public DbSet<AuthEvent> AuthEvents => Set<AuthEvent>();

    public DbSet<Series> Series => Set<Series>();
    public DbSet<Chapter> Chapters => Set<Chapter>();
    public DbSet<ChapterFile> ChapterFiles => Set<ChapterFile>();
    public DbSet<KoreaderDocument> KoreaderDocuments => Set<KoreaderDocument>();
    public DbSet<HealthCheckRecord> HealthChecks => Set<HealthCheckRecord>();
    public DbSet<HealthFile> HealthFiles => Set<HealthFile>();
    public DbSet<HealthFinding> HealthFindings => Set<HealthFinding>();
    public DbSet<HealthAnalysis> HealthAnalyses => Set<HealthAnalysis>();
    public DbSet<HealthFileVersion> HealthFileVersions => Set<HealthFileVersion>();
    public DbSet<HealthScan> HealthScans => Set<HealthScan>();
    public DbSet<HealthOperation> HealthOperations => Set<HealthOperation>();
    public DbSet<HealthHistory> HealthHistory => Set<HealthHistory>();
    public DbSet<SourceMapping> SourceMappings => Set<SourceMapping>();
    public DbSet<SourceNearMiss> SourceNearMisses => Set<SourceNearMiss>();
    public DbSet<SourceMappingRejection> SourceMappingRejections => Set<SourceMappingRejection>();
    public DbSet<SourceSearchState> SourceSearchStates => Set<SourceSearchState>();
    public DbSet<ChapterSourceLink> ChapterSourceLinks => Set<ChapterSourceLink>();
    public DbSet<ChapterFold> ChapterFolds => Set<ChapterFold>();
    public DbSet<SourceRelease> SourceReleases => Set<SourceRelease>();
    public DbSet<DownloadQueueItem> DownloadQueue => Set<DownloadQueueItem>();
    public DbSet<RootFolder> RootFolders => Set<RootFolder>();
    public DbSet<AppConfigEntry> AppConfig => Set<AppConfigEntry>();
    public DbSet<ConnectionTestResult> ConnectionTestResults => Set<ConnectionTestResult>();
    public DbSet<ScrobbleToken> ScrobbleTokens => Set<ScrobbleToken>();
    public DbSet<ScrobbleMapping> ScrobbleMappings => Set<ScrobbleMapping>();
    public DbSet<ScrobbleSyncState> ScrobbleSyncStates => Set<ScrobbleSyncState>();
    public DbSet<SeriesScrobbleState> SeriesScrobbleStates => Set<SeriesScrobbleState>();
    public DbSet<TrackerPush> TrackerPushes => Set<TrackerPush>();
    public DbSet<ScrobbleUnmatched> ScrobbleUnmatched => Set<ScrobbleUnmatched>();
    public DbSet<ScrobbleLogEntry> ScrobbleLog => Set<ScrobbleLogEntry>();
    public DbSet<StatsEvent> StatsEvents => Set<StatsEvent>();
    public DbSet<ReadingState> ReadingStates => Set<ReadingState>();
    public DbSet<ChapterProgress> ChapterProgress => Set<ChapterProgress>();
    public DbSet<PendingReadImport> PendingReadImports => Set<PendingReadImport>();
    public DbSet<ReaderBookmark> ReaderBookmarks => Set<ReaderBookmark>();
    public DbSet<ChapterNote> ChapterNotes => Set<ChapterNote>();
    public DbSet<ReadingSession> ReadingSessions => Set<ReadingSession>();
    public DbSet<ReadingProfile> ReadingProfiles => Set<ReadingProfile>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationTag> NotificationTags => Set<NotificationTag>();

    /// <summary>
    /// The per-user in-app notification inbox. Not to be confused with <see cref="Notifications"/>,
    /// which is the instance-wide list of outbound Discord/webhook connections.
    /// </summary>
    public DbSet<UserNotification> UserNotifications => Set<UserNotification>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();

    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<SeriesTag> SeriesTags => Set<SeriesTag>();
    public DbSet<AutoTagRule> AutoTagRules => Set<AutoTagRule>();
    public DbSet<RootFolderRule> RootFolderRules => Set<RootFolderRule>();
    public DbSet<SavedFilter> SavedFilters => Set<SavedFilter>();
    public DbSet<SeriesRequest> SeriesRequests => Set<SeriesRequest>();
    public DbSet<SeriesRequestPerson> SeriesRequestPeople => Set<SeriesRequestPerson>();
    public DbSet<UserAchievement> UserAchievements => Set<UserAchievement>();
    public DbSet<ReadingGoal> ReadingGoals => Set<ReadingGoal>();
    public DbSet<ImportListSkip> ImportListSkips => Set<ImportListSkip>();
    public DbSet<ImportIgnoredFolder> ImportIgnoredFolders => Set<ImportIgnoredFolder>();
    public DbSet<ImportBatchFolder> ImportBatchFolders => Set<ImportBatchFolder>();
    public DbSet<UpgradeProfile> UpgradeProfiles => Set<UpgradeProfile>();
    public DbSet<QualityFormat> QualityFormats => Set<QualityFormat>();
    public DbSet<UpgradeAttempt> UpgradeAttempts => Set<UpgradeAttempt>();
    public DbSet<SourceQualitySample> SourceQualitySamples => Set<SourceQualitySample>();
    public DbSet<SourceFailure> SourceFailures => Set<SourceFailure>();
    public DbSet<UpgradeHistory> UpgradeHistory => Set<UpgradeHistory>();
    public DbSet<PageConversionRule> PageConversionRules => Set<PageConversionRule>();
    public DbSet<PageConversionHistory> PageConversionHistory => Set<PageConversionHistory>();
    public DbSet<RecycleBinEntry> RecycleBin => Set<RecycleBinEntry>();
    public DbSet<ChapterCredits> ChapterCredits => Set<ChapterCredits>();
    public DbSet<WatermarkScan> WatermarkScans => Set<WatermarkScan>();
    public DbSet<CreditBankEntry> CreditBank => Set<CreditBankEntry>();
    public DbSet<CreditNotice> CreditNotices => Set<CreditNotice>();
    public DbSet<CreditNoticeRead> CreditNoticeReads => Set<CreditNoticeRead>();
    public DbSet<ChapterCreditNotice> ChapterCreditNotices => Set<ChapterCreditNotice>();
    public DbSet<TorrentProposal> TorrentProposals => Set<TorrentProposal>();
    public DbSet<SeriesMetadataChange> SeriesMetadataChanges => Set<SeriesMetadataChange>();

    public IQueryable<StatsEvent> VisibleStatsEvents() =>
        StatsEvents.Where(e => e.SeriesId == null
            ? !e.HiddenAfterRemoval
            : !Series.IgnoreQueryFilters().Any(s => s.Id == e.SeriesId && s.Incognito == IncognitoMode.Full));

    public IQueryable<ReadingSession> VisibleReadingSessions() =>
        ReadingSessions.Where(r => r.SeriesId == null
            ? !r.HiddenAfterRemoval
            : !Series.IgnoreQueryFilters().Any(s => s.Id == r.SeriesId && s.Incognito == IncognitoMode.Full));

    public override int SaveChanges()
    {
        int saved;
        List<(int UserId, int SeriesId)> reads;
        using (DetectOnce())
        {
            StampOwner();
            AddFirstRequestPeople();
            StampFileAndCompletion();
            reads = ReadsToPromote();
            saved = base.SaveChanges();
        }

        HashSet<int>? bumpedUsers = null;
        foreach (var (userId, seriesId) in reads)
        {
            if (Database.ExecuteSqlRaw(PromoteToReadingSql, userId, seriesId, DateTime.UtcNow) > 0)
            {
                (bumpedUsers ??= []).Add(userId);
            }
        }

        if (bumpedUsers is not null)
        {
            foreach (var userId in bumpedUsers)
            {
                Database.ExecuteSqlRaw(BumpSignalRevisionSql, userId);
            }
        }

        return saved;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        int saved;
        List<(int UserId, int SeriesId)> reads;
        using (DetectOnce())
        {
            StampOwner();
            AddFirstRequestPeople();
            StampFileAndCompletion();
            reads = ReadsToPromote();
            saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
        }

        HashSet<int>? bumpedUsers = null;
        foreach (var (userId, seriesId) in reads)
        {
            if (await Database.ExecuteSqlRawAsync(PromoteToReadingSql, [userId, seriesId, DateTime.UtcNow], ct) > 0)
            {
                (bumpedUsers ??= []).Add(userId);
            }
        }

        if (bumpedUsers is not null)
        {
            foreach (var userId in bumpedUsers)
            {
                await Database.ExecuteSqlRawAsync(BumpSignalRevisionSql, [userId], ct);
            }
        }

        return saved;
    }

    /// <summary>
    /// Compares every tracked row with what was loaded, once for the whole save. EF otherwise does it again
    /// for each <c>ChangeTracker.Entries</c> call and once more in the save itself, and with a series'
    /// chapters tracked those repeats were half the work of a refresh. Until the scope ends a change made on
    /// an entity goes unseen, so the stamps below set their values through the entry.
    /// </summary>
    private DetectScope DetectOnce()
    {
        var auto = ChangeTracker.AutoDetectChangesEnabled;
        if (auto)
        {
            ChangeTracker.DetectChanges();
            ChangeTracker.AutoDetectChangesEnabled = false;
        }

        return new DetectScope(ChangeTracker, auto);
    }

    private readonly struct DetectScope(ChangeTracker tracker, bool auto) : IDisposable
    {
        public void Dispose() => tracker.AutoDetectChangesEnabled = auto;
    }

    /// <summary>
    /// Moves a series to <see cref="ReadingStatus.Reading"/> for its reader, creating the state row when
    /// there is none. An upsert after the save rather than a tracked entity before it: two first reads
    /// racing on a missing row would otherwise fail the unique index and take the progress write down
    /// with them. A Completed series being read again stays Completed.
    /// </summary>
    private const string PromoteToReadingSql = """
        INSERT INTO "UserSeriesStates" ("UserId", "SeriesId", "Status", "StatusChangedAt", "StatusAuto", "UpdatedAt",
            "NotificationMode", "PendingRatingCheckpoint", "RatingCheckpointsSeen", "RatingPromptDismissals")
        VALUES ({0}, {1}, 1, {2}, 0, {2}, 0, 0, 0, 0)
        ON CONFLICT ("UserId", "SeriesId") DO UPDATE SET
            "Status" = 1, "StatusChangedAt" = excluded."StatusChangedAt", "StatusAuto" = 0,
            "UpdatedAt" = excluded."UpdatedAt"
        WHERE "Status" <> 1 AND ("Status" <> 4 OR "RereadStartedAt" IS NULL)
        """;

    /// <summary>
    /// Moves a series to <see cref="ReadingStatus.Completed"/> for its reader, the same upsert as the
    /// Reading promotion. Run after the save that recorded the read, so it lands after that promotion.
    /// Only from Plan to read or Reading: a watched tick or an import is not a read and does not undo
    /// a series the reader put on hold or dropped.
    /// </summary>
    public async Task PromoteToCompletedAsync(int userId, int seriesId, CancellationToken ct)
    {
        if (await Database.ExecuteSqlRawAsync(PromoteToCompletedSql, [userId, seriesId, DateTime.UtcNow], ct) > 0)
        {
            await Database.ExecuteSqlRawAsync(BumpSignalRevisionSql, [userId], ct);
        }
    }

    private const string BumpSignalRevisionSql = """
        INSERT INTO "RecommendationProfileStates" ("UserId", "FeedbackRevision", "SignalRevision")
        VALUES ({0}, 0, 1)
        ON CONFLICT ("UserId") DO UPDATE SET
            "SignalRevision" = "SignalRevision" + 1
        """;

    private bool _movingReads;

    /// <summary>
    /// While the returned scope lives, saved progress changes are not reads: a merge that moves rows
    /// onto another chapter rewrites their pages and completion, and that must not move a finished,
    /// on-hold or dropped series back to Reading.
    /// </summary>
    public IDisposable MovingReads()
    {
        _movingReads = true;
        return new ReadMoveScope(this);
    }

    private sealed class ReadMoveScope(MakiDbContext db) : IDisposable
    {
        public void Dispose() => db._movingReads = false;
    }

    private const string PromoteToCompletedSql = """
        INSERT INTO "UserSeriesStates" ("UserId", "SeriesId", "Status", "StatusChangedAt", "StatusAuto", "UpdatedAt",
            "NotificationMode", "PendingRatingCheckpoint", "RatingCheckpointsSeen", "RatingPromptDismissals")
        VALUES ({0}, {1}, 4, {2}, 0, {2}, 0, 0, 0, 0)
        ON CONFLICT ("UserId", "SeriesId") DO UPDATE SET
            "Status" = 4, "StatusChangedAt" = excluded."StatusChangedAt", "StatusAuto" = 0,
            "UpdatedAt" = excluded."UpdatedAt"
        WHERE "Status" IN (0, 1)
        """;

    /// <summary>
    /// The readers and series a pending <see cref="ChapterProgress"/> write counts as reading for: a new
    /// row that is completed or past its first page, a completion, a watched tick turned into a real
    /// read, or a page turn. Watched ticks and mark-unread are not reading. Here rather than at each of
    /// the read paths (reader, OPDS, Komga, KOReader, Kavita, Mihon), so a new one cannot forget it.
    /// </summary>
    private List<(int UserId, int SeriesId)> ReadsToPromote()
    {
        if (_movingReads)
        {
            return [];
        }

        var reads = new HashSet<(int, int)>();
        foreach (var entry in ChangeTracker.Entries<ChapterProgress>())
        {
            var row = entry.Entity;
            if (row.UserId == 0 || row.Watched)
            {
                continue;
            }

            var read = entry.State switch
            {
                EntityState.Added => row.Completed || row.PageIndex > 0,
                EntityState.Modified =>
                    (row.Completed && (!entry.Property(p => p.Completed).OriginalValue ||
                                       entry.Property(p => p.Watched).OriginalValue)) ||
                    (row.UnreadAt == null && row.PageIndex != entry.Property(p => p.PageIndex).OriginalValue),
                _ => false,
            };
            if (read)
            {
                reads.Add((row.UserId, row.SeriesId));
            }
        }

        return [.. reads];
    }

    /// <summary>
    /// Keeps <see cref="Chapter.FileRemovedAt"/> and <see cref="ChapterProgress.CompletedAt"/> in step
    /// with the fields they describe, here rather than at each of the dozen-odd places that link a
    /// file or complete a chapter. Bulk <c>ExecuteUpdate</c> bypasses this; none of those touch
    /// either field today.
    /// </summary>
    private void StampFileAndCompletion()
    {
        foreach (var entry in ChangeTracker.Entries<Chapter>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified &&
                entry.Entity.FileRemovedAt != null &&
                (entry.Entity.ChapterFileId != null || entry.Entity.ChapterFile != null))
            {
                entry.Property(c => c.FileRemovedAt).CurrentValue = null;
            }
        }

        foreach (var entry in ChangeTracker.Entries<ChapterProgress>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            var row = entry.Entity;
            if (!row.Completed)
            {
                if (row.CompletedAt != null)
                {
                    entry.Property(p => p.CompletedAt).CurrentValue = null;
                }
            }
            else if (row.CompletedAt == null)
            {
                entry.Property(p => p.CompletedAt).CurrentValue = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// Fills in <see cref="IUserOwned.UserId"/> on inserts that left it at 0, when a specific user is
    /// in scope. The backstop half of the ownership contract whose other half is the query filters —
    /// see <see cref="IUserOwned"/> for why an unowned row is the failure we want. Deliberately does
    /// not touch rows a job inserts (unrestricted scope, no user), nor existing rows: reassigning
    /// ownership on update would be a way to lose data, not to protect it.
    /// </summary>
    private void StampOwner()
    {
        if (_scope.Unrestricted || _scope.UserId == 0)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<IUserOwned>())
        {
            if (entry.State == EntityState.Added && entry.Entity.UserId == 0)
            {
                entry.Property(nameof(IUserOwned.UserId)).CurrentValue = _scope.UserId;
            }
        }
    }

    /// <summary>
    /// A request nobody is on is one nobody can see, so a new one always gets the row of the person who
    /// asked. Runs after <see cref="StampOwner"/>, which may be what fills that person in.
    /// </summary>
    private void AddFirstRequestPeople()
    {
        var bare = ChangeTracker.Entries<SeriesRequest>()
            .Where(e => e.State == EntityState.Added && e.Entity.People.All(p => p.UserId != e.Entity.UserId))
            .Select(e => e.Entity)
            .ToList();
        if (bare.Count == 0)
        {
            return;
        }

        foreach (var request in bare)
        {
            request.People.Add(new SeriesRequestPerson
            {
                UserId = request.UserId,
                Note = request.Note,
                Created = request.Created,
            });
        }

        ChangeTracker.DetectChanges();
    }

    /// <summary>
    /// SQLite has no date type: a DateTime is stored as a bare string with no offset marker, so
    /// every timestamp comes back with Kind=Unspecified however it was written. Anything that then
    /// reads it as a point in time (<c>new DateTimeOffset(...)</c>, <c>ToLocalTime</c>) assumes the
    /// container's local zone, which on a negative UTC offset put <c>QueuedAt</c> hours in the
    /// future and left torrent claiming with an empty time window forever. Every timestamp the app
    /// writes is UTC, so the kind is restored on read; Unspecified on write is taken as already UTC
    /// rather than converted, for the same reason.
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    /// <summary>
    /// Builds EF's model into the shared cache without opening the database. Startup calls it on another
    /// thread as early as it can: the migration check needs the model and then waits only for the rest.
    /// </summary>
    public static void BuildSharedModel()
    {
        using var db = ForModel();
        _ = db.Model;
    }

    /// <summary>
    /// EF keeps one set of services per set of options and compares them in order. AddDbContext puts the
    /// core options before the provider, so this does too, or the app would build a second model.
    /// </summary>
    internal static MakiDbContext ForModel() => new(
        new DbContextOptionsBuilder<MakiDbContext>().EnableSensitiveDataLogging(false).UseSqlite("Data Source=:memory:").Options);

    // Here rather than at the AddDbContext call so the design-time factory and every test that
    // builds its own SQLite options get the same connection pragmas and query cache as the app.
    // Non-SQLite providers or contexts with a custom InternalServiceProvider keep their own cache
    // because EF's default ModelCacheKey keys only on context type and design-time flag.
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(SqlitePragmaInterceptor.Instance);
        var core = optionsBuilder.Options.FindExtension<CoreOptionsExtension>();
        if (core?.InternalServiceProvider is null)
        {
            if (!HasReplacedModelCacheKeyFactory(core))
            {
                optionsBuilder.ReplaceService<IModelCacheKeyFactory, MakiModelCacheKeyFactory>();
            }

            if (HasSqliteProvider(optionsBuilder.Options))
            {
                optionsBuilder.ReplaceService<IConcurrencyDetector, ThreadConcurrencyDetector>();
                if (core?.MemoryCache is null)
                {
                    optionsBuilder.UseMemoryCache(EfQueryCache.Shared);
                }
            }
        }
    }

    private static bool HasReplacedModelCacheKeyFactory(CoreOptionsExtension? core)
    {
        if (core?.ReplacedServices is null)
        {
            return false;
        }

        foreach (var (serviceType, _) in core.ReplacedServices.Keys)
        {
            if (serviceType == typeof(IModelCacheKeyFactory))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSqliteProvider(IDbContextOptions options)
    {
        foreach (var extension in options.Extensions)
        {
            if (extension.Info.IsDatabaseProvider
                && extension.GetType().Name.Contains("Sqlite", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v.HasValue && v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Configures the Identity tables. Without this the AspNetUsers key, the normalized-name
        // unique indexes and the concurrency stamp are all missing, and sign-in fails at runtime
        // rather than at build time.
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<HealthFile>().HasIndex(x => new { x.RootFolderId, x.RelativePath }).IsUnique();
        modelBuilder.Entity<HealthFile>().HasIndex(x => x.ContentHash);
        // HealthWorker runs a correlated NOT EXISTS on this column every 15 seconds for as long as
        // automatic scanning is on, so without an index it is a full HealthFiles scan per candidate
        // ChapterFile, forever.
        modelBuilder.Entity<HealthFile>().HasIndex(x => x.ChapterFileId);
        modelBuilder.Entity<HealthFile>().HasIndex(x => x.SeriesId);
        // The workspace polls the default file order every few seconds. A partial index on the
        // filtered column is what lets SQLite read it already sorted; a (Removed, RelativePath)
        // index still sorts in a temp B-tree for WHERE NOT Removed ORDER BY RelativePath.
        modelBuilder.Entity<HealthFile>().HasIndex(x => x.RelativePath).HasFilter("NOT \"Removed\"");
        modelBuilder.Entity<HealthFileVersion>().HasIndex(x => x.FileId);
        modelBuilder.Entity<HealthFinding>().HasIndex(x => new { x.FileId, x.Version, x.Kind }).IsUnique();
        modelBuilder.Entity<HealthFinding>().HasIndex(x => x.State).HasFilter("\"State\" = 'open'");
        modelBuilder.Entity<HealthScan>().HasIndex(x => x.Status);
        modelBuilder.Entity<HealthOperation>().HasIndex(x => new { x.FileId, x.Status });
        modelBuilder.Entity<HealthHistory>().HasIndex(x => x.CreatedAt);

        modelBuilder.Entity<MakiUser>(e =>
        {
            // Stored as the underlying int so the column is a plain integer a migration can seed
            // and a human can read, rather than EF's default enum-to-string for flags.
            e.Property(u => u.Permissions).HasConversion<int>();
        });

        modelBuilder.Entity<UserApiKey>(e =>
        {
            // The lookup index. Authentication hashes the presented key and matches this column,
            // so it must be unique and it must be indexed — every OPDS page image goes through it.
            e.HasIndex(k => k.KeyHash).IsUnique();
            e.HasIndex(k => k.UserId);
            // One live OPDS key per user. A plain API key may have several, hence the Scope term. In the
            // model so a table rebuild keeps it and EnsureCreated builds it (Scope = 1 is Opds).
            e.HasIndex(k => new { k.UserId, k.Scope }, "IX_UserApiKeys_Opds_Live_UserId")
                .IsUnique()
                .HasFilter("RevokedAt IS NULL AND Scope = 1");
            e.HasOne<MakiUser>().WithMany().HasForeignKey(k => k.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserRootFolder>(e =>
        {
            e.HasKey(g => new { g.UserId, g.RootFolderId });
            e.HasOne<MakiUser>().WithMany().HasForeignKey(g => g.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<RootFolder>().WithMany().HasForeignKey(g => g.RootFolderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserSetting>(e =>
        {
            e.HasKey(s => new { s.UserId, s.Key });
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == _scope.UserId);
        });

        modelBuilder.Entity<UserSeriesState>(e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.Series).WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.Cascade);

            // SetNull, not Cascade: deleting a reading profile must un-pin the series that used it,
            // never delete the rating and per-series override that share the row.
            e.HasOne<ReadingProfile>().WithMany()
                .HasForeignKey(s => s.ReadingProfileId).OnDelete(DeleteBehavior.SetNull);
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == _scope.UserId);
        });

        modelBuilder.Entity<RatingSnapshot>(e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.CreatedAt });
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == _scope.UserId);
        });

        modelBuilder.Entity<RecommendationFeedback>(e =>
        {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.UserId, x.Provider, x.ProviderId }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<ShortlistEntry>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.MangaBakaId }).IsUnique();
            e.Property(x => x.Title).HasMaxLength(ShortlistEntry.TitleMaxLength);
            e.Property(x => x.Note).HasMaxLength(ShortlistEntry.NoteMaxLength);
            e.Property(x => x.SavedFromDetail).HasMaxLength(ShortlistEntry.SavedFromDetailMaxLength);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<WeeklyIssue>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.WeekStart }).IsUnique();
            e.Property(x => x.Focus).HasMaxLength(200);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Picks).WithOne().HasForeignKey(x => x.IssueId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<WeeklyPick>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.WorkId }).IsUnique();
            e.HasIndex(x => new { x.IssueId, x.Position }).IsUnique();
            e.Property(x => x.ReasonKey).HasMaxLength(32);
            e.Property(x => x.ReasonTerm).HasMaxLength(200);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<DiscoverySighting>(e =>
        {
            e.HasKey(x => new { x.UserId, x.MangaBakaId });
            e.HasIndex(x => x.LastSeenUtc);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<RecommendationFeedbackEvent>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.OccurredAtUtc, x.Id });
            e.HasIndex(x => new { x.UserId, x.ClientMutationId }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<RecommendationSignalOverride>(e =>
        {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.UserId, x.Provider, x.ProviderId }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<RecommendationProfileState>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<AnimeSignal>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Service, x.AnimeId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.MangaBakaId });
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<MangaListSignal>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Service, x.RemoteId }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<AnimeResumeRailDismissal>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.MangaBakaId }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });
        modelBuilder.Entity<RecommendationMutationReceipt>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.ClientMutationId }).IsUnique();
            e.HasIndex(x => x.ExpiresAtUtc);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });

        modelBuilder.Entity<UpgradeProfile>(e =>
        {
            e.Property(p => p.Name).UseCollation("NOCASE");
            e.HasIndex(p => p.Name).IsUnique();
            e.Property(p => p.Tiers).HasConversion(JsonListConverter<ProfileTier>.Instance, JsonListConverter<ProfileTier>.Comparer);
            e.Property(p => p.FormatScores).HasConversion(JsonListConverter<FormatScore>.Instance, JsonListConverter<FormatScore>.Comparer);
        });

        modelBuilder.Entity<QualityFormat>(e =>
        {
            e.Property(f => f.Name).UseCollation("NOCASE");
            e.HasIndex(f => f.Name).IsUnique();
            e.Property(f => f.Conditions).HasConversion(JsonListConverter<FormatCondition>.Instance, JsonListConverter<FormatCondition>.Comparer);
        });

        modelBuilder.Entity<ReadingProfile>(e =>
        {
            // NOCASE for the same reason Tag.Label is: the name is free text and the picker shows
            // it, so "Webtoon" and "webtoon" existing side by side is a bug, not a feature.
            e.Property(p => p.Name).UseCollation("NOCASE");
            e.HasIndex(p => new { p.UserId, p.Name }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(p => _scope.Unrestricted || p.UserId == _scope.UserId);
        });

        modelBuilder.Entity<UserAchievement>(e =>
        {
            // One row per tier, so the unique key carries it. This is also the idempotency guard the
            // evaluator leans on: it runs on every chapter completion and on every page load, and a
            // lost race between the two must be a rejected insert rather than a duplicate badge.
            e.HasIndex(a => new { a.UserId, a.Key, a.Tier }).IsUnique();
            e.HasIndex(a => new { a.UserId, a.UnlockedAt });
            e.HasOne<MakiUser>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(a => _scope.Unrestricted || a.UserId == _scope.UserId);
        });

        modelBuilder.Entity<UserNotification>(e =>
        {
            // The feed's only ordering, and what the retention sweep scans.
            e.HasIndex(n => new { n.UserId, n.CreatedAt });

            // The badge count runs on every page load, so it gets its own index rather than filtering
            // the one above.
            e.HasIndex(n => new { n.UserId, n.ReadAt });

            e.Property(n => n.RepeatCount).HasDefaultValue(1);

            e.HasOne<MakiUser>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(n => _scope.Unrestricted || n.UserId == _scope.UserId);
        });

        modelBuilder.Entity<PushSubscription>(e =>
        {
            e.HasIndex(p => p.Endpoint).IsUnique();
            e.HasIndex(p => p.UserId);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(p => _scope.Unrestricted || p.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ReadingGoal>(e =>
        {
            // At most one goal per period and metric. "5 chapters a day" and "10 chapters a day" are
            // not two goals, they are one goal edited, and letting both exist makes "am I on track"
            // unanswerable.
            e.HasIndex(g => new { g.UserId, g.Period, g.Metric }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(g => g.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(g => _scope.Unrestricted || g.UserId == _scope.UserId);
        });

        modelBuilder.Entity<AuthEvent>(e =>
        {
            // No FK to MakiUser: a failed login for a username that does not exist has no user to
            // point at, and the row must outlive a deleted account (UserName is denormalized for
            // exactly that).
        });

        modelBuilder.Entity<AutoTagRule>(e =>
        {
            e.HasOne(r => r.Tag).WithMany().HasForeignKey(r => r.TagId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RootFolderRule>(e =>
        {
            e.HasOne(r => r.RootFolder).WithMany().HasForeignKey(r => r.RootFolderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Series>(e =>
        {
            e.HasIndex(s => s.SortTitle);
            e.HasIndex(s => s.MangaBakaId);
            e.HasIndex(s => s.NextCheckAt);
            e.HasIndex(s => s.ArchivedAt);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.ArchivedByUserId).OnDelete(DeleteBehavior.SetNull);
            e.Property(s => s.Genres).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.Tags).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.PreferredGroups).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.BlockedGroups).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.AltTitles).HasConversion(LocalizedTitleListConverter.Instance, LocalizedTitleListComparer.Instance);
            e.HasMany(s => s.Chapters).WithOne(c => c.Series!).HasForeignKey(c => c.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(s => s.SourceMappings).WithOne(m => m.Series!).HasForeignKey(m => m.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.RootFolder).WithMany().HasForeignKey(s => s.RootFolderId).OnDelete(DeleteBehavior.Restrict);
            // SetNull is only the safety net: the API refuses to delete a profile any series still uses.
            e.HasOne(s => s.UpgradeProfile).WithMany().HasForeignKey(s => s.UpgradeProfileId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(s => s.UserTags).WithMany(t => t.Series).UsingEntity<SeriesTag>(
                r => r.HasOne<Tag>().WithMany().HasForeignKey(j => j.TagId),
                l => l.HasOne<Series>().WithMany().HasForeignKey(j => j.SeriesId),
                j =>
                {
                    j.ToTable("SeriesTags");
                    j.HasQueryFilter(t => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == t.SeriesId));
                });

            // Library access, enforced once here instead of at each of the dozens of places that
            // query series. A correlated EXISTS rather than an `IN` over a captured id set: the
            // grants are read fresh on every query (a revoked folder applies immediately) and the
            // SQL carries only scalar parameters, which keeps one plan in SQLite's cache instead of
            // one per distinct grant list. The two bypass flags are evaluated left-to-right, so an
            // unrestricted query or one for an all-folders account never runs the subquery. Admin does
            // not bypass: only the AllRootFolders flag does.
            e.HasQueryFilter(s =>
                _scope.Unrestricted ||
                _scope.AllRootFolders ||
                UserRootFolders.Any(g => g.UserId == _scope.UserId && g.RootFolderId == s.RootFolderId));
        });

        modelBuilder.Entity<Tag>(e =>
        {
            // NOCASE so "Action" and "action" can't both exist — tag input is free text and the
            // unique index is what stops the library growing two spellings of the same label.
            e.Property(t => t.Label).UseCollation("NOCASE");
            e.HasIndex(t => t.Label).IsUnique();
        });

        modelBuilder.Entity<NotificationTag>(e =>
        {
            e.ToTable("NotificationTags");
            e.HasKey(j => new { j.NotificationId, j.TagId });
            e.HasOne<Notification>().WithMany(n => n.Tags).HasForeignKey(j => j.NotificationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Tag>().WithMany().HasForeignKey(j => j.TagId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SavedFilter>(e =>
        {
            e.HasIndex(f => new { f.UserId, f.SortOrder });
            e.Property(f => f.Scope).HasDefaultValue(SavedFilter.LibraryScope);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(f => f.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(f => _scope.Unrestricted || f.UserId == _scope.UserId);
        });

        modelBuilder.Entity<SeriesRequest>(e =>
        {
            // The Requests page reads pending-first, newest-first, and the requester's own list reads
            // by owner — one index each rather than one composite, since the admin view deliberately
            // ignores the owner.
            e.HasIndex(r => new { r.Status, r.Created });
            e.HasIndex(r => new { r.UserId, r.Created });
            // IX_SeriesRequests_Pending_Identity (a unique partial index over COALESCE expressions) exists
            // only in the SeriesRequestPendingUnique migration; EF cannot model it. Any migration that makes
            // SQLite rebuild this table must re-create it.

            // REAL, for the same reason Chapter.Number is: a decimal lands in SQLite as TEXT, and
            // these two are compared against chapter numbers. Keeping both sides in one
            // representation is what stops "chapter 10" sorting between 1 and 2.
            e.Property(r => r.ChapterStart).HasConversion<double?>();
            e.Property(r => r.ChapterEnd).HasConversion<double?>();
            e.Property(r => r.OriginalChapterStart).HasConversion<double?>();
            e.Property(r => r.OriginalChapterEnd).HasConversion<double?>();

            e.HasOne<MakiUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);

            // Deleting the admin who resolved a request must not take the request with them, and
            // deleting the series must not either — see the entity's remarks.
            e.HasOne<MakiUser>().WithMany().HasForeignKey(r => r.ResolvedByUserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(r => r.EditedByUserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(r => r.Series).WithMany().HasForeignKey(r => r.SeriesId).OnDelete(DeleteBehavior.SetNull);

            e.HasQueryFilter(r => _scope.Unrestricted || r.People.Any(p => p.UserId == _scope.UserId));
        });

        modelBuilder.Entity<SeriesRequestPerson>(e =>
        {
            e.ToTable("SeriesRequestPeople");
            e.HasKey(p => new { p.RequestId, p.UserId });
            e.HasIndex(p => p.UserId);
            e.HasOne<SeriesRequest>().WithMany(r => r.People).HasForeignKey(p => p.RequestId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(p => _scope.Unrestricted || p.UserId == _scope.UserId);
        });

        // The filters below read "the series this row hangs off is visible to the caller", written as
        // an EXISTS over Series rather than by repeating the root-folder join, so they inherit the
        // series filter above and the two can never drift apart.
        //
        // An all-folders scope skips the EXISTS the same way the series filter skips its own: every
        // series is visible then, and each row below has an enforced, cascading foreign key to its
        // series, so the subquery could only ever answer yes, one primary-key probe per row read.
        // SourceQualitySample, SourceFailure and SourceRelease reach Series only through their mapping, so they keep
        // the plain form.
        //
        // Every entity on the required end of a relationship to Series needs one, and not for
        // tidiness: without it EF warns at model build that the required navigation may be filtered
        // out, and, far worse, the child table is left unfiltered. A chapter, its file, its source
        // mappings and its queue rows would all be readable by id for a series the caller was never
        // granted, which is the whole access model bypassed one join short of the door.
        modelBuilder.Entity<Chapter>(e =>
        {
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));

            // SQLite can't ORDER BY decimal (stored as TEXT); store as REAL instead.
            // Chapter numbers have at most 3 decimal places, well within double precision.
            e.Property(c => c.Number).HasConversion<double?>();
            e.HasIndex(c => new { c.SeriesId, c.Number, c.Volume, c.Language });
            // Covers the library list's per-series tallies, which read only these columns.
            e.HasIndex(c => new { c.SeriesId, c.ChapterFileId, c.Wanted, c.FileRemovedAt });
            e.HasOne(c => c.ChapterFile).WithMany().HasForeignKey(c => c.ChapterFileId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ChapterFile>(e =>
        {
            e.HasQueryFilter(f => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == f.SeriesId));

            // Also serves every plain SeriesId lookup, and the library list's GROUP BY SeriesId, SourceName.
            e.HasIndex(f => new { f.SeriesId, f.SourceName });

            // Covers the library list's newest file per series (GROUP BY SeriesId, MAX(DateAdded)),
            // which otherwise reads every row of the table for its date.
            e.HasIndex(f => new { f.SeriesId, f.DateAdded });

            // Home's "recently added" rail is an ORDER BY DateAdded DESC LIMIT n; without this it
            // is a full scan plus a sort of every file in the library on every landing-page load.
            e.HasIndex(f => f.DateAdded);

            // Cheap lookup for the measurement backfill: only the unmeasured rows are ever queried
            // through this index, so indexing the rest of the table would be pure overhead.
            e.HasIndex(f => f.MeasuredAtUtc).HasFilter("MeasuredAtUtc IS NULL");

            // Same idea for page conversion's pass over the library.
            e.HasIndex(f => f.ConversionCheckedAtUtc).HasFilter("ConversionCheckedAtUtc IS NULL");
            e.HasIndex(f => f.ConversionQueuedAtUtc).HasFilter("ConversionQueuedAtUtc IS NOT NULL");

            e.HasOne<Series>().WithMany().HasForeignKey(f => f.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<KoreaderDocument>(e =>
        {
            e.HasQueryFilter(d => _scope.Unrestricted || _scope.AllRootFolders || ChapterFiles.Any(f => f.Id == d.ChapterFileId));
            e.Property(d => d.Digest).HasMaxLength(32);
            e.Property(d => d.FileVersion).HasMaxLength(64);
            e.HasIndex(d => d.Digest);
            e.HasIndex(d => new { d.ChapterFileId, d.Kind, d.Digest }).IsUnique();
            e.HasOne<ChapterFile>().WithMany().HasForeignKey(d => d.ChapterFileId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SourceMapping>(e =>
        {
            e.HasQueryFilter(m => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == m.SeriesId));

            e.HasIndex(m => new { m.SeriesId, m.SourceName }).IsUnique();
        });

        modelBuilder.Entity<SourceNearMiss>(e =>
        {
            e.HasQueryFilter(m => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == m.SeriesId));
            e.HasOne<Series>().WithMany().HasForeignKey(m => m.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => new { m.SeriesId, m.SourceName, m.SourceSeriesId }).IsUnique();
        });

        modelBuilder.Entity<SourceMappingRejection>(e =>
        {
            e.HasQueryFilter(m => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == m.SeriesId));
            e.HasOne<Series>().WithMany().HasForeignKey(m => m.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => new { m.SeriesId, m.SourceName, m.SourceSeriesId }).IsUnique();
        });

        modelBuilder.Entity<SourceSearchState>(e =>
        {
            e.HasKey(s => new { s.SeriesId, s.SourceName });
            e.HasQueryFilter(m => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == m.SeriesId));
            e.HasOne<Series>().WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.SourceName, s.NextSearchAt });
        });

        modelBuilder.Entity<ChapterSourceLink>(e =>
        {
            e.HasKey(l => new { l.ChapterId, l.SourceMappingId });
            e.HasIndex(l => l.SourceMappingId);
            e.HasOne(l => l.Chapter).WithMany(c => c.SourceLinks)
                .HasForeignKey(l => l.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(l => l.SourceMapping).WithMany(m => m.ChapterLinks)
                .HasForeignKey(l => l.SourceMappingId).OnDelete(DeleteBehavior.Cascade);

            // A link is visible exactly when its chapter is, and the chapter filter carries the series
            // check. Correlating through Chapters keeps the lookup on the chapter primary key; an EXISTS
            // over Series with the chapter inside it scans every series per link row.
            e.HasQueryFilter(l =>
                _scope.Unrestricted ||
                _scope.AllRootFolders ||
                Chapters.Any(c => c.Id == l.ChapterId));
        });

        modelBuilder.Entity<SourceRelease>(e =>
        {
            e.Ignore(r => r.FileName);
            e.Ignore(r => r.Markers);
            e.HasQueryFilter(r => _scope.Unrestricted || Series.Any(s => s.SourceMappings.Any(m => m.Id == r.SourceMappingId)));
            e.HasIndex(r => new { r.SourceMappingId, r.Path }).IsUnique();
            // What the background pass still has to read.
            e.HasIndex(r => new { r.Contents, r.VolumeStart });
            e.HasOne(r => r.SourceMapping).WithMany().HasForeignKey(r => r.SourceMappingId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChapterFold>(e =>
        {
            // REAL like Chapter.Number, which it is compared against.
            e.Property(f => f.Floor).HasConversion<double>();
            e.Ignore(f => f.Parts);
            e.HasQueryFilter(f => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == f.SeriesId));
            e.HasIndex(f => new { f.SourceMappingId, f.Language, f.Floor }).IsUnique();
            e.HasIndex(f => f.SeriesId);
            e.HasOne<Series>().WithMany().HasForeignKey(f => f.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<SourceMapping>().WithMany().HasForeignKey(f => f.SourceMappingId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DownloadQueueItem>(e =>
        {
            e.HasQueryFilter(q => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == q.SeriesId));

            e.HasIndex(q => q.Status);

            // Covers ClaimNextAsync's filter and sort (Protocol, Status, Priority, SortOrder, QueuedAt) plus CompletedDownloadJob's Protocol filter, so neither scans the whole table.
            e.HasIndex(q => new { q.Protocol, q.Status, q.Priority, q.SortOrder, q.QueuedAt });

            // The active queue page, ORDER BY Priority, SortOrder, QueuedAt. SQLite only uses a partial
            // index when the query repeats its filter term, and EF renders that page's two != checks as
            // exactly this NOT IN, in this order.
            e.HasIndex(q => new { q.Priority, q.SortOrder, q.QueuedAt })
                .HasFilter($"\"Status\" NOT IN ({(int)QueueStatus.Completed}, {(int)QueueStatus.Cancelled})");
            // MAX(SortOrder) on every enqueue spans settled rows too, which the partial index omits.
            e.HasIndex(q => q.SortOrder);
            e.HasIndex(q => q.HealthOperationId);
            e.HasIndex(q => q.ClientRemovalPendingAt).HasFilter("\"ClientRemovalPendingAt\" IS NOT NULL");

            // One active row per chapter. SQLite allows any number of NULLs in a unique index, so
            // settled rows never collide.
            e.Property(q => q.ActiveChapterId).HasComputedColumnSql(
                $"CASE WHEN \"Status\" IN ({(int)QueueStatus.Completed}, {(int)QueueStatus.Failed}, {(int)QueueStatus.Cancelled}) THEN NULL ELSE \"ChapterId\" END",
                stored: false);
            e.HasIndex(q => q.ActiveChapterId).IsUnique();

            e.HasOne(q => q.Series).WithMany().HasForeignKey(q => q.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(q => q.Chapter).WithMany().HasForeignKey(q => q.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(q => q.SourceMapping).WithMany().HasForeignKey(q => q.SourceMappingId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<SourceQualitySample>(e =>
        {
            e.HasQueryFilter(s => _scope.Unrestricted || Series.Any(x => x.Id == s.SeriesId));
            e.HasOne(s => s.SourceMapping).WithMany().HasForeignKey(s => s.SourceMappingId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.SourceMappingId, s.ChapterId }).IsUnique();
            e.HasIndex(s => s.SeriesId);
        });

        modelBuilder.Entity<SourceFailure>(e =>
        {
            e.HasQueryFilter(f => _scope.Unrestricted || Series.Any(x => x.Id == f.SeriesId));
            e.HasOne(f => f.SourceMapping).WithMany().HasForeignKey(f => f.SourceMappingId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(f => new { f.SourceMappingId, f.OccurredAtUtc });
            e.HasIndex(f => f.OccurredAtUtc);
        });

        modelBuilder.Entity<UpgradeAttempt>(e =>
        {
            e.HasQueryFilter(a => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == a.SeriesId));
            e.HasIndex(a => new { a.ChapterId, a.SourceMappingId, a.SourceChapterId, a.ProfileId, a.ProfileVersion }).IsUnique();
            e.HasIndex(a => a.SeriesId);
            e.HasOne<Chapter>().WithMany().HasForeignKey(a => a.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany().HasForeignKey(a => a.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<SourceMapping>().WithMany().HasForeignKey(a => a.SourceMappingId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UpgradeHistory>(e =>
        {
            e.HasQueryFilter(h => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == h.SeriesId));
            e.HasIndex(h => new { h.SeriesId, h.CreatedAtUtc });
            e.HasIndex(h => h.ChapterFileId);
            e.HasIndex(h => h.GroupId);
            e.HasOne<Series>().WithMany().HasForeignKey(h => h.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Chapter>().WithMany().HasForeignKey(h => h.ChapterId).OnDelete(DeleteBehavior.Cascade);
            // No FK to ChapterFile: a torrent replacement removes the superseded file's row and its
            // history has to outlive it so the group can be reverted.
        });

        modelBuilder.Entity<PageConversionHistory>(e =>
        {
            e.HasQueryFilter(h => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == h.SeriesId));
            e.HasIndex(h => new { h.SeriesId, h.UndoneAtUtc });
            e.HasOne<Series>().WithMany().HasForeignKey(h => h.SeriesId).OnDelete(DeleteBehavior.Cascade);
            // No FK to ChapterFile or Chapter: the original in the trash outlives both, and the purge
            // still has to find it by this row.
        });

        modelBuilder.Entity<SeriesMetadataChange>(e =>
        {
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));
            e.HasIndex(c => new { c.SeriesId, c.ChangedAtUtc });
            e.HasOne<Series>().WithMany().HasForeignKey(c => c.SeriesId).OnDelete(DeleteBehavior.Cascade);
            // The history outlives the account that made an edit; it then reads as an unknown user.
            e.HasOne<MakiUser>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ChapterCredits>(e =>
        {
            e.HasKey(c => c.ChapterId);
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));
            e.HasIndex(c => c.SeriesId);
            e.Property(c => c.EdgeKey).HasMaxLength(32);
            e.Property(c => c.ReferencesKey).HasMaxLength(32);
            e.HasOne<Chapter>().WithOne().HasForeignKey<ChapterCredits>(c => c.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany().HasForeignKey(c => c.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WatermarkScan>(e =>
        {
            e.HasKey(w => w.ChapterFileId);
            e.HasQueryFilter(w => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == w.SeriesId));
            e.HasIndex(w => w.SeriesId);
            e.HasOne<ChapterFile>().WithOne().HasForeignKey<WatermarkScan>(w => w.ChapterFileId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany().HasForeignKey(w => w.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CreditBankEntry>(e =>
        {
            e.ToTable("CreditBank");
            // The search reads it whole with filters off; never served to a reader as rows.
            e.HasQueryFilter(b => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == b.SeriesId));
            e.HasOne<Series>().WithMany().HasForeignKey(b => b.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Chapter>().WithMany().HasForeignKey(b => b.SourceChapterId).OnDelete(DeleteBehavior.SetNull);
        });

        // Notices and their reads belong to no series: one is shared by every chapter that carries it.
        modelBuilder.Entity<CreditNotice>(e =>
        {
            e.Property(n => n.GroupName).HasMaxLength(CreditNotice.MaxNameLength);
            e.Property(n => n.SuggestedName).HasMaxLength(CreditNotice.MaxNameLength);
            e.Property(n => n.Invite).HasMaxLength(32);
        });

        modelBuilder.Entity<CreditNoticeRead>(e =>
        {
            e.HasIndex(r => new { r.Crc, r.Length, r.Share, r.Bottom }).IsUnique();
            e.HasIndex(r => r.NoticeId);
            e.HasOne<CreditNotice>().WithMany().HasForeignKey(r => r.NoticeId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChapterCreditNotice>(e =>
        {
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));
            e.HasIndex(c => c.ChapterId);
            e.HasIndex(c => c.NoticeId);
            e.HasOne<Chapter>().WithMany().HasForeignKey(c => c.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany().HasForeignKey(c => c.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<CreditNotice>().WithMany().HasForeignKey(c => c.NoticeId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RecycleBinEntry>(e =>
        {
            e.ToTable("RecycleBin");
            // By root folder rather than series: the series is often the thing that was deleted.
            e.HasQueryFilter(r =>
                _scope.Unrestricted ||
                _scope.AllRootFolders ||
                UserRootFolders.Any(g => g.UserId == _scope.UserId && g.RootFolderId == r.RootFolderId));
            e.HasIndex(r => r.DeletedAtUtc);
            e.HasIndex(r => r.SeriesId);
        });

        modelBuilder.Entity<TorrentProposal>(e =>
        {
            e.HasQueryFilter(p => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == p.SeriesId));
            e.HasIndex(p => new { p.SeriesId, p.Status });
            e.HasIndex(p => new { p.SeriesId, p.ReleaseGuid }).IsUnique();
            e.HasOne<Series>().WithMany().HasForeignKey(p => p.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AppConfigEntry>(e =>
        {
            e.HasKey(c => c.Key);
        });

        modelBuilder.Entity<ConnectionTestResult>(e =>
        {
            e.HasKey(c => c.Key);
        });

        modelBuilder.Entity<ScrobbleToken>(e =>
        {
            // One remote account per user per service. The client id/secret the token was minted
            // against stays in AppConfig — an app registration is per-instance, its tokens are not.
            e.HasKey(t => new { t.UserId, t.Service });
            e.HasOne<MakiUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(t => _scope.Unrestricted || t.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ScrobbleMapping>(e =>
        {
            e.HasIndex(m => new { m.UserId, m.KavitaSeriesId, m.Service }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(m => _scope.Unrestricted || m.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ScrobbleSyncState>(e =>
        {
            e.HasIndex(s => new { s.UserId, s.KavitaSeriesId, s.Service }).IsUnique();
            e.HasIndex(s => s.SyncedAt);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ImportListSkip>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Service, x.RemoteId }).IsUnique();
            e.HasIndex(x => x.MangaBakaId);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ImportIgnoredFolder>(e =>
        {
            e.HasIndex(x => new { x.RootFolderId, x.FolderName }).IsUnique();
            e.HasOne<RootFolder>().WithMany().HasForeignKey(x => x.RootFolderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ImportBatchFolder>(e =>
        {
            e.HasIndex(x => x.BatchId);
            e.HasIndex(x => x.CreatedAt);
            e.HasOne<RootFolder>().WithMany().HasForeignKey(x => x.RootFolderId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ScrobbleUnmatched>(e =>
        {
            e.HasIndex(u => new { u.UserId, u.KavitaSeriesId, u.Service }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(u => u.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(u => _scope.Unrestricted || u.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ScrobbleLogEntry>(e =>
        {
            e.HasIndex(l => new { l.UserId, l.Timestamp });
            e.HasOne<MakiUser>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(l => _scope.Unrestricted || l.UserId == _scope.UserId);
        });

        modelBuilder.Entity<StatsEvent>(e =>
        {
            e.HasIndex(s => new { s.Type, s.Timestamp });
            e.HasIndex(s => s.SeriesId);
            e.HasIndex(s => new { s.UserId, s.Timestamp });

            // Adoption looks orphans up by key on every series add, and the aggregation groups by
            // it, so it is read far more than the severable FK above.
            e.HasIndex(s => s.SeriesKey);

            e.HasOne(s => s.Series).WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.SetNull);

            // Cascade, not SetNull: a deleted account's reads are personal history, and nulling them
            // would silently promote them to library-wide events every remaining user can see.
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);

            // The one user-owned table whose filter is not plain equality. A null UserId is a
            // *library* event — a series added, a chapter downloaded — with no reader behind it, so
            // it stays visible to everyone. See StatsEvent.UserId for why forcing it non-null would
            // hand the whole back catalogue to whoever happened to be user 1.
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == null || s.UserId == _scope.UserId);
        });

        modelBuilder.Entity<SeriesScrobbleState>(e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.Service }).IsUnique();
            e.HasOne<Series>().WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == _scope.UserId);
        });

        modelBuilder.Entity<TrackerPush>(e =>
        {
            e.HasIndex(p => new { p.UserId, p.Service, p.RemoteId }).IsUnique();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(p => _scope.Unrestricted || p.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ReadingState>(e =>
        {
            // No HasFilter here: SQLite treats NULLs as distinct in a unique index, so this
            // already permits any number of native (Kavita-less) rows.
            e.HasIndex(r => new { r.UserId, r.KavitaSeriesId }).IsUnique();

            // Two indexes over the same column, so both MUST use the named HasIndex overload:
            // the unnamed one keys indexes by property set, meaning a second call reconfigures
            // the first instead of adding one (and the migration then drops the plain index
            // without recreating it).

            // SQLite does not auto-index FK columns, and every reader write plus the read-count
            // projections in SeriesController look rows up by SeriesId. The partial index below
            // cannot serve those — SQLite only uses a partial index when the query's WHERE
            // provably implies the index's.
            e.HasIndex(r => new { r.UserId, r.SeriesId }, "IX_ReadingStates_UserSeries");

            // "At most one native row per series." Deliberately NOT a plain unique index on
            // SeriesId: two Kavita series can resolve to one local series (the library index is
            // built from both title and folder name), so duplicates are legal and every reader
            // orders by MaxChapter to pick one — see ReadingProgressService.PickAsync for why
            // that key and not UpdatedAt. A plain unique index would fail Migrate() at startup
            // on real databases.
            e.HasIndex(r => new { r.UserId, r.SeriesId }, "IX_ReadingStates_NativeSeries").IsUnique()
                .HasFilter("\"SeriesId\" IS NOT NULL AND \"KavitaSeriesId\" IS NULL");

            // Tombstones — both keys null, the shape a hard delete leaves behind.
            // SeriesIdentityService looks these up on *every* series create, and a folder import
            // creates thousands in a row; without this the probe is a full table scan each time,
            // because neither index above can serve "SeriesId IS NULL". The filter is written to
            // match that predicate exactly: SQLite only uses a partial index when the query's WHERE
            // provably implies the index's, so any drift here silently returns it to a scan.
            //
            // KavitaSeriesId leads, and the order is load-bearing rather than a preference: every
            // indexed row holds NULL in both columns, so neither orders anything, but EF suppresses
            // its own convention index for a foreign key as soon as some other index *starts* with
            // that column. Leading with SeriesId therefore silently deletes IX_ReadingStates_SeriesId
            // and hands its job to an index that is filtered and so cannot serve a plain
            // "SeriesId = ?" lookup at all — the per-series reader writes described above.
            e.HasIndex(r => new { r.KavitaSeriesId, r.SeriesId }, "IX_ReadingStates_Tombstones")
                .HasFilter("\"SeriesId\" IS NULL AND \"KavitaSeriesId\" IS NULL");

            e.HasOne<Series>().WithMany().HasForeignKey(r => r.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(r => _scope.Unrestricted || r.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ChapterProgress>(e =>
        {
            e.HasIndex(p => new { p.UserId, p.ChapterId }).IsUnique();
            e.HasIndex(p => new { p.UserId, p.SeriesId });

            // Both Home reading rails and OPDS's on-deck feed walk this newest-first for one user;
            // without UserId leading, a second reader's rows dilute every bounded scan.
            e.HasIndex(p => new { p.UserId, p.UpdatedAt });

            e.HasOne<Series>().WithMany().HasForeignKey(p => p.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Chapter>().WithMany().HasForeignKey(p => p.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(p => _scope.Unrestricted || p.UserId == _scope.UserId);
        });

        modelBuilder.Entity<PendingReadImport>(e =>
        {
            e.HasIndex(p => new { p.SeriesId, p.UserId }).IsUnique();
            e.HasOne<Series>().WithMany().HasForeignKey(p => p.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(p => _scope.Unrestricted || p.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ReaderBookmark>(e =>
        {
            e.HasIndex(b => new { b.UserId, b.ChapterId, b.PageIndex }).IsUnique();
            e.HasIndex(b => new { b.UserId, b.SeriesId });
            e.HasOne<Series>().WithMany().HasForeignKey(b => b.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Chapter>().WithMany().HasForeignKey(b => b.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(b => _scope.Unrestricted || b.UserId == _scope.UserId);
        });

        modelBuilder.Entity<ChapterNote>(e =>
        {
            e.HasIndex(n => n.ChapterId);
            e.HasIndex(n => n.SeriesId);
            e.HasIndex(n => n.AuthorId);
            e.HasIndex(n => n.ParentId);
            e.Property(n => n.Body).HasMaxLength(ChapterNote.MaxBodyLength);
            e.HasOne<Series>().WithMany().HasForeignKey(n => n.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Chapter>().WithMany().HasForeignKey(n => n.ChapterId).OnDelete(DeleteBehavior.Cascade);

            // Not Cascade: a tombstoned root keeps its author, so a cascade would delete it and the
            // self-reference would take everyone else's replies with it. Account deletion cleans up
            // first (ChapterNoteService.ForgetAuthorAsync).
            e.HasOne<MakiUser>().WithMany().HasForeignKey(n => n.AuthorId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<ChapterNote>().WithMany().HasForeignKey(n => n.ParentId).OnDelete(DeleteBehavior.Cascade);

            // Mine, or shared on a series I can see. Admins get no bypass: private means private.
            e.HasQueryFilter(n => _scope.Unrestricted ||
                ((_scope.AllRootFolders || Series.Any(s => s.Id == n.SeriesId)) &&
                 (n.AuthorId == _scope.UserId || n.Visibility == NoteVisibility.Shared)));
        });

        modelBuilder.Entity<ReadingSession>(e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.EndedAt });
            e.HasIndex(s => new { s.UserId, s.StartedAt });
            e.HasIndex(s => s.SeriesKey);
            e.HasOne<Series>().WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == _scope.UserId);
        });
    }
}

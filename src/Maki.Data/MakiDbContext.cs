using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Maki.Data;

/// <summary>
/// Derives from <see cref="IdentityUserContext{TUser,TKey}"/> (no Roles tables; permissions are flags on <see cref="MakiUser.Permissions"/>).
/// </summary>
public class MakiDbContext(DbContextOptions<MakiDbContext> options, DataScope? scope = null)
    : IdentityUserContext<MakiUser, int>(options)
{
    private readonly DataScope _scope = scope ?? new DataScope();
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
    public DbSet<ChapterSourceLink> ChapterSourceLinks => Set<ChapterSourceLink>();
    public DbSet<ChapterFold> ChapterFolds => Set<ChapterFold>();
    public DbSet<DownloadQueueItem> DownloadQueue => Set<DownloadQueueItem>();
    public DbSet<RootFolder> RootFolders => Set<RootFolder>();
    public DbSet<AppConfigEntry> AppConfig => Set<AppConfigEntry>();
    public DbSet<ConnectionTestResult> ConnectionTestResults => Set<ConnectionTestResult>();
    public DbSet<ScrobbleToken> ScrobbleTokens => Set<ScrobbleToken>();
    public DbSet<ScrobbleMapping> ScrobbleMappings => Set<ScrobbleMapping>();
    public DbSet<ScrobbleSyncState> ScrobbleSyncStates => Set<ScrobbleSyncState>();
    public DbSet<SeriesScrobbleState> SeriesScrobbleStates => Set<SeriesScrobbleState>();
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
    public DbSet<WatermarkStamp> WatermarkStamps => Set<WatermarkStamp>();
    public DbSet<WatermarkScan> WatermarkScans => Set<WatermarkScan>();
    public DbSet<WatermarkLearning> WatermarkLearnings => Set<WatermarkLearning>();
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
        StampOwner();
        StampFileAndCompletion();
        var reads = ReadsToPromote();
        var saved = base.SaveChanges();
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
        StampOwner();
        StampFileAndCompletion();
        var reads = ReadsToPromote();
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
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
    /// Moves a series to <see cref="ReadingStatus.Reading"/> for its reader, creating the state row when
    /// there is none. An upsert after the save rather than a tracked entity before it: two first reads
    /// racing on a missing row would otherwise fail the unique index and take the progress write down
    /// with them.
    /// </summary>
    private const string PromoteToReadingSql = """
        INSERT INTO "UserSeriesStates" ("UserId", "SeriesId", "Status", "StatusChangedAt", "StatusAuto", "UpdatedAt",
            "NotificationMode", "PendingRatingCheckpoint", "RatingCheckpointsSeen", "RatingPromptDismissals")
        VALUES ({0}, {1}, 1, {2}, 0, {2}, 0, 0, 0, 0)
        ON CONFLICT ("UserId", "SeriesId") DO UPDATE SET
            "Status" = 1, "StatusChangedAt" = excluded."StatusChangedAt", "StatusAuto" = 0,
            "UpdatedAt" = excluded."UpdatedAt"
        WHERE "Status" <> 1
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
                entry.Entity.FileRemovedAt = null;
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
                row.CompletedAt = null;
            }
            else if (row.CompletedAt == null)
            {
                row.CompletedAt = DateTime.UtcNow;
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
                entry.Entity.UserId = _scope.UserId;
            }
        }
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

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(SqlitePragmaInterceptor.Instance);
        var core = optionsBuilder.Options.FindExtension<CoreOptionsExtension>();
        if (core?.InternalServiceProvider is not null) return;
        if (core?.ReplacedServices?.Keys.Any(k => k.Item1 == typeof(IModelCacheKeyFactory)) != true)
            optionsBuilder.ReplaceService<IModelCacheKeyFactory, MakiModelCacheKeyFactory>();
        if (core?.MemoryCache is null && optionsBuilder.Options.Extensions.Any(e => e.Info.IsDatabaseProvider && e.GetType().Name.Contains("Sqlite", StringComparison.Ordinal)))
            optionsBuilder.UseMemoryCache(EfQueryCache.Shared);
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v.HasValue && v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    private void UserOwned<T>(ModelBuilder mb, Action<EntityTypeBuilder<T>>? cfg = null) where T : class, IUserOwned
    {
        var e = mb.Entity<T>();
        e.HasOne<MakiUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        cfg?.Invoke(e);
    }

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

        UserOwned<UserSetting>(modelBuilder, e => e.HasKey(s => new { s.UserId, s.Key }));

        UserOwned<UserSeriesState>(modelBuilder, e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId }).IsUnique();
            e.HasOne(s => s.Series).WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.Cascade);
            // SetNull: deleting a reading profile un-pins the series without losing its rating/override row.
            e.HasOne<ReadingProfile>().WithMany().HasForeignKey(s => s.ReadingProfileId).OnDelete(DeleteBehavior.SetNull);
        });

        UserOwned<RatingSnapshot>(modelBuilder, e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.CreatedAt });
            e.HasOne<Series>().WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        UserOwned<RecommendationFeedback>(modelBuilder, e =>
        {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.UserId, x.Provider, x.ProviderId }).IsUnique();
        });
        UserOwned<ShortlistEntry>(modelBuilder, e =>
        {
            e.HasIndex(x => new { x.UserId, x.MangaBakaId }).IsUnique();
            e.Property(x => x.Title).HasMaxLength(ShortlistEntry.TitleMaxLength);
            e.Property(x => x.Note).HasMaxLength(ShortlistEntry.NoteMaxLength);
            e.Property(x => x.SavedFromDetail).HasMaxLength(ShortlistEntry.SavedFromDetailMaxLength);
        });
        UserOwned<WeeklyIssue>(modelBuilder, e =>
        {
            e.HasIndex(x => new { x.UserId, x.WeekStart }).IsUnique();
            e.Property(x => x.Focus).HasMaxLength(200);
            e.HasMany(x => x.Picks).WithOne().HasForeignKey(x => x.IssueId).OnDelete(DeleteBehavior.Cascade);
        });
        UserOwned<WeeklyPick>(modelBuilder, e =>
        {
            e.HasIndex(x => new { x.UserId, x.WorkId }).IsUnique();
            e.HasIndex(x => new { x.IssueId, x.Position }).IsUnique();
            e.Property(x => x.ReasonKey).HasMaxLength(32);
            e.Property(x => x.ReasonTerm).HasMaxLength(200);
        });
        UserOwned<DiscoverySighting>(modelBuilder, e =>
        {
            e.HasKey(x => new { x.UserId, x.MangaBakaId });
            e.HasIndex(x => x.LastSeenUtc);
        });
        UserOwned<RecommendationFeedbackEvent>(modelBuilder, e =>
        {
            e.HasIndex(x => new { x.UserId, x.OccurredAtUtc, x.Id });
            e.HasIndex(x => new { x.UserId, x.ClientMutationId }).IsUnique();
        });
        UserOwned<RecommendationSignalOverride>(modelBuilder, e =>
        {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.UserId, x.Provider, x.ProviderId }).IsUnique();
        });
        UserOwned<RecommendationProfileState>(modelBuilder, e => e.HasKey(x => x.UserId));
        UserOwned<AnimeSignal>(modelBuilder, e =>
        {
            e.HasIndex(x => new { x.UserId, x.Service, x.AnimeId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.MangaBakaId });
        });
        UserOwned<AnimeResumeRailDismissal>(modelBuilder, e => e.HasIndex(x => new { x.UserId, x.MangaBakaId }).IsUnique());
        UserOwned<RecommendationMutationReceipt>(modelBuilder, e =>
        {
            e.HasIndex(x => new { x.UserId, x.ClientMutationId }).IsUnique();
            e.HasIndex(x => x.ExpiresAtUtc);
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

        UserOwned<ReadingProfile>(modelBuilder, e =>
        {
            e.Property(p => p.Name).UseCollation("NOCASE");
            e.HasIndex(p => new { p.UserId, p.Name }).IsUnique();
        });

        UserOwned<UserAchievement>(modelBuilder, e =>
        {
            e.HasIndex(a => new { a.UserId, a.Key, a.Tier }).IsUnique();
            e.HasIndex(a => new { a.UserId, a.UnlockedAt });
        });

        UserOwned<UserNotification>(modelBuilder, e =>
        {
            e.HasIndex(n => new { n.UserId, n.CreatedAt });
            e.HasIndex(n => new { n.UserId, n.ReadAt });
            e.Property(n => n.RepeatCount).HasDefaultValue(1);
        });

        UserOwned<PushSubscription>(modelBuilder, e =>
        {
            e.HasIndex(p => p.Endpoint).IsUnique();
            e.HasIndex(p => p.UserId);
        });

        UserOwned<ReadingGoal>(modelBuilder, e => e.HasIndex(g => new { g.UserId, g.Period, g.Metric }).IsUnique());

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

        UserOwned<SavedFilter>(modelBuilder, e =>
        {
            e.HasIndex(f => new { f.UserId, f.SortOrder });
            e.Property(f => f.Scope).HasDefaultValue(SavedFilter.LibraryScope);
        });

        UserOwned<SeriesRequest>(modelBuilder, e =>
        {
            e.HasIndex(r => new { r.Status, r.Created });
            e.HasIndex(r => new { r.UserId, r.Created });
            // IX_SeriesRequests_Pending_Identity is a partial expression index managed in migration SQL; keep on table rebuilds.
            e.Property(r => r.ChapterStart).HasConversion<double?>();
            e.Property(r => r.ChapterEnd).HasConversion<double?>();
            e.Property(r => r.OriginalChapterStart).HasConversion<double?>();
            e.Property(r => r.OriginalChapterEnd).HasConversion<double?>();
            e.HasOne<MakiUser>().WithMany().HasForeignKey(r => r.ResolvedByUserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<MakiUser>().WithMany().HasForeignKey(r => r.EditedByUserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(r => r.Series).WithMany().HasForeignKey(r => r.SeriesId).OnDelete(DeleteBehavior.SetNull);
        });

        // The filters below read "the series this row hangs off is visible to the caller", written as
        // an EXISTS over Series rather than by repeating the root-folder join, so they inherit the
        // series filter above and the two can never drift apart.
        //
        // An all-folders scope skips the EXISTS the same way the series filter skips its own: every
        // series is visible then, and each row below has an enforced, cascading foreign key to its
        // series, so the subquery could only ever answer yes, one primary-key probe per row read.
        // SourceQualitySample and SourceFailure reach Series only through their mapping, so they keep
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

        modelBuilder.Entity<WatermarkStamp>(e =>
        {
            e.HasQueryFilter(w => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == w.SeriesId));
            e.HasIndex(w => w.SeriesId);
            e.HasOne<Series>().WithMany().HasForeignKey(w => w.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WatermarkScan>(e =>
        {
            e.HasKey(w => w.ChapterFileId);
            e.HasQueryFilter(w => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == w.SeriesId));
            e.HasIndex(w => w.SeriesId);
            e.HasOne<ChapterFile>().WithOne().HasForeignKey<WatermarkScan>(w => w.ChapterFileId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany().HasForeignKey(w => w.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WatermarkLearning>(e =>
        {
            e.HasKey(w => w.SeriesId);
            e.HasQueryFilter(w => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == w.SeriesId));
            e.HasOne<Series>().WithOne().HasForeignKey<WatermarkLearning>(w => w.SeriesId).OnDelete(DeleteBehavior.Cascade);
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

        modelBuilder.Entity<AppConfigEntry>(e => e.HasKey(c => c.Key));
        modelBuilder.Entity<ConnectionTestResult>(e => e.HasKey(c => c.Key));

        UserOwned<ScrobbleToken>(modelBuilder, e => e.HasKey(t => new { t.UserId, t.Service }));
        UserOwned<ScrobbleMapping>(modelBuilder, e => e.HasIndex(m => new { m.UserId, m.KavitaSeriesId, m.Service }).IsUnique());
        UserOwned<ScrobbleSyncState>(modelBuilder, e =>
        {
            e.HasIndex(s => new { s.UserId, s.KavitaSeriesId, s.Service }).IsUnique();
            e.HasIndex(s => s.SyncedAt);
        });
        UserOwned<ImportListSkip>(modelBuilder, e =>
        {
            e.HasIndex(x => new { x.UserId, x.Service, x.RemoteId }).IsUnique();
            e.HasIndex(x => x.MangaBakaId);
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

        UserOwned<ScrobbleUnmatched>(modelBuilder, e => e.HasIndex(u => new { u.UserId, u.KavitaSeriesId, u.Service }).IsUnique());
        UserOwned<ScrobbleLogEntry>(modelBuilder, e => e.HasIndex(l => new { l.UserId, l.Timestamp }));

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

        UserOwned<SeriesScrobbleState>(modelBuilder, e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.Service }).IsUnique();
            e.HasOne<Series>().WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        UserOwned<ReadingState>(modelBuilder, e =>
        {
            e.HasIndex(r => new { r.UserId, r.KavitaSeriesId }).IsUnique();
            e.HasIndex(r => new { r.UserId, r.SeriesId }, "IX_ReadingStates_UserSeries");
            // At most one native (KavitaSeriesId IS NULL) row per user+series; Kavita duplicates remain legal.
            e.HasIndex(r => new { r.UserId, r.SeriesId }, "IX_ReadingStates_NativeSeries").IsUnique()
                .HasFilter("\"SeriesId\" IS NOT NULL AND \"KavitaSeriesId\" IS NULL");
            // Tombstones: KavitaSeriesId MUST lead so EF keeps the convention index on SeriesId.
            e.HasIndex(r => new { r.KavitaSeriesId, r.SeriesId }, "IX_ReadingStates_Tombstones")
                .HasFilter("\"SeriesId\" IS NULL AND \"KavitaSeriesId\" IS NULL");
            e.HasOne<Series>().WithMany().HasForeignKey(r => r.SeriesId).OnDelete(DeleteBehavior.SetNull);
        });

        UserOwned<ChapterProgress>(modelBuilder, e =>
        {
            e.HasIndex(p => new { p.UserId, p.ChapterId }).IsUnique();
            e.HasIndex(p => new { p.UserId, p.SeriesId });
            e.HasIndex(p => new { p.UserId, p.UpdatedAt });
            e.HasOne<Series>().WithMany().HasForeignKey(p => p.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Chapter>().WithMany().HasForeignKey(p => p.ChapterId).OnDelete(DeleteBehavior.Cascade);
        });

        UserOwned<PendingReadImport>(modelBuilder, e =>
        {
            e.HasIndex(p => new { p.SeriesId, p.UserId }).IsUnique();
            e.HasOne<Series>().WithMany().HasForeignKey(p => p.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        UserOwned<ReaderBookmark>(modelBuilder, e =>
        {
            e.HasIndex(b => new { b.UserId, b.ChapterId, b.PageIndex }).IsUnique();
            e.HasIndex(b => new { b.UserId, b.SeriesId });
            e.HasOne<Series>().WithMany().HasForeignKey(b => b.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Chapter>().WithMany().HasForeignKey(b => b.ChapterId).OnDelete(DeleteBehavior.Cascade);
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
            // SetNull so a tombstoned root outlives its author; account deletion cleans up first.
            e.HasOne<MakiUser>().WithMany().HasForeignKey(n => n.AuthorId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<ChapterNote>().WithMany().HasForeignKey(n => n.ParentId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(n => _scope.Unrestricted ||
                ((_scope.AllRootFolders || Series.Any(s => s.Id == n.SeriesId)) &&
                 (n.AuthorId == _scope.UserId || n.Visibility == NoteVisibility.Shared)));
        });

        UserOwned<ReadingSession>(modelBuilder, e =>
        {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.EndedAt });
            e.HasIndex(s => new { s.UserId, s.StartedAt });
            e.HasIndex(s => s.SeriesKey);
            e.HasOne<Series>().WithMany().HasForeignKey(s => s.SeriesId).OnDelete(DeleteBehavior.SetNull);
        });
    }
}

using System.Linq.Expressions;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using static Microsoft.EntityFrameworkCore.DeleteBehavior;

namespace Maki.Data;

public class MakiDbContext(DbContextOptions<MakiDbContext> options, DataScope? scope = null)
    : IdentityUserContext<MakiUser, int>(options) {
    readonly DataScope _scope = scope ?? new DataScope();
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
        StatsEvents.Where(e => e.SeriesId == null ? !e.HiddenAfterRemoval : !Series.IgnoreQueryFilters().Any(s => s.Id == e.SeriesId && s.Incognito == IncognitoMode.Full));
    public IQueryable<ReadingSession> VisibleReadingSessions() =>
        ReadingSessions.Where(r => r.SeriesId == null ? !r.HiddenAfterRemoval : !Series.IgnoreQueryFilters().Any(s => s.Id == r.SeriesId && s.Incognito == IncognitoMode.Full));

    public override int SaveChanges() {
        var reads = PrepareSave();
        var saved = base.SaveChanges();
        HashSet<int>? bumped = null;
        foreach (var (userId, seriesId) in reads)
            if (Database.ExecuteSqlRaw(PromoteToReadingSql, userId, seriesId, DateTime.UtcNow) > 0) (bumped ??= []).Add(userId);
        if (bumped is not null) foreach (var userId in bumped) Database.ExecuteSqlRaw(BumpSignalRevisionSql, userId);
        return saved;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default) {
        var reads = PrepareSave();
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
        HashSet<int>? bumped = null;
        foreach (var (userId, seriesId) in reads)
            if (await Database.ExecuteSqlRawAsync(PromoteToReadingSql, [userId, seriesId, DateTime.UtcNow], ct) > 0) (bumped ??= []).Add(userId);
        if (bumped is not null) foreach (var userId in bumped) await Database.ExecuteSqlRawAsync(BumpSignalRevisionSql, [userId], ct);
        return saved;
    }

    List<(int UserId, int SeriesId)> PrepareSave() {
        if (!_scope.Unrestricted && _scope.UserId != 0)
            foreach (var e in ChangeTracker.Entries<IUserOwned>())
                if (e.State == EntityState.Added && e.Entity.UserId == 0) e.Entity.UserId = _scope.UserId;
        foreach (var e in ChangeTracker.Entries<Chapter>())
            if (e.State is EntityState.Added or EntityState.Modified && e.Entity.FileRemovedAt != null && (e.Entity.ChapterFileId != null || e.Entity.ChapterFile != null))
                e.Entity.FileRemovedAt = null;
        foreach (var e in ChangeTracker.Entries<ChapterProgress>()) {
            if (e.State is not (EntityState.Added or EntityState.Modified)) continue;
            if (!e.Entity.Completed) e.Entity.CompletedAt = null;
            else if (e.Entity.CompletedAt == null) e.Entity.CompletedAt = DateTime.UtcNow;
        }
        if (_movingReads) return [];
        HashSet<(int, int)> reads = [];
        foreach (var e in ChangeTracker.Entries<ChapterProgress>()) {
            var row = e.Entity;
            if (row.UserId == 0 || row.Watched) continue;
            var read = e.State switch {
                EntityState.Added => row.Completed || row.PageIndex > 0,
                EntityState.Modified =>
                    (row.Completed && (!e.Property(p => p.Completed).OriginalValue || e.Property(p => p.Watched).OriginalValue))
                    || (row.UnreadAt == null && row.PageIndex != e.Property(p => p.PageIndex).OriginalValue),
                _ => false
            };
            if (read) reads.Add((row.UserId, row.SeriesId));
        }
        return [.. reads];
    }

    const string PromoteToReadingSql = """
        INSERT INTO "UserSeriesStates" ("UserId", "SeriesId", "Status", "StatusChangedAt", "StatusAuto", "UpdatedAt",
            "NotificationMode", "PendingRatingCheckpoint", "RatingCheckpointsSeen", "RatingPromptDismissals")
        VALUES ({0}, {1}, 1, {2}, 0, {2}, 0, 0, 0, 0)
        ON CONFLICT ("UserId", "SeriesId") DO UPDATE SET
            "Status" = 1, "StatusChangedAt" = excluded."StatusChangedAt", "StatusAuto" = 0, "UpdatedAt" = excluded."UpdatedAt"
        WHERE "Status" <> 1
        """;
    const string PromoteToCompletedSql = """
        INSERT INTO "UserSeriesStates" ("UserId", "SeriesId", "Status", "StatusChangedAt", "StatusAuto", "UpdatedAt",
            "NotificationMode", "PendingRatingCheckpoint", "RatingCheckpointsSeen", "RatingPromptDismissals")
        VALUES ({0}, {1}, 4, {2}, 0, {2}, 0, 0, 0, 0)
        ON CONFLICT ("UserId", "SeriesId") DO UPDATE SET
            "Status" = 4, "StatusChangedAt" = excluded."StatusChangedAt", "StatusAuto" = 0, "UpdatedAt" = excluded."UpdatedAt"
        WHERE "Status" IN (0, 1)
        """;
    const string BumpSignalRevisionSql = """
        INSERT INTO "RecommendationProfileStates" ("UserId", "FeedbackRevision", "SignalRevision")
        VALUES ({0}, 0, 1)
        ON CONFLICT ("UserId") DO UPDATE SET "SignalRevision" = "SignalRevision" + 1
        """;

    public async Task PromoteToCompletedAsync(int userId, int seriesId, CancellationToken ct) {
        if (await Database.ExecuteSqlRawAsync(PromoteToCompletedSql, [userId, seriesId, DateTime.UtcNow], ct) > 0)
            await Database.ExecuteSqlRawAsync(BumpSignalRevisionSql, [userId], ct);
    }

    bool _movingReads;
    public IDisposable MovingReads() { _movingReads = true; return new ReadMoveScope(this); }
    class ReadMoveScope(MakiDbContext db) : IDisposable { public void Dispose() => db._movingReads = false; }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) {
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) {
        optionsBuilder.AddInterceptors(SqlitePragmaInterceptor.Instance);
        var core = optionsBuilder.Options.FindExtension<CoreOptionsExtension>();
        if (core?.InternalServiceProvider is not null) return;
        if (core?.ReplacedServices?.Keys.Any(k => k.Item1 == typeof(IModelCacheKeyFactory)) != true)
            optionsBuilder.ReplaceService<IModelCacheKeyFactory, MakiModelCacheKeyFactory>();
        if (core?.MemoryCache is null && optionsBuilder.Options.Extensions.Any(e => e.Info.IsDatabaseProvider && e.GetType().Name.Contains("Sqlite", StringComparison.Ordinal)))
            optionsBuilder.UseMemoryCache(EfQueryCache.Shared);
    }

    class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
    class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v.HasValue && v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    void UserOwned<T>(ModelBuilder mb, Action<EntityTypeBuilder<T>>? cfg = null) where T : class, IUserOwned {
        var e = mb.Entity<T>();
        Fk<T, MakiUser>(e, x => x.UserId);
        e.HasQueryFilter(x => _scope.Unrestricted || x.UserId == _scope.UserId);
        cfg?.Invoke(e);
    }

    static void Fk<T, TRef>(EntityTypeBuilder<T> e, Expression<Func<T, object?>> fk, DeleteBehavior del = Cascade)
        where T : class where TRef : class => e.HasOne<TRef>().WithMany().HasForeignKey(fk).OnDelete(del);

    protected override void OnModelCreating(ModelBuilder mb) {
        base.OnModelCreating(mb);
        mb.Entity<HealthFile>(e => {
            e.HasIndex(x => new { x.RootFolderId, x.RelativePath }).IsUnique();
            e.HasIndex(x => x.ContentHash);
            e.HasIndex(x => x.ChapterFileId);
            e.HasIndex(x => x.SeriesId);
            e.HasIndex(x => x.RelativePath).HasFilter("NOT \"Removed\"");
        });
        mb.Entity<HealthFileVersion>().HasIndex(x => x.FileId);
        mb.Entity<HealthFinding>(e => {
            e.HasIndex(x => new { x.FileId, x.Version, x.Kind }).IsUnique();
            e.HasIndex(x => x.State).HasFilter("\"State\" = 'open'");
        });
        mb.Entity<HealthScan>().HasIndex(x => x.Status);
        mb.Entity<HealthOperation>().HasIndex(x => new { x.FileId, x.Status });
        mb.Entity<HealthHistory>().HasIndex(x => x.CreatedAt);
        mb.Entity<MakiUser>().Property(u => u.Permissions).HasConversion<int>();
        mb.Entity<UserApiKey>(e => {
            e.HasIndex(k => k.KeyHash).IsUnique();
            e.HasIndex(k => k.UserId);
            e.HasIndex(k => new { k.UserId, k.Scope }, "IX_UserApiKeys_Opds_Live_UserId").IsUnique().HasFilter("RevokedAt IS NULL AND Scope = 1");
            Fk<UserApiKey, MakiUser>(e, k => k.UserId);
        });
        mb.Entity<UserRootFolder>(e => {
            e.HasKey(g => new { g.UserId, g.RootFolderId });
            Fk<UserRootFolder, MakiUser>(e, g => g.UserId);
            Fk<UserRootFolder, RootFolder>(e, g => g.RootFolderId);
        });
        UserOwned<UserSetting>(mb, e => e.HasKey(s => new { s.UserId, s.Key }));
        UserOwned<UserSeriesState>(mb, e => {
            e.HasIndex(s => new { s.UserId, s.SeriesId }).IsUnique();
            e.HasOne(s => s.Series).WithMany().HasForeignKey(s => s.SeriesId).OnDelete(Cascade);
            Fk<UserSeriesState, ReadingProfile>(e, s => s.ReadingProfileId, SetNull);
        });
        UserOwned<RatingSnapshot>(mb, e => {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.CreatedAt });
            Fk<RatingSnapshot, Series>(e, s => s.SeriesId);
        });
        UserOwned<RecommendationFeedback>(mb, e => {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.UserId, x.Provider, x.ProviderId }).IsUnique();
        });
        UserOwned<ShortlistEntry>(mb, e => {
            e.HasIndex(x => new { x.UserId, x.MangaBakaId }).IsUnique();
            e.Property(x => x.Title).HasMaxLength(ShortlistEntry.TitleMaxLength);
            e.Property(x => x.Note).HasMaxLength(ShortlistEntry.NoteMaxLength);
            e.Property(x => x.SavedFromDetail).HasMaxLength(ShortlistEntry.SavedFromDetailMaxLength);
        });
        UserOwned<WeeklyIssue>(mb, e => {
            e.HasIndex(x => new { x.UserId, x.WeekStart }).IsUnique();
            e.Property(x => x.Focus).HasMaxLength(200);
            e.HasMany(x => x.Picks).WithOne().HasForeignKey(x => x.IssueId).OnDelete(Cascade);
        });
        UserOwned<WeeklyPick>(mb, e => {
            e.HasIndex(x => new { x.UserId, x.WorkId }).IsUnique();
            e.HasIndex(x => new { x.IssueId, x.Position }).IsUnique();
            e.Property(x => x.ReasonKey).HasMaxLength(32);
            e.Property(x => x.ReasonTerm).HasMaxLength(200);
        });
        UserOwned<DiscoverySighting>(mb, e => { e.HasKey(x => new { x.UserId, x.MangaBakaId }); e.HasIndex(x => x.LastSeenUtc); });
        UserOwned<RecommendationFeedbackEvent>(mb, e => {
            e.HasIndex(x => new { x.UserId, x.OccurredAtUtc, x.Id });
            e.HasIndex(x => new { x.UserId, x.ClientMutationId }).IsUnique();
        });
        UserOwned<RecommendationSignalOverride>(mb, e => {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.UserId, x.Provider, x.ProviderId }).IsUnique();
        });
        UserOwned<RecommendationProfileState>(mb, e => e.HasKey(x => x.UserId));
        UserOwned<AnimeSignal>(mb, e => {
            e.HasIndex(x => new { x.UserId, x.Service, x.AnimeId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.MangaBakaId });
        });
        UserOwned<AnimeResumeRailDismissal>(mb, e => e.HasIndex(x => new { x.UserId, x.MangaBakaId }).IsUnique());
        UserOwned<RecommendationMutationReceipt>(mb, e => {
            e.HasIndex(x => new { x.UserId, x.ClientMutationId }).IsUnique();
            e.HasIndex(x => x.ExpiresAtUtc);
        });
        mb.Entity<UpgradeProfile>(e => {
            e.Property(p => p.Name).UseCollation("NOCASE");
            e.HasIndex(p => p.Name).IsUnique();
            e.Property(p => p.Tiers).HasConversion(JsonListConverter<ProfileTier>.Instance, JsonListConverter<ProfileTier>.Comparer);
            e.Property(p => p.FormatScores).HasConversion(JsonListConverter<FormatScore>.Instance, JsonListConverter<FormatScore>.Comparer);
        });
        mb.Entity<QualityFormat>(e => {
            e.Property(f => f.Name).UseCollation("NOCASE");
            e.HasIndex(f => f.Name).IsUnique();
            e.Property(f => f.Conditions).HasConversion(JsonListConverter<FormatCondition>.Instance, JsonListConverter<FormatCondition>.Comparer);
        });
        UserOwned<ReadingProfile>(mb, e => { e.Property(p => p.Name).UseCollation("NOCASE"); e.HasIndex(p => new { p.UserId, p.Name }).IsUnique(); });
        UserOwned<UserAchievement>(mb, e => { e.HasIndex(a => new { a.UserId, a.Key, a.Tier }).IsUnique(); e.HasIndex(a => new { a.UserId, a.UnlockedAt }); });
        UserOwned<UserNotification>(mb, e => {
            e.HasIndex(n => new { n.UserId, n.CreatedAt });
            e.HasIndex(n => new { n.UserId, n.ReadAt });
            e.Property(n => n.RepeatCount).HasDefaultValue(1);
        });
        UserOwned<PushSubscription>(mb, e => { e.HasIndex(p => p.Endpoint).IsUnique(); e.HasIndex(p => p.UserId); });
        UserOwned<ReadingGoal>(mb, e => e.HasIndex(g => new { g.UserId, g.Period, g.Metric }).IsUnique());
        mb.Entity<AuthEvent>();
        mb.Entity<AutoTagRule>().HasOne(r => r.Tag).WithMany().HasForeignKey(r => r.TagId).OnDelete(Cascade);
        mb.Entity<RootFolderRule>().HasOne(r => r.RootFolder).WithMany().HasForeignKey(r => r.RootFolderId).OnDelete(Cascade);
        mb.Entity<Series>(e => {
            e.HasIndex(s => s.SortTitle);
            e.HasIndex(s => s.MangaBakaId);
            e.HasIndex(s => s.NextCheckAt);
            e.HasIndex(s => s.ArchivedAt);
            Fk<Series, MakiUser>(e, s => s.ArchivedByUserId, SetNull);
            e.Property(s => s.Genres).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.Tags).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.PreferredGroups).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.BlockedGroups).HasConversion(StringListConverter.Instance, StringListComparer.Instance);
            e.Property(s => s.AltTitles).HasConversion(LocalizedTitleListConverter.Instance, LocalizedTitleListComparer.Instance);
            e.HasMany(s => s.Chapters).WithOne(c => c.Series!).HasForeignKey(c => c.SeriesId).OnDelete(Cascade);
            e.HasMany(s => s.SourceMappings).WithOne(m => m.Series!).HasForeignKey(m => m.SeriesId).OnDelete(Cascade);
            e.HasOne(s => s.RootFolder).WithMany().HasForeignKey(s => s.RootFolderId).OnDelete(Restrict);
            e.HasOne(s => s.UpgradeProfile).WithMany().HasForeignKey(s => s.UpgradeProfileId).OnDelete(SetNull);
            e.HasMany(s => s.UserTags).WithMany(t => t.Series).UsingEntity<SeriesTag>(
                r => r.HasOne<Tag>().WithMany().HasForeignKey(j => j.TagId),
                l => l.HasOne<Series>().WithMany().HasForeignKey(j => j.SeriesId),
                j => { j.ToTable("SeriesTags"); j.HasQueryFilter(t => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == t.SeriesId)); });
            e.HasQueryFilter(s => _scope.Unrestricted || _scope.AllRootFolders || UserRootFolders.Any(g => g.UserId == _scope.UserId && g.RootFolderId == s.RootFolderId));
        });
        mb.Entity<Tag>(e => { e.Property(t => t.Label).UseCollation("NOCASE"); e.HasIndex(t => t.Label).IsUnique(); });
        mb.Entity<NotificationTag>(e => {
            e.ToTable("NotificationTags");
            e.HasKey(j => new { j.NotificationId, j.TagId });
            e.HasOne<Notification>().WithMany(n => n.Tags).HasForeignKey(j => j.NotificationId).OnDelete(Cascade);
            Fk<NotificationTag, Tag>(e, j => j.TagId);
        });
        UserOwned<SavedFilter>(mb, e => { e.HasIndex(f => new { f.UserId, f.SortOrder }); e.Property(f => f.Scope).HasDefaultValue(SavedFilter.LibraryScope); });
        UserOwned<SeriesRequest>(mb, e => {
            e.HasIndex(r => new { r.Status, r.Created });
            e.HasIndex(r => new { r.UserId, r.Created });
            e.Property(r => r.ChapterStart).HasConversion<double?>();
            e.Property(r => r.ChapterEnd).HasConversion<double?>();
            e.Property(r => r.OriginalChapterStart).HasConversion<double?>();
            e.Property(r => r.OriginalChapterEnd).HasConversion<double?>();
            Fk<SeriesRequest, MakiUser>(e, r => r.ResolvedByUserId, SetNull);
            Fk<SeriesRequest, MakiUser>(e, r => r.EditedByUserId, SetNull);
            e.HasOne(r => r.Series).WithMany().HasForeignKey(r => r.SeriesId).OnDelete(SetNull);
        });
        mb.Entity<Chapter>(e => {
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));
            e.Property(c => c.Number).HasConversion<double?>();
            e.HasIndex(c => new { c.SeriesId, c.Number, c.Volume, c.Language });
            e.HasIndex(c => new { c.SeriesId, c.ChapterFileId, c.Wanted, c.FileRemovedAt });
            e.HasOne(c => c.ChapterFile).WithMany().HasForeignKey(c => c.ChapterFileId).OnDelete(SetNull);
        });
        mb.Entity<ChapterFile>(e => {
            e.HasQueryFilter(f => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == f.SeriesId));
            e.HasIndex(f => new { f.SeriesId, f.SourceName });
            e.HasIndex(f => new { f.SeriesId, f.DateAdded });
            e.HasIndex(f => f.DateAdded);
            e.HasIndex(f => f.MeasuredAtUtc).HasFilter("MeasuredAtUtc IS NULL");
            e.HasIndex(f => f.ConversionCheckedAtUtc).HasFilter("ConversionCheckedAtUtc IS NULL");
            e.HasIndex(f => f.ConversionQueuedAtUtc).HasFilter("ConversionQueuedAtUtc IS NOT NULL");
            Fk<ChapterFile, Series>(e, f => f.SeriesId);
        });
        mb.Entity<KoreaderDocument>(e => {
            e.HasQueryFilter(d => _scope.Unrestricted || _scope.AllRootFolders || ChapterFiles.Any(f => f.Id == d.ChapterFileId));
            e.Property(d => d.Digest).HasMaxLength(32);
            e.Property(d => d.FileVersion).HasMaxLength(64);
            e.HasIndex(d => d.Digest);
            e.HasIndex(d => new { d.ChapterFileId, d.Kind, d.Digest }).IsUnique();
            Fk<KoreaderDocument, ChapterFile>(e, d => d.ChapterFileId);
        });
        mb.Entity<SourceMapping>(e => {
            e.HasQueryFilter(m => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == m.SeriesId));
            e.HasIndex(m => new { m.SeriesId, m.SourceName }).IsUnique();
        });
        mb.Entity<SourceNearMiss>(e => {
            e.HasQueryFilter(m => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == m.SeriesId));
            Fk<SourceNearMiss, Series>(e, m => m.SeriesId);
            e.HasIndex(m => new { m.SeriesId, m.SourceName, m.SourceSeriesId }).IsUnique();
        });
        mb.Entity<ChapterSourceLink>(e => {
            e.HasKey(l => new { l.ChapterId, l.SourceMappingId });
            e.HasIndex(l => l.SourceMappingId);
            e.HasOne(l => l.Chapter).WithMany(c => c.SourceLinks).HasForeignKey(l => l.ChapterId).OnDelete(Cascade);
            e.HasOne(l => l.SourceMapping).WithMany(m => m.ChapterLinks).HasForeignKey(l => l.SourceMappingId).OnDelete(Cascade);
            e.HasQueryFilter(l => _scope.Unrestricted || _scope.AllRootFolders || Chapters.Any(c => c.Id == l.ChapterId));
        });
        mb.Entity<ChapterFold>(e => {
            e.Property(f => f.Floor).HasConversion<double>();
            e.Ignore(f => f.Parts);
            e.HasQueryFilter(f => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == f.SeriesId));
            e.HasIndex(f => new { f.SourceMappingId, f.Language, f.Floor }).IsUnique();
            e.HasIndex(f => f.SeriesId);
            Fk<ChapterFold, Series>(e, f => f.SeriesId);
            Fk<ChapterFold, SourceMapping>(e, f => f.SourceMappingId);
        });
        mb.Entity<DownloadQueueItem>(e => {
            e.HasQueryFilter(q => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == q.SeriesId));
            e.HasIndex(q => q.Status);
            e.HasIndex(q => new { q.Protocol, q.Status, q.Priority, q.SortOrder, q.QueuedAt });
            e.HasIndex(q => new { q.Priority, q.SortOrder, q.QueuedAt }).HasFilter($"\"Status\" NOT IN ({(int)QueueStatus.Completed}, {(int)QueueStatus.Cancelled})");
            e.HasIndex(q => q.SortOrder);
            e.HasIndex(q => q.HealthOperationId);
            e.HasIndex(q => q.ClientRemovalPendingAt).HasFilter("\"ClientRemovalPendingAt\" IS NOT NULL");
            e.Property(q => q.ActiveChapterId).HasComputedColumnSql(
                $"CASE WHEN \"Status\" IN ({(int)QueueStatus.Completed}, {(int)QueueStatus.Failed}, {(int)QueueStatus.Cancelled}) THEN NULL ELSE \"ChapterId\" END", stored: false);
            e.HasIndex(q => q.ActiveChapterId).IsUnique();
            e.HasOne(q => q.Series).WithMany().HasForeignKey(q => q.SeriesId).OnDelete(Cascade);
            e.HasOne(q => q.Chapter).WithMany().HasForeignKey(q => q.ChapterId).OnDelete(Cascade);
            e.HasOne(q => q.SourceMapping).WithMany().HasForeignKey(q => q.SourceMappingId).OnDelete(SetNull);
        });
        mb.Entity<SourceQualitySample>(e => {
            e.HasQueryFilter(s => _scope.Unrestricted || Series.Any(x => x.Id == s.SeriesId));
            e.HasOne(s => s.SourceMapping).WithMany().HasForeignKey(s => s.SourceMappingId).OnDelete(Cascade);
            e.HasIndex(s => new { s.SourceMappingId, s.ChapterId }).IsUnique();
            e.HasIndex(s => s.SeriesId);
        });
        mb.Entity<SourceFailure>(e => {
            e.HasQueryFilter(f => _scope.Unrestricted || Series.Any(x => x.Id == f.SeriesId));
            e.HasOne(f => f.SourceMapping).WithMany().HasForeignKey(f => f.SourceMappingId).OnDelete(Cascade);
            e.HasIndex(f => new { f.SourceMappingId, f.OccurredAtUtc });
            e.HasIndex(f => f.OccurredAtUtc);
        });
        mb.Entity<UpgradeAttempt>(e => {
            e.HasQueryFilter(a => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == a.SeriesId));
            e.HasIndex(a => new { a.ChapterId, a.SourceMappingId, a.SourceChapterId, a.ProfileId, a.ProfileVersion }).IsUnique();
            e.HasIndex(a => a.SeriesId);
            Fk<UpgradeAttempt, Chapter>(e, a => a.ChapterId);
            Fk<UpgradeAttempt, Series>(e, a => a.SeriesId);
            Fk<UpgradeAttempt, SourceMapping>(e, a => a.SourceMappingId);
        });
        mb.Entity<UpgradeHistory>(e => {
            e.HasQueryFilter(h => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == h.SeriesId));
            e.HasIndex(h => new { h.SeriesId, h.CreatedAtUtc });
            e.HasIndex(h => h.ChapterFileId);
            e.HasIndex(h => h.GroupId);
            Fk<UpgradeHistory, Series>(e, h => h.SeriesId);
            Fk<UpgradeHistory, Chapter>(e, h => h.ChapterId);
        });
        mb.Entity<PageConversionHistory>(e => {
            e.HasQueryFilter(h => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == h.SeriesId));
            e.HasIndex(h => new { h.SeriesId, h.UndoneAtUtc });
            Fk<PageConversionHistory, Series>(e, h => h.SeriesId);
        });
        mb.Entity<SeriesMetadataChange>(e => {
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));
            e.HasIndex(c => new { c.SeriesId, c.ChangedAtUtc });
            Fk<SeriesMetadataChange, Series>(e, c => c.SeriesId);
            Fk<SeriesMetadataChange, MakiUser>(e, c => c.UserId, SetNull);
        });
        mb.Entity<ChapterCredits>(e => {
            e.HasKey(c => c.ChapterId);
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));
            e.HasIndex(c => c.SeriesId);
            e.Property(c => c.EdgeKey).HasMaxLength(32);
            e.Property(c => c.ReferencesKey).HasMaxLength(32);
            e.HasOne<Chapter>().WithOne().HasForeignKey<ChapterCredits>(c => c.ChapterId).OnDelete(Cascade);
            Fk<ChapterCredits, Series>(e, c => c.SeriesId);
        });
        mb.Entity<WatermarkStamp>(e => {
            e.HasQueryFilter(w => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == w.SeriesId));
            e.HasIndex(w => w.SeriesId);
            Fk<WatermarkStamp, Series>(e, w => w.SeriesId);
        });
        mb.Entity<WatermarkScan>(e => {
            e.HasKey(w => w.ChapterFileId);
            e.HasQueryFilter(w => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == w.SeriesId));
            e.HasIndex(w => w.SeriesId);
            e.HasOne<ChapterFile>().WithOne().HasForeignKey<WatermarkScan>(w => w.ChapterFileId).OnDelete(Cascade);
            Fk<WatermarkScan, Series>(e, w => w.SeriesId);
        });
        mb.Entity<WatermarkLearning>(e => {
            e.HasKey(w => w.SeriesId);
            e.HasQueryFilter(w => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == w.SeriesId));
            e.HasOne<Series>().WithOne().HasForeignKey<WatermarkLearning>(w => w.SeriesId).OnDelete(Cascade);
        });
        mb.Entity<CreditBankEntry>(e => {
            e.ToTable("CreditBank");
            e.HasQueryFilter(b => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == b.SeriesId));
            Fk<CreditBankEntry, Series>(e, b => b.SeriesId);
            Fk<CreditBankEntry, Chapter>(e, b => b.SourceChapterId, SetNull);
        });
        mb.Entity<CreditNotice>(e => {
            e.Property(n => n.GroupName).HasMaxLength(CreditNotice.MaxNameLength);
            e.Property(n => n.SuggestedName).HasMaxLength(CreditNotice.MaxNameLength);
            e.Property(n => n.Invite).HasMaxLength(32);
        });
        mb.Entity<CreditNoticeRead>(e => {
            e.HasIndex(r => new { r.Crc, r.Length, r.Share, r.Bottom }).IsUnique();
            e.HasIndex(r => r.NoticeId);
            Fk<CreditNoticeRead, CreditNotice>(e, r => r.NoticeId);
        });
        mb.Entity<ChapterCreditNotice>(e => {
            e.HasQueryFilter(c => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == c.SeriesId));
            e.HasIndex(c => c.ChapterId);
            e.HasIndex(c => c.NoticeId);
            Fk<ChapterCreditNotice, Chapter>(e, c => c.ChapterId);
            Fk<ChapterCreditNotice, Series>(e, c => c.SeriesId);
            Fk<ChapterCreditNotice, CreditNotice>(e, c => c.NoticeId);
        });
        mb.Entity<RecycleBinEntry>(e => {
            e.ToTable("RecycleBin");
            e.HasQueryFilter(r => _scope.Unrestricted || _scope.AllRootFolders || UserRootFolders.Any(g => g.UserId == _scope.UserId && g.RootFolderId == r.RootFolderId));
            e.HasIndex(r => r.DeletedAtUtc);
            e.HasIndex(r => r.SeriesId);
        });
        mb.Entity<TorrentProposal>(e => {
            e.HasQueryFilter(p => _scope.Unrestricted || _scope.AllRootFolders || Series.Any(s => s.Id == p.SeriesId));
            e.HasIndex(p => new { p.SeriesId, p.Status });
            e.HasIndex(p => new { p.SeriesId, p.ReleaseGuid }).IsUnique();
            Fk<TorrentProposal, Series>(e, p => p.SeriesId);
        });
        mb.Entity<AppConfigEntry>().HasKey(c => c.Key);
        mb.Entity<ConnectionTestResult>().HasKey(c => c.Key);
        UserOwned<ScrobbleToken>(mb, e => e.HasKey(t => new { t.UserId, t.Service }));
        UserOwned<ScrobbleMapping>(mb, e => e.HasIndex(m => new { m.UserId, m.KavitaSeriesId, m.Service }).IsUnique());
        UserOwned<ScrobbleSyncState>(mb, e => { e.HasIndex(s => new { s.UserId, s.KavitaSeriesId, s.Service }).IsUnique(); e.HasIndex(s => s.SyncedAt); });
        UserOwned<ImportListSkip>(mb, e => { e.HasIndex(x => new { x.UserId, x.Service, x.RemoteId }).IsUnique(); e.HasIndex(x => x.MangaBakaId); });
        mb.Entity<ImportIgnoredFolder>(e => {
            e.HasIndex(x => new { x.RootFolderId, x.FolderName }).IsUnique();
            Fk<ImportIgnoredFolder, RootFolder>(e, x => x.RootFolderId);
        });
        mb.Entity<ImportBatchFolder>(e => {
            e.HasIndex(x => x.BatchId);
            e.HasIndex(x => x.CreatedAt);
            Fk<ImportBatchFolder, RootFolder>(e, x => x.RootFolderId);
            Fk<ImportBatchFolder, MakiUser>(e, x => x.UserId, SetNull);
        });
        UserOwned<ScrobbleUnmatched>(mb, e => e.HasIndex(u => new { u.UserId, u.KavitaSeriesId, u.Service }).IsUnique());
        UserOwned<ScrobbleLogEntry>(mb, e => e.HasIndex(l => new { l.UserId, l.Timestamp }));
        mb.Entity<StatsEvent>(e => {
            e.HasIndex(s => new { s.Type, s.Timestamp });
            e.HasIndex(s => s.SeriesId);
            e.HasIndex(s => new { s.UserId, s.Timestamp });
            e.HasIndex(s => s.SeriesKey);
            e.HasOne(s => s.Series).WithMany().HasForeignKey(s => s.SeriesId).OnDelete(SetNull);
            Fk<StatsEvent, MakiUser>(e, s => s.UserId);
            e.HasQueryFilter(s => _scope.Unrestricted || s.UserId == null || s.UserId == _scope.UserId);
        });
        UserOwned<SeriesScrobbleState>(mb, e => {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.Service }).IsUnique();
            Fk<SeriesScrobbleState, Series>(e, s => s.SeriesId);
        });
        UserOwned<ReadingState>(mb, e => {
            e.HasIndex(r => new { r.UserId, r.KavitaSeriesId }).IsUnique();
            e.HasIndex(r => new { r.UserId, r.SeriesId }, "IX_ReadingStates_UserSeries");
            e.HasIndex(r => new { r.UserId, r.SeriesId }, "IX_ReadingStates_NativeSeries").IsUnique().HasFilter("\"SeriesId\" IS NOT NULL AND \"KavitaSeriesId\" IS NULL");
            e.HasIndex(r => new { r.KavitaSeriesId, r.SeriesId }, "IX_ReadingStates_Tombstones").HasFilter("\"SeriesId\" IS NULL AND \"KavitaSeriesId\" IS NULL");
            Fk<ReadingState, Series>(e, r => r.SeriesId, SetNull);
        });
        UserOwned<ChapterProgress>(mb, e => {
            e.HasIndex(p => new { p.UserId, p.ChapterId }).IsUnique();
            e.HasIndex(p => new { p.UserId, p.SeriesId });
            e.HasIndex(p => new { p.UserId, p.UpdatedAt });
            Fk<ChapterProgress, Series>(e, p => p.SeriesId);
            Fk<ChapterProgress, Chapter>(e, p => p.ChapterId);
        });
        UserOwned<PendingReadImport>(mb, e => { e.HasIndex(p => new { p.SeriesId, p.UserId }).IsUnique(); Fk<PendingReadImport, Series>(e, p => p.SeriesId); });
        UserOwned<ReaderBookmark>(mb, e => {
            e.HasIndex(b => new { b.UserId, b.ChapterId, b.PageIndex }).IsUnique();
            e.HasIndex(b => new { b.UserId, b.SeriesId });
            Fk<ReaderBookmark, Series>(e, b => b.SeriesId);
            Fk<ReaderBookmark, Chapter>(e, b => b.ChapterId);
        });
        mb.Entity<ChapterNote>(e => {
            e.HasIndex(n => n.ChapterId);
            e.HasIndex(n => n.SeriesId);
            e.HasIndex(n => n.AuthorId);
            e.HasIndex(n => n.ParentId);
            e.Property(n => n.Body).HasMaxLength(ChapterNote.MaxBodyLength);
            Fk<ChapterNote, Series>(e, n => n.SeriesId);
            Fk<ChapterNote, Chapter>(e, n => n.ChapterId);
            Fk<ChapterNote, MakiUser>(e, n => n.AuthorId, SetNull);
            Fk<ChapterNote, ChapterNote>(e, n => n.ParentId);
            e.HasQueryFilter(n => _scope.Unrestricted || ((_scope.AllRootFolders || Series.Any(s => s.Id == n.SeriesId)) && (n.AuthorId == _scope.UserId || n.Visibility == NoteVisibility.Shared)));
        });
        UserOwned<ReadingSession>(mb, e => {
            e.HasIndex(s => new { s.UserId, s.SeriesId, s.EndedAt });
            e.HasIndex(s => new { s.UserId, s.StartedAt });
            e.HasIndex(s => s.SeriesKey);
            Fk<ReadingSession, Series>(e, s => s.SeriesId, SetNull);
        });
    }
}

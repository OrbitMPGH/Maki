using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Metadata;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Two identical pending requests used to both save: <see cref="SeriesRequestSubmitter.SubmitAsync"/>
/// only checked for a duplicate before inserting, which two submits arriving at once can both pass.
/// The real guard is the partial unique index the <c>SeriesRequestPendingUnique</c> migration adds,
/// exercised here against a genuinely migrated database, since <see cref="TestDb"/>'s
/// <c>EnsureCreated()</c> never runs a single migration and would not create it.
/// </summary>
public class SeriesRequestPendingUniqueTests : IDisposable
{
    /// <summary>The last migration before this one.</summary>
    private const string BeforeUniqueIndex = "20260927214918_DownloadQueueActiveChapter";

    /// <summary>The last migration before <c>RequestPeople</c>.</summary>
    private const string BeforePeople = "20261228080358_RereadStartedAt";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<MakiDbContext> _options;

    public SeriesRequestPendingUniqueTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(_connection).Options;
    }

    public void Dispose() => _connection.Dispose();

    private MakiDbContext NewContext() => new(_options);

    private bool _clonedCheckpoint;

    private void MigrateTo(string target)
    {
        TestMigrations.CloneAt(_connection, target);
        _clonedCheckpoint = true;
    }

    private void MigrateToHead()
    {
        if (!_clonedCheckpoint)
        {
            TestMigrations.CloneAt(_connection);
            return;
        }

        TestMigrations.Migrate(_connection);
    }

    /// <summary>Every <c>SeriesRequests</c> row needs an owning user; the placeholder admin is Id 1.</summary>
    private int SeedUser(string userName)
    {
        using var db = NewContext();
        var user = new Maki.Data.Identity.MakiUser
        {
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            AllRootFolders = true,
            MaxContentRating = "erotica",
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            LockoutEnabled = true,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Users.Add(user);
        db.SaveChanges();
        return user.Id;
    }

    /// <summary>In SQL, because the table before this migration lacks what the entity has gained since.</summary>
    private int SeedOldRequest(int userId, SeriesRequestStatus status, DateTime created)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO SeriesRequests (UserId, Kind, Status, MetadataProviderId, Title, Created)
            VALUES ($user, 0, $status, '1', 'Series 1', $created) RETURNING Id
            """;
        cmd.Parameters.AddWithValue("$user", userId);
        cmd.Parameters.AddWithValue("$status", (int)status);
        cmd.Parameters.AddWithValue("$created", created);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private int SeedPendingRequest(int userId, string metadataProviderId, DateTime created)
    {
        using var db = NewContext();
        var request = new SeriesRequest
        {
            UserId = userId,
            Kind = SeriesRequestKind.NewSeries,
            Status = SeriesRequestStatus.Pending,
            MetadataProviderId = metadataProviderId,
            Title = $"Series {metadataProviderId}",
            Created = created,
        };
        db.SeriesRequests.Add(request);
        db.SaveChanges();
        return request.Id;
    }

    [Fact]
    public void Migrating_dedupes_existing_pending_duplicates_keeping_the_oldest()
    {
        MigrateTo(BeforeUniqueIndex);
        var secondUserId = SeedUser("reader2");
        var oldest = SeedOldRequest(1, SeriesRequestStatus.Pending, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var newer = SeedOldRequest(1, SeriesRequestStatus.Pending, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        // A different user asking for the same title is not a duplicate of theirs.
        var otherUser = SeedOldRequest(secondUserId, SeriesRequestStatus.Pending, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        MigrateToHead();

        using var db = NewContext();
        var remaining = db.SeriesRequests.IgnoreQueryFilters().Select(r => r.Id).OrderBy(id => id).ToList();
        Assert.Equal([oldest, otherUser], remaining);
        Assert.DoesNotContain(newer, remaining);
    }

    [Fact]
    public void Resolved_duplicates_survive_the_dedupe()
    {
        MigrateTo(BeforeUniqueIndex);
        var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SeedOldRequest(1, SeriesRequestStatus.Rejected, created);
        SeedOldRequest(1, SeriesRequestStatus.Approved, created);

        MigrateToHead();

        using var check = NewContext();
        Assert.Equal(2, check.SeriesRequests.IgnoreQueryFilters().Count());
    }

    [Fact]
    public void The_index_refuses_a_second_identical_pending_request_at_the_database_level()
    {
        MigrateToHead();
        SeedPendingRequest(1, "1", DateTime.UtcNow);

        var ex = Assert.Throws<DbUpdateException>(() => SeedPendingRequest(1, "1", DateTime.UtcNow));

        Assert.Equal(2067, Assert.IsType<SqliteException>(ex.InnerException).SqliteExtendedErrorCode);
    }

    [Fact]
    public void A_second_request_after_the_first_is_resolved_is_not_a_duplicate()
    {
        MigrateToHead();
        var firstId = SeedPendingRequest(1, "1", DateTime.UtcNow);
        using (var db = NewContext())
        {
            db.SeriesRequests.IgnoreQueryFilters().Single(r => r.Id == firstId).Status = SeriesRequestStatus.Rejected;
            db.SaveChanges();
        }

        SeedPendingRequest(1, "1", DateTime.UtcNow);

        using var check = NewContext();
        Assert.Equal(2, check.SeriesRequests.IgnoreQueryFilters().Count());
    }

    /// <summary>
    /// The end-to-end path: two submits racing each other both pass <c>SubmitAsync</c>'s own
    /// duplicate check before either has saved, so only the database index actually stops the second
    /// one, which <see cref="SeriesRequestSubmitter"/> then has to read back as
    /// <see cref="SeriesRequestSubmitError.AlreadyPending"/> rather than letting the exception escape.
    /// </summary>
    [Fact]
    public async Task Two_concurrent_identical_submits_yield_one_row_and_the_second_reads_as_already_pending()
    {
        MigrateToHead();
        var metadata = new FakeMetadataProvider();
        var events = new EventBroadcaster(new NoopHubContext(), null!);
        var inbox = new RecordingInbox();
        var notifications = new RecordingNotifications();

        var competitor = new CompetingInsert();
        var options = new DbContextOptionsBuilder<MakiDbContext>(_options).AddInterceptors(competitor).Options;
        var db = new MakiDbContext(options);
        var submitter = new SeriesRequestSubmitter(
            db, [metadata], events, inbox, notifications,
            new TestUserLocaleResolver(), new TestLocalizer(), NullLogger<SeriesRequestSubmitter>.Instance);

        var request = new SeriesRequest
        {
            UserId = 1, Kind = SeriesRequestKind.NewSeries, Status = SeriesRequestStatus.Pending,
            MetadataProviderId = "1", Title = "Series 1", Created = DateTime.UtcNow,
        };

        var result = await submitter.SubmitAsync(request, "reader", default);

        Assert.True(competitor.Fired);
        Assert.Equal(SeriesRequestSubmitError.AlreadyPending, result.Error);
        using var check = NewContext();
        Assert.Single(check.SeriesRequests.IgnoreQueryFilters());
    }

    [Fact]
    public void Everybody_who_asked_before_people_could_join_is_on_their_own_request()
    {
        MigrateTo(BeforePeople);
        var reader = SeedUser("reader2");
        using (var cmd = _connection.CreateCommand())
        {
            cmd.CommandText = $"""
                INSERT INTO SeriesRequests (UserId, Kind, Status, MetadataProviderId, Title, Note, Created)
                VALUES (1, 0, 0, '1', 'One', 'Please', '2026-01-01 00:00:00'),
                       ({reader}, 0, 2, '1', 'One', NULL, '2026-01-02 00:00:00')
                """;
            cmd.ExecuteNonQuery();
        }

        MigrateToHead();

        using var db = NewContext();
        var people = db.SeriesRequestPeople.IgnoreQueryFilters().OrderBy(p => p.RequestId).ToList();
        Assert.Equal(
            [(1, "Please", new DateTime(2026, 1, 1)), (reader, null, new DateTime(2026, 1, 2))],
            people.Select(p => (p.UserId, p.Note, p.Created)));
        Assert.All(db.SeriesRequests.IgnoreQueryFilters().ToList(), r => Assert.Null(r.ReturnsAt));
        // Rebuilding the table would have dropped the index no migration model knows about.
        Assert.Throws<DbUpdateException>(() => SeedPendingRequest(1, "1", DateTime.UtcNow));
    }

    private sealed class FakeMetadataProvider : IMetadataProvider
    {
        public string Name => "fake";

        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
            string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);

        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) =>
            Task.FromResult<SeriesMetadata?>(new SeriesMetadata
            {
                ProviderId = providerId, Title = $"Series {providerId}", MangaBakaId = int.Parse(providerId),
            });
    }

    /// <summary>Lands a second, identical pending request just before this submit's own insert commits.</summary>
    private sealed class CompetingInsert : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                await using var other = eventData.Context!.Database.GetDbConnection().CreateCommand();
                other.CommandText =
                    """
                    INSERT INTO "SeriesRequests" ("UserId", "Kind", "Status", "MetadataProviderId", "Title", "Created")
                    VALUES (1, 0, 0, '1', 'Series 1', '2026-01-01 00:00:00');
                    """;
                await other.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }
}

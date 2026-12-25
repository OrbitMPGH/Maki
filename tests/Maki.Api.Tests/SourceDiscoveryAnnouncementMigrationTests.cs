using Maki.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace Maki.Api.Tests;

public class SourceDiscoveryAnnouncementMigrationTests : IDisposable
{
    private const string Previous = "20261223010503_ResetSlicedStripHashes";

    private readonly SqliteConnection _connection;

    public SourceDiscoveryAnnouncementMigrationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    public void Dispose() => _connection.Dispose();

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private List<long> NoticeUserIds()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            $"""SELECT "UserId" FROM "UserSettings" WHERE "Key" = '{SettingKeys.UiSourceDiscoveryAnnouncement}' AND "Value" = 'pending' ORDER BY "UserId" """;
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    /// <summary>Copies the seeded account's required columns, so a new column needs no change here.</summary>
    private void AddUser(int id, int permissions, bool pendingSetup)
    {
        Exec("""CREATE TEMP TABLE "NewUser" AS SELECT * FROM "AspNetUsers" WHERE "Id" = 1""");
        Exec($"""
            UPDATE "NewUser" SET "Id" = {id}, "UserName" = 'user{id}', "NormalizedUserName" = 'USER{id}',
                "Permissions" = {permissions}, "PendingSetup" = {(pendingSetup ? 1 : 0)};
            INSERT INTO "AspNetUsers" SELECT * FROM "NewUser";
            DROP TABLE "NewUser";
            """);
    }

    [Fact]
    public void Only_admins_who_already_use_the_instance_get_the_notice()
    {
        TestMigrations.CloneAt(_connection, Previous);
        Exec("PRAGMA foreign_keys = OFF");
        AddUser(10, permissions: 1, pendingSetup: false);
        AddUser(11, permissions: 1 | 8, pendingSetup: false);
        AddUser(12, permissions: 2 | 8, pendingSetup: false);
        AddUser(13, permissions: 1, pendingSetup: true);

        TestMigrations.Migrate(_connection);

        Assert.Equal([10L, 11L], NoticeUserIds());
    }

    [Fact]
    public void A_fresh_install_gets_no_notice()
    {
        TestMigrations.CloneAt(_connection, Previous);
        TestMigrations.Migrate(_connection);

        Assert.Empty(NoticeUserIds());
    }
}

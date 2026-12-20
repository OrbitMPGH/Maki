using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maki.Data;

public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor {
    public static readonly SqlitePragmaInterceptor Instance = new();

    internal const string Pragmas =
        "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-4000;";

    private static readonly ConditionalWeakTable<object, object> Configured = new();
    private static readonly object Marker = new();
    private static int _handlesConfiguredSinceClear;
    public static int HandlesConfiguredSinceClear => Volatile.Read(ref _handlesConfiguredSinceClear);
    public static bool ClearIdlePools() {
        if (Interlocked.Exchange(ref _handlesConfiguredSinceClear, 0) == 0) return false;
        SqliteConnection.ClearAllPools();
        return true;
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) {
        if (!NeedsPragmas(connection)) return;
        using var command = connection.CreateCommand();
        command.CommandText = Pragmas;
        command.ExecuteNonQuery();
        MarkConfigured(connection);
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default) {
        if (!NeedsPragmas(connection)) return;
        await using var command = connection.CreateCommand();
        command.CommandText = Pragmas;
        await command.ExecuteNonQueryAsync(cancellationToken);
        MarkConfigured(connection);
    }

    private static bool NeedsPragmas(DbConnection connection) =>
        connection is not SqliteConnection { Handle: { } handle } || !Configured.TryGetValue(handle, out _);
    private static void MarkConfigured(DbConnection connection) {
        if (connection is SqliteConnection { Handle: { } handle }) {
            Configured.AddOrUpdate(handle, Marker);
            Interlocked.Increment(ref _handlesConfiguredSinceClear);
        }
    }
}

using System.Data.Common;
using Maki.Core.Entities;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maki.Api.Tests;

/// <summary>
/// Runs <paramref name="sql"/> on the same connection and transaction just before the first command whose
/// text <paramref name="matches"/>: what another writer did between a read and a write. <paramref name="alongside"/>
/// runs first, for the in-memory side of that writer (an import registering itself).
/// </summary>
internal sealed class BeforeQueueCommand(Func<string, bool> matches, string sql, Action? alongside = null) : DbCommandInterceptor
{
    public bool Fired { get; private set; }

    public static BeforeQueueCommand Starting(string prefix, string sql) =>
        new(text => text.TrimStart().StartsWith(prefix, StringComparison.Ordinal), sql);

    /// <summary>A worker claiming row <paramref name="id"/> just before the first delete from the queue.</summary>
    public static BeforeQueueCommand ClaimBeforeDelete(int id) => Starting(
        "DELETE FROM \"DownloadQueue\"",
        $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.FetchingPages} WHERE \"Id\" = {id}");

    /// <summary>Sets row <paramref name="id"/> to <paramref name="status"/> just before the first write to the queue.</summary>
    public static BeforeQueueCommand StatusBeforeUpdate(int id, QueueStatus status) => Starting(
        "UPDATE \"DownloadQueue\"",
        $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)status} WHERE \"Id\" = {id}");

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await RunAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await RunAsync(command, cancellationToken);
        return result;
    }

    private async Task RunAsync(DbCommand command, CancellationToken ct)
    {
        if (Fired || !matches(command.CommandText))
        {
            return;
        }

        Fired = true;
        alongside?.Invoke();
        await using var other = command.Connection!.CreateCommand();
        other.Transaction = command.Transaction;
        other.CommandText = sql;
        await other.ExecuteNonQueryAsync(ct);
    }
}

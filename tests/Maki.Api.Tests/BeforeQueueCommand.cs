using System.Data.Common;
using Maki.Core.Entities;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maki.Api.Tests;

/// <summary>
/// Runs <paramref name="sql"/> on the same connection and transaction just before the first command whose
/// text starts with <paramref name="prefix"/>: what another writer did between a read and a write.
/// </summary>
internal sealed class BeforeQueueCommand(string prefix, string sql) : DbCommandInterceptor
{
    public bool Fired { get; private set; }

    /// <summary>A worker claiming row <paramref name="id"/> just before the first delete from the queue.</summary>
    public static BeforeQueueCommand ClaimBeforeDelete(int id) => new(
        "DELETE FROM \"DownloadQueue\"",
        $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.FetchingPages} WHERE \"Id\" = {id}");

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
        if (Fired || !command.CommandText.TrimStart().StartsWith(prefix, StringComparison.Ordinal))
        {
            return;
        }

        Fired = true;
        await using var other = command.Connection!.CreateCommand();
        other.Transaction = command.Transaction;
        other.CommandText = sql;
        await other.ExecuteNonQueryAsync(ct);
    }
}

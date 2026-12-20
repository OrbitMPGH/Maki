using System.Data.Common; using Microsoft.EntityFrameworkCore.Diagnostics;
namespace Maki.Api.Tests;
internal sealed class BeforeQueueCommand(Func<string, bool> matches, string sql, Action? alongside = null) : DbCommandInterceptor {
    public bool Fired { get; private set; }
    public static BeforeQueueCommand Starting(string prefix, string sql) => new(text => text.TrimStart().StartsWith(prefix, StringComparison.Ordinal), sql);
    public static BeforeQueueCommand ClaimBeforeDelete(int id) => Starting("DELETE FROM \"DownloadQueue\"", $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.FetchingPages} WHERE \"Id\" = {id}");
    public static BeforeQueueCommand StatusBeforeUpdate(int id, QueueStatus status) => Starting("UPDATE \"DownloadQueue\"", $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)status} WHERE \"Id\" = {id}");
    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { await RunAsync(command, cancellationToken); return result; }
    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { await RunAsync(command, cancellationToken); return result; }
    private async Task RunAsync(DbCommand command, CancellationToken ct) {
        if (Fired || !matches(command.CommandText)) { return; }
        Fired = true; alongside?.Invoke();
        await using var other = command.Connection!.CreateCommand();
        other.Transaction = command.Transaction; other.CommandText = sql; await other.ExecuteNonQueryAsync(ct);
    }
}

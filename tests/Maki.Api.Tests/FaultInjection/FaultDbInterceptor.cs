using System.Data.Common;
using Maki.Core.Storage;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Intercepts EF Core saves, mutating non-queries (ExecuteUpdate/ExecuteDelete/INSERT/UPDATE/DELETE),
/// and transaction commits so every database mutation is automatically a step in FaultPoints sweeps.
/// </summary>
internal sealed class FaultDbInterceptor : ISaveChangesInterceptor, IDbCommandInterceptor, IDbTransactionInterceptor
{
    public static readonly FaultDbInterceptor Instance = new();

    private static bool IsMutatingSql(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        var trimmed = sql.AsSpan().TrimStart();
        if (trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
    }

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        FaultPoints.Step("db:before-save");
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        FaultPoints.Step("db:before-save");
        return ValueTask.FromResult(result);
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        FaultPoints.Step("db:after-save");
        return result;
    }

    public ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        FaultPoints.Step("db:after-save");
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        if (IsMutatingSql(command.CommandText))
        {
            FaultPoints.Step("db:before-nonquery");
        }

        return result;
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (IsMutatingSql(command.CommandText))
        {
            FaultPoints.Step("db:before-nonquery");
        }

        return ValueTask.FromResult(result);
    }

    public int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        if (IsMutatingSql(command.CommandText))
        {
            FaultPoints.Step("db:after-nonquery");
        }

        return result;
    }

    public ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        if (IsMutatingSql(command.CommandText))
        {
            FaultPoints.Step("db:after-nonquery");
        }

        return ValueTask.FromResult(result);
    }

    public InterceptionResult TransactionCommitting(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        FaultPoints.Step("db:before-commit");
        return result;
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        FaultPoints.Step("db:before-commit");
        return ValueTask.FromResult(result);
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        FaultPoints.Step("db:after-commit");
    }

    public Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        FaultPoints.Step("db:after-commit");
        return Task.CompletedTask;
    }
}

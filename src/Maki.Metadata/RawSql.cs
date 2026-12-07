using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Maki.Metadata;

/// <summary>
/// Prepares and steps a statement through <see cref="raw"/> for the full-table scans that read
/// millions of rows, where <see cref="SqliteDataReader"/> costs too much per row. Every failure
/// throws through <see cref="SqliteException.ThrowExceptionForRC"/>.
/// </summary>
internal static class RawSql
{
    /// <summary>Scans of the dump or of <c>embeddings.db</c> joined to it (catalogue and vector index builds).</summary>
    public const int DumpScanBusyTimeoutMs = 600_000;

    /// <summary>Scans of a vector layer file or of the franchise table.</summary>
    public const int LayerScanBusyTimeoutMs = 300_000;

    /// <summary>Scans of <c>reader-cohorts.db</c>.</summary>
    public const int CohortScanBusyTimeoutMs = 120_000;

    /// <summary>The score standings scan, which a detail card can start on demand.</summary>
    public const int StandingsBusyTimeoutMs = 30_000;

    /// <summary>
    /// Prepares <paramref name="sql"/> on <paramref name="handle"/>. When it fails and
    /// <paramref name="ct"/> is cancelled (a progress handler interrupted it), it throws
    /// <see cref="OperationCanceledException"/> instead, and so does <see cref="Statement.Step"/>.
    /// </summary>
    public static Statement Prepare(sqlite3? handle, string sql, CancellationToken ct = default)
    {
        var db = handle ?? throw new InvalidOperationException("SQLite connection is not open.");
        var rc = raw.sqlite3_prepare_v2(db, sql, out var stmt);
        if (rc != raw.SQLITE_OK)
        {
            stmt.Dispose();
            Fail(rc, db, ct);
        }

        return new Statement(db, stmt, ct);
    }

    private static void Fail(int rc, sqlite3 db, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SqliteException.ThrowExceptionForRC(rc, db);
    }

    /// <summary>A prepared statement; read columns from <see cref="Handle"/> while <see cref="Step"/> returns true.</summary>
    internal readonly struct Statement(sqlite3 db, sqlite3_stmt handle, CancellationToken ct) : IDisposable
    {
        public sqlite3_stmt Handle => handle;

        /// <summary>True on a row, false once the statement is done; any other result code throws.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Step()
        {
            var rc = raw.sqlite3_step(handle);
            if (rc == raw.SQLITE_ROW)
            {
                return true;
            }

            if (rc != raw.SQLITE_DONE)
            {
                Fail(rc, db, ct);
            }

            return false;
        }

        public void Dispose() => handle.Dispose();
    }
}

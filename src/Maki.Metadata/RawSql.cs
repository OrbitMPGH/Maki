using System.Runtime.CompilerServices;
using SQLitePCL;

namespace Maki.Metadata;

internal static class RawSql
{
    public const int DumpScanBusyTimeoutMs = 600_000;
    public const int LayerScanBusyTimeoutMs = 300_000;
    public const int CohortScanBusyTimeoutMs = 120_000;
    public const int StandingsBusyTimeoutMs = 30_000;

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

    internal readonly struct Statement(sqlite3 db, sqlite3_stmt handle, CancellationToken ct) : IDisposable
    {
        public sqlite3_stmt Handle => handle;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Step()
        {
            var rc = raw.sqlite3_step(handle);
            if (rc == raw.SQLITE_ROW) return true;
            if (rc != raw.SQLITE_DONE) Fail(rc, db, ct);

            return false;
        }

        public void Dispose() => handle.Dispose();
    }
}

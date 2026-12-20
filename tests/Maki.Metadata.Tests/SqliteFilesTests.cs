using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Maki.Core.Io;
namespace Maki.Metadata.Tests;
public class SqliteFilesTests : IDisposable {
    private readonly string _dir = Combine(GetTempPath(), "maki-sqlitefiles-" + Guid.NewGuid().ToString("N"));
    public SqliteFilesTests() => Directory.CreateDirectory(_dir);
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
    [Fact] public void An_abandoned_shm_is_deleted_and_the_rows_in_the_wal_survive() {
        var db = Combine(_dir, "maki.db");
        LeaveWalBehind(db, rows: 50);
        var walLength = new FileInfo(db + "-wal").Length;
        Equal([db + "-shm"], SqliteFiles.DeleteStaleSharedMemory(_dir));
        False(File.Exists(db + "-shm"));
        Equal(walLength, new FileInfo(db + "-wal").Length);
        Equal(50L, Count(db));
    }
    [Fact] public void An_shm_another_owner_holds_the_attach_lock_on_is_kept() {
        var db = Combine(_dir, "maki.db");
        LeaveWalBehind(db, rows: 1);
        var shm = db + "-shm";
        using var holder = new FileStream(shm, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (!HoldAttachLock(holder)) { return; }
        False(SqliteFiles.TryDeleteStaleSharedMemory(shm));
        True(File.Exists(shm));
    }
    [Fact] public void An_shm_another_process_holds_a_read_lock_on_is_kept() {
        if (!OperatingSystem.IsLinux()) { return; }
        var db = Combine(_dir, "maki.db");
        LeaveWalBehind(db, rows: 1);
        var shm = db + "-shm";
        Process child;
        try {
            var start = new ProcessStartInfo("python3") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("import fcntl, sys; f = open(sys.argv[1], 'r+b'); fcntl.lockf(f, fcntl.LOCK_SH, 1, 128); " + "print('locked', flush=True); sys.stdin.read()");
            start.ArgumentList.Add(shm);
            child = Process.Start(start)!;
        } catch (Win32Exception) { return; }
        using (child) {
            try { Equal("locked", child.StandardOutput.ReadLine()); False(SqliteFiles.TryDeleteStaleSharedMemory(shm)); True(File.Exists(shm)); }
            finally {
                child.StandardInput.Close();
                if (!child.WaitForExit(5000)) { child.Kill(); child.WaitForExit(); }
            }
        }
        True(SqliteFiles.TryDeleteStaleSharedMemory(shm));
    }
    [Fact] public void A_keeper_opens_only_between_allow_and_release() {
        var db = Combine(_dir, "allowed.db");
        SqliteFiles.CreateIfMissing(db);
        var before = SqliteKeeper.For(db);
        before.Attach();
        False(before.IsOpen);
        NotSame(before, SqliteKeeper.For(db));
        SqliteKeeper.Allow(db);
        var kept = SqliteKeeper.For(db);
        Same(kept, SqliteKeeper.For(db));
        kept.Attach();
        Equal(OperatingSystem.IsLinux(), kept.IsOpen);
        SqliteKeeper.Release(db);
        kept.Attach();
        var late = SqliteKeeper.For(db);
        late.Attach();
        False(kept.IsOpen);
        False(late.IsOpen);
    }
    [Fact] public void IsUnattached_tells_a_database_nothing_has_open_from_one_held() {
        var db = Combine(_dir, "maki.db");
        True(SqliteFiles.IsUnattached(db));
        LeaveWalBehind(db, rows: 1);
        Equal(!OperatingSystem.IsMacOS(), SqliteFiles.IsUnattached(db));
        using var holder = new FileStream(db + "-shm", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (!HoldAttachLock(holder)) { return; }
        False(SqliteFiles.IsUnattached(db));
        True(File.Exists(db + "-shm"));
    }
    [Fact] public void A_missing_directory_or_file_deletes_nothing() { Empty(SqliteFiles.DeleteStaleSharedMemory(Combine(_dir, "absent"))); False(SqliteFiles.TryDeleteStaleSharedMemory(Combine(_dir, "absent.db-shm"))); }
    [Fact] public void CreateIfMissing_makes_an_empty_database_and_leaves_an_existing_one_alone() {
        var db = Combine(_dir, "new.db");
        SqliteFiles.CreateIfMissing(db);
        Equal(0, new FileInfo(db).Length);
        using (var conn = new SqliteConnection($"Data Source={db};Pooling=False")) { conn.Open(); Execute(conn, "CREATE TABLE t (x INTEGER); INSERT INTO t VALUES (1);"); }
        var length = new FileInfo(db).Length;
        SqliteFiles.CreateIfMissing(db);
        Equal(length, new FileInfo(db).Length);
        Equal(1L, Count(db));
    }
    [Fact] public void The_keeper_holds_the_shm_until_it_is_suspended() {
        var db = Combine(_dir, "embeddings.db");
        using (var setup = new SqliteConnection($"Data Source={db};Pooling=False")) { setup.Open(); Execute(setup, "PRAGMA journal_mode=WAL; CREATE TABLE t (x INTEGER);"); }
        var keeper = new SqliteKeeper(db, enabled: true);
        keeper.Attach();
        using (var reader = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False")) { reader.Open(); Execute(reader, "SELECT COUNT(*) FROM t"); }
        True(keeper.IsOpen);
        True(File.Exists(db + "-shm"));
        using (keeper.Suspend()) { False(keeper.IsOpen); False(File.Exists(db + "-shm")); keeper.Attach(); False(keeper.IsOpen); }
        keeper.Attach();
        True(keeper.IsOpen);
        keeper.Suspend();
    }
    [Fact] public void The_keeper_skips_a_missing_file_and_does_nothing_when_disabled() {
        var missing = new SqliteKeeper(Combine(_dir, "absent.db"), enabled: true);
        missing.Attach();
        False(missing.IsOpen);
        False(File.Exists(Combine(_dir, "absent.db")));
        var db = Combine(_dir, "present.db");
        SqliteFiles.CreateIfMissing(db);
        var disabled = new SqliteKeeper(db, enabled: false);
        disabled.Attach();
        False(disabled.IsOpen);
    }
    private static void LeaveWalBehind(string db, int rows) {
        using (var writer = new SqliteConnection($"Data Source={db};Pooling=False")) {
            writer.Open();
            Execute(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE t (x INTEGER);");
            for (var i = 0; i < rows; i++) {
                Execute(writer, $"INSERT INTO t VALUES ({i})");
            }
            using var reader = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
            reader.Open();
            Execute(reader, "SELECT COUNT(*) FROM t");
            writer.Close();
        }
        True(File.Exists(db + "-shm"));
        True(new FileInfo(db + "-wal").Length > 0);
    }
    private static bool HoldAttachLock(FileStream holder) {
        if (OperatingSystem.IsWindows()) { holder.Lock(128, 1); return true; }
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) { return false; }
        var flock = new Flock { Type = 0, Whence = 0, Start = 128, Length = 1 };
        Equal(0, Fcntl((int)holder.SafeFileHandle.DangerousGetHandle(), 37, ref flock));
        return true;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Flock { public short Type; public short Whence; public long Start; public long Length; public int Pid; }
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int cmd, ref Flock flock);
    private static long Count(string db) {
        using var conn = new SqliteConnection($"Data Source={db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM t";
        return (long)cmd.ExecuteScalar()!;
    }
    private static void Execute(SqliteConnection conn, string sql) { using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
}

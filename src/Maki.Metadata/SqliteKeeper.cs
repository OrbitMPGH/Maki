using System.Collections.Concurrent;

namespace Maki.Metadata;

public sealed class SqliteKeeper
{
    private static readonly ConcurrentDictionary<string, SqliteKeeper> All = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> Allowed = new(StringComparer.Ordinal);
    private readonly string _path;
    private readonly bool _enabled;
    private readonly object _gate = new();
    private SqliteConnection? _connection;
    private int _suspended;
    private bool _attached;
    private bool _released;

    internal SqliteKeeper(string path, bool enabled)
    {
        _path = path;
        _enabled = enabled;
    }

    public static ILogger? Logger { get; set; }

    public static SqliteKeeper For(string databasePath)
    {
        var path = Path.GetFullPath(databasePath);
        return Allowed.ContainsKey(path)
            ? All.GetOrAdd(path, p => new SqliteKeeper(p, OperatingSystem.IsLinux()))
            : new SqliteKeeper(path, enabled: false);
    }

    public static void Allow(string databasePath) => Allowed[Path.GetFullPath(databasePath)] = true;

    public static void Release(string databasePath)
    {
        var path = Path.GetFullPath(databasePath);
        Allowed.TryRemove(path, out _);
        if (All.TryRemove(path, out var keeper))
        {
            lock (keeper._gate)
            {
                keeper._released = true;
                keeper.CloseLocked();
            }
        }
    }

    internal bool IsOpen
    {
        get { lock (_gate) return _connection is not null; }
    }

    public void Attach()
    {
        if (!_enabled || Volatile.Read(ref _attached)) return;
        lock (_gate)
        {
            if (_attached || _released || _suspended > 0 || !File.Exists(_path)) return;
            if (_connection is null)
            {
                try
                {
                    _connection = new SqliteConnection($"Data Source={_path};Mode=ReadWrite;Pooling=False");
                    _connection.Open();
                    using var pragma = _connection.CreateCommand();
                    pragma.CommandText = "PRAGMA cache_size=1; PRAGMA shrink_memory;";
                    pragma.CommandTimeout = 1;
                    pragma.ExecuteNonQuery();
                }
                catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF) is 5 or 6)
                {
                    // Busy or locked: a writer holds the file. Keep trying on the next call.
                    CloseLocked();
                    return;
                }
                catch (SqliteException ex)
                {
                    Logger?.LogWarning("Could not keep {Path} open: {Error}", _path, ex.Message);
                    CloseLocked();
                    return;
                }
            }

            try
            {
                using var read = _connection.CreateCommand();
                read.CommandText = "SELECT count(*) FROM sqlite_master";
                read.CommandTimeout = 1;
                read.ExecuteScalar();

                using var mode = _connection.CreateCommand();
                mode.CommandText = "PRAGMA journal_mode";
                var isWal = string.Equals(mode.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase);

                using var shrink = _connection.CreateCommand();
                shrink.CommandText = "PRAGMA shrink_memory;";
                shrink.ExecuteNonQuery();

                if (isWal) Volatile.Write(ref _attached, true);
            }
            catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF) is 5 or 6)
            {
                // Busy or locked: a writer holds the file. The next call tries the read again.
            }
            catch (SqliteException ex)
            {
                Logger?.LogWarning("Could not keep {Path} open: {Error}", _path, ex.Message);
                CloseLocked();
            }
        }
    }

    public IDisposable Suspend()
    {
        lock (_gate)
        {
            _suspended++;
            CloseLocked();
        }

        return new Resumer(this);
    }

    private void CloseLocked()
    {
        _connection?.Dispose();
        _connection = null;
        Volatile.Write(ref _attached, false);
    }

    private sealed class Resumer(SqliteKeeper keeper) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lock (keeper._gate) keeper._suspended--;
            }
        }
    }
}

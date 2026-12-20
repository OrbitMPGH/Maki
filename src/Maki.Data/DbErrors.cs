using Microsoft.Data.Sqlite;

namespace Maki.Data;

public static class DbErrors {
    public static bool IsUniqueViolation(Exception e) => e switch {
        DbUpdateException { InnerException: SqliteException { SqliteExtendedErrorCode: 2067 or 1555 } } => true,
        SqliteException { SqliteExtendedErrorCode: 2067 or 1555 } => true,
        _ => false,
    };
    public static bool IsForeignKeyViolation(Exception e) => e switch {
        DbUpdateException { InnerException: SqliteException { SqliteExtendedErrorCode: 787 } } => true,
        SqliteException { SqliteExtendedErrorCode: 787 } => true,
        _ => false,
    };
}

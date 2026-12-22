using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Maki.Metadata;

/// <summary>Lineage and format metadata read from a downloaded recommendation artifact's <c>meta</c> table.</summary>
internal sealed record ArtifactLineageInfo(
    int FormatVersion,
    string? BundleVersion,
    string? TrainingFold,
    string? ReserveSpec,
    DateTime? GeneratedAtUtc);

/// <summary>Checks every downloaded artifact runs before it replaces the live file.</summary>
internal static class ArtifactChecks
{
    /// <summary>
    /// Refuses a file that holds per-user reading tables. The reading-list artifacts are derived from
    /// a working database with one row per user per series read, which sits in the same folder as the
    /// export on the machine that builds them. Refusing it does not undo a publish, but it stops every
    /// install that would otherwise download and keep a copy. Matched by prefix rather than by a list
    /// of names, so a working table nobody remembered to list is caught too.
    /// </summary>
    public static void RefusePerUserTables(SqliteConnection conn, string workingDatabaseOwner)
    {
        using var personal = conn.CreateCommand();
        personal.CommandText =
            """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND (name LIKE 'user\_%' ESCAPE '\' OR name = 'pending_user')
            """;
        if (personal.ExecuteScalar() is long found && found > 0)
        {
            throw new InvalidOperationException(
                $"downloaded file holds per-user reading tables; this is the {workingDatabaseOwner} working "
                + "database, not an export, and it must not be distributed");
        }
    }

    public static void RequireIntegrity(SqliteConnection conn, string what)
    {
        using var check = conn.CreateCommand();
        check.CommandText = "PRAGMA quick_check";
        check.CommandTimeout = 600;
        var result = check.ExecuteScalar()?.ToString();
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"downloaded {what} failed its integrity check ({result})");
        }
    }

    /// <summary>
    /// Refuses an artifact whose geometry/scoring <c>formatVersion</c> exceeds what this build of
    /// Maki supports. Older files without a <c>meta</c> table or without <c>meta.formatVersion</c>
    /// default to format version 1 so already-published artifacts stay readable; query failures or
    /// malformed declared values fail closed.
    /// </summary>
    public static void RequireCompatibleFormat(SqliteConnection conn, int maxSupportedFormatVersion, string what)
    {
        if (!TryReadMetaStrict(conn, "formatVersion", out var raw))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(raw)
            || !int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
            || version < 1)
        {
            throw new InvalidOperationException(
                $"downloaded {what} declares invalid formatVersion '{raw ?? "<null>"}'");
        }

        if (version > maxSupportedFormatVersion)
        {
            throw new InvalidOperationException(
                $"downloaded {what} requires formatVersion {version}, but this build supports up to {maxSupportedFormatVersion}");
        }
    }

    /// <summary>
    /// Refuses an evaluation artifact built with <c>--exclude-reserve</c> (or inheriting a
    /// reserve-excluded upstream item space via <c>tasteReserveSpec</c>). Full-population shipped
    /// artifacts omit those keys or set them to <c>none</c>; query failures or malformed declared
    /// values fail closed.
    /// </summary>
    public static void RefuseReservedBuild(SqliteConnection conn, string what)
    {
        foreach (var key in new[] { "reserveSpec", "tasteReserveSpec" })
        {
            if (!TryReadMetaStrict(conn, key, out var raw))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(raw)
                || !raw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"downloaded {what} declares {key}='{raw?.Trim() ?? "<null>"}' (reserve-excluded or malformed build) and cannot be installed");
            }
        }
    }

    public static bool IsManifestFormatNewer(int? formatVersion, int maxSupportedFormatVersion) =>
        formatVersion is not null && (formatVersion.Value < 1 || formatVersion.Value > maxSupportedFormatVersion);

    public static bool IsManifestReserveLimited(string? reserveSpec) =>
        !string.IsNullOrWhiteSpace(reserveSpec)
        && !reserveSpec.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns true when a reading-list <c>meta.statuses</c> value is absent, blank, or strictly <c>COMPLETED</c>.</summary>
    public static bool IsCompletionOnlyStatuses(string? statuses)
    {
        if (string.IsNullOrWhiteSpace(statuses))
        {
            return true;
        }

        var parts = statuses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 1)
        {
            return false;
        }

        var name = parts[0].Split('=', 2)[0].Trim();
        return name.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase);
    }

    public static ArtifactLineageInfo? ReadLineage(string dbPath)
    {
        if (!File.Exists(dbPath))
        {
            return null;
        }

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            var hasFmt = TryReadMetaStrict(conn, "formatVersion", out var fmtRaw);
            var fmt = hasFmt && int.TryParse(fmtRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1
                ? parsed
                : 1;
            TryReadMetaStrict(conn, "bundleVersion", out var bundle);
            TryReadMetaStrict(conn, "trainingFold", out var fold);
            TryReadMetaStrict(conn, "reserveSpec", out var reserve);
            TryReadMetaStrict(conn, "tasteReserveSpec", out var tasteReserve);
            if ((string.IsNullOrWhiteSpace(reserve) || reserve.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(tasteReserve)
                && !tasteReserve.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                reserve = tasteReserve.Trim();
            }

            TryReadMetaStrict(conn, "generatedAt", out var genRaw);
            DateTime? gen = DateTime.TryParse(
                genRaw, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                ? dt
                : null;
            return new ArtifactLineageInfo(fmt, bundle, fold, reserve, gen);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static bool HasMetaTable(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND LOWER(name) = 'meta'";
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Reads <c>meta.value</c> for <paramref name="key"/> without swallowing SQLite errors.
    /// Returns <see langword="false"/> only when the legacy <c>meta</c> table or the requested key
    /// is genuinely absent. Any schema corruption or I/O error propagates so installers fail closed.
    /// </summary>
    private static bool TryReadMetaStrict(SqliteConnection conn, string key, out string? value)
    {
        if (!HasMetaTable(conn))
        {
            value = null;
            return false;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            value = null;
            return false;
        }

        value = reader.IsDBNull(0) ? null : reader.GetValue(0)?.ToString();
        return true;
    }
}

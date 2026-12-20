namespace Maki.Metadata;

internal sealed record ArtifactLineageInfo(int FormatVersion, string? BundleVersion, string? TrainingFold, string? ReserveSpec, DateTime? GeneratedAtUtc);

internal static class ArtifactChecks {
    public static void RefusePerUserTables(SqliteConnection conn, string workingDatabaseOwner) {
        using var personal = conn.CreateCommand();
        personal.CommandText =
            """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND (name LIKE 'user\_%' ESCAPE '\' OR name = 'pending_user')
            """;
        if (personal.ExecuteScalar() is long found && found > 0)
            throw new InvalidOperationException(
                $"downloaded file holds per-user reading tables; this is the {workingDatabaseOwner} working " + "database, not an export, and it must not be distributed");
    }

    public static void RequireIntegrity(SqliteConnection conn, string what) {
        using var check = conn.CreateCommand();
        check.CommandText = "PRAGMA quick_check";
        check.CommandTimeout = 600;
        var result = check.ExecuteScalar()?.ToString();
        if (!EqI(result, "ok"))
            throw new InvalidOperationException($"downloaded {what} failed its integrity check ({result})");
    }

    public static void RequireCompatibleFormat(SqliteConnection conn, int maxSupportedFormatVersion, string what) {
        if (!TryReadMetaStrict(conn, "formatVersion", out var raw)) return;
        if (Blank(raw)
            || !int.TryParse(raw.Trim(), Integer, Inv, out var version)
            || version < 1)
            throw new InvalidOperationException($"downloaded {what} declares invalid formatVersion '{raw ?? "<null>"}'");
        if (version > maxSupportedFormatVersion)
            throw new InvalidOperationException($"downloaded {what} requires formatVersion {version}, but this build supports up to {maxSupportedFormatVersion}");
    }

    public static void RefuseReservedBuild(SqliteConnection conn, string what) {
        foreach (var key in new[] { "reserveSpec", "tasteReserveSpec" }) {
            if (!TryReadMetaStrict(conn, key, out var raw)) continue;
            if (Blank(raw) || !raw.Trim().Equals("none", OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"downloaded {what} declares {key}='{raw?.Trim() ?? "<null>"}' (reserve-excluded or malformed build) and cannot be installed");
        }
    }

    public static bool IsManifestFormatNewer(int? formatVersion, int maxSupportedFormatVersion) =>
        formatVersion is not null && (formatVersion.Value < 1 || formatVersion.Value > maxSupportedFormatVersion);
    public static bool IsManifestReserveLimited(string? reserveSpec) =>
        !Blank(reserveSpec)
        && !reserveSpec.Trim().Equals("none", OrdinalIgnoreCase);
    public static ArtifactLineageInfo? ReadLineage(string dbPath) {
        if (!File.Exists(dbPath)) return null;
        try {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            var hasFmt = TryReadMetaStrict(conn, "formatVersion", out var fmtRaw);
            var fmt = hasFmt && int.TryParse(fmtRaw, Integer, Inv, out var parsed) && parsed >= 1
                ? parsed
                : 1;
            TryReadMetaStrict(conn, "bundleVersion", out var bundle);
            TryReadMetaStrict(conn, "trainingFold", out var fold);
            TryReadMetaStrict(conn, "reserveSpec", out var reserve);
            TryReadMetaStrict(conn, "tasteReserveSpec", out var tasteReserve);
            if ((Blank(reserve) || reserve.Trim().Equals("none", OrdinalIgnoreCase))
                && !Blank(tasteReserve)
                && !tasteReserve.Trim().Equals("none", OrdinalIgnoreCase))
                reserve = tasteReserve.Trim();
            TryReadMetaStrict(conn, "generatedAt", out var genRaw);
            DateTime? gen = DateTime.TryParse(
                genRaw, Inv,
                AdjustToUniversal | AssumeUniversal, out var dt)
                ? dt
                : null;
            return new ArtifactLineageInfo(fmt, bundle, fold, reserve, gen);
        } catch (SqliteException) { return null; }
    }

    static bool HasMetaTable(SqliteConnection conn) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND LOWER(name) = 'meta'";
        return cmd.ExecuteScalar() is not null;
    }

    static bool TryReadMetaStrict(SqliteConnection conn, string key, out string? value) {
        if (!HasMetaTable(conn)) {
            value = null;
            return false;
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) {
            value = null;
            return false;
        }
        value = reader.IsDBNull(0) ? null : reader.GetValue(0)?.ToString();
        return true;
    }
}

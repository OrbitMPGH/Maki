using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Maki.Data;

/// <summary>
/// Checks whether the database schema matches this build's migrations at startup.
/// On a warm, up-to-date database with no abandoned migration lock, compares applied history
/// against the build-generated <see cref="MakiMigrationsInfo"/> so EF Core's assembly-wide
/// <c>Database.GetMigrations()</c> reflection is skipped.
/// </summary>
public static class StartupMigrations
{
    public sealed record CheckResult(
        IReadOnlyList<string> Applied,
        IReadOnlyList<string> Pending,
        IReadOnlyList<string> NewerThanBuild,
        bool FreshDatabase,
        bool UsedFastPath);

    public static CheckResult Check(DatabaseFacade database, bool abandonedLock) =>
        Check(
            database.GetAppliedMigrations().ToList(),
            abandonedLock,
            () => database.GetMigrations().ToList(),
            MakiMigrationsInfo.AllIds,
            MakiMigrationsInfo.LatestMigrationId);

    internal static CheckResult Check(
        IReadOnlyList<string> applied,
        bool abandonedLock,
        Func<IReadOnlyList<string>> loadAllMigrations,
        IReadOnlyList<string> knownIds,
        string latestMigrationId)
    {
        var freshDatabase = applied.Count == 0;
        if (!freshDatabase && IsWarmUpToDate(applied, abandonedLock, knownIds, latestMigrationId))
        {
            return new CheckResult(applied, [], [], FreshDatabase: false, UsedFastPath: true);
        }

        var allMigrations = loadAllMigrations();
        var pending = allMigrations.Except(applied, StringComparer.OrdinalIgnoreCase).ToList();
        var newer = NewerMigrations(applied, allMigrations);
        return new CheckResult(applied, pending, newer, freshDatabase, UsedFastPath: false);
    }

    internal static bool IsWarmUpToDate(
        IReadOnlyList<string> applied,
        bool abandonedLock,
        IReadOnlyList<string> knownIds,
        string latestMigrationId)
    {
        if (abandonedLock || applied.Count == 0 || knownIds.Count == 0)
        {
            return false;
        }

        if (!string.Equals(applied[^1], latestMigrationId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (applied.Count == knownIds.Count)
        {
            var exact = true;
            for (var i = 0; i < applied.Count; i++)
            {
                if (!string.Equals(applied[i], knownIds[i], StringComparison.OrdinalIgnoreCase))
                {
                    exact = false;
                    break;
                }
            }

            if (exact)
            {
                return true;
            }
        }

        var appliedSet = new HashSet<string>(applied, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < knownIds.Count; i++)
        {
            if (!appliedSet.Contains(knownIds[i]))
            {
                return false;
            }
        }

        for (var i = 0; i < applied.Count; i++)
        {
            if (StringComparer.OrdinalIgnoreCase.Compare(applied[i], latestMigrationId) > 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static List<string> NewerMigrations(IEnumerable<string> applied, IEnumerable<string> known)
    {
        var newest = known.Max(StringComparer.OrdinalIgnoreCase);
        return applied.Where(id => StringComparer.OrdinalIgnoreCase.Compare(id, newest) > 0)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

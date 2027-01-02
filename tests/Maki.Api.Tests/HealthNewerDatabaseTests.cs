using Maki.Api.Services;

namespace Maki.Api.Tests;

public class HealthNewerDatabaseTests
{
    private static readonly string[] Known = ["20260101000000_First", "20260301000000_Second"];

    [Fact]
    public void AMigrationAfterTheNewestKnownOneMeansANewerVersion()
    {
        string[] applied = [.. Known, "20260401000000_Third"];

        Assert.Equal(["20260401000000_Third"], HealthMonitor.NewerMigrations(applied, Known));
    }

    [Fact]
    public void ALeftoverOfADroppedBranchDoesNot()
    {
        string[] applied = [Known[0], "20260201000000_Dropped", Known[1]];

        Assert.Empty(HealthMonitor.NewerMigrations(applied, Known));
    }
}

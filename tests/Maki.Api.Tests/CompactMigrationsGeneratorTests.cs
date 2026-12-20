using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Maki.Api.Tests;

public sealed class CompactMigrationsGeneratorTests
{
    [Fact]
    public void GetRebuildTables_ReturnsEmpty_ForNonRebuildOperations()
    {
        MigrationOperation[] up =
        [
            new CreateTableOperation { Name = "Example" },
            new AddColumnOperation { Table = "Series", Name = "Flag", ClrType = typeof(bool) },
            new CreateIndexOperation { Table = "Series", Name = "IX_Series_Flag", Columns = ["Flag"] },
            new SqlOperation { Sql = "SELECT 1;" },
        ];
        MigrationOperation[] down =
        [
            new DropIndexOperation { Table = "Series", Name = "IX_Series_Flag" },
            new DropTableOperation { Name = "Example" },
        ];

        var tables = SqliteMigrationRebuildDetector.GetRebuildTables(up, down);

        Assert.Empty(tables);
    }

    [Fact]
    public void GetRebuildTables_DetectsAllSqliteRebuildOperationsInUpAndDown()
    {
        MigrationOperation[] up =
        [
            new DropColumnOperation { Table = "T1", Name = "C" },
            new AlterColumnOperation { Table = "T2", Name = "C", ClrType = typeof(string) },
            new AddForeignKeyOperation { Table = "T3", Name = "FK", Columns = ["Id"], PrincipalTable = "P", PrincipalColumns = ["Id"] },
            new DropForeignKeyOperation { Table = "T4", Name = "FK" },
            new AddPrimaryKeyOperation { Table = "T5", Name = "PK", Columns = ["Id"] },
        ];
        MigrationOperation[] down =
        [
            new DropPrimaryKeyOperation { Table = "T6", Name = "PK" },
            new AddUniqueConstraintOperation { Table = "T7", Name = "AK", Columns = ["C"] },
            new DropUniqueConstraintOperation { Table = "T8", Name = "AK" },
            new AddCheckConstraintOperation { Table = "T9", Name = "CK", Sql = "1 = 1" },
            new DropCheckConstraintOperation { Table = "T10", Name = "CK" },
        ];

        var tables = SqliteMigrationRebuildDetector.GetRebuildTables(up, down);

        for (var i = 1; i <= 10; i++)
            Assert.Contains($"T{i}", tables);
    }

    [Fact]
    public void CollectRequiredEntityTypes_IncludesRebuiltTableAndFkPrincipalsOnly()
    {
        var options = new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var db = new MakiDbContext(options);

        var allEntities = db.Model.GetEntityTypes().ToList();
        var required = SqliteMigrationRebuildDetector.CollectRequiredEntityTypes(
            allEntities,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ChapterFiles" });

        var tableNames = required.Select(e => e.GetTableName()).Where(n => n is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("ChapterFiles", tableNames);
        Assert.Contains("Series", tableNames);
        Assert.Contains("RootFolders", tableNames);
        Assert.DoesNotContain("AppConfig", tableNames);
        Assert.True(required.Count < allEntities.Count / 2);
    }
}

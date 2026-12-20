using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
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
            new DropColumnOperation { Table = "Series", Name = "Flag" },
            new DropTableOperation { Name = "Example" },
        ];

        var tables = SqliteMigrationRebuildDetector.GetRebuildTables(up, down);

        Assert.Empty(tables);
    }

    [Fact]
    public void GetRebuildTables_DetectsAllForwardSqliteRebuildAndModelDependentOperations()
    {
        var autoInc = new AddColumnOperation { Table = "T13", Name = "Seq", ClrType = typeof(int) };
        autoInc["Sqlite:Autoincrement"] = true;
        MigrationOperation[] up =
        [
            new DropColumnOperation { Table = "T1", Name = "C" },
            new AlterColumnOperation { Table = "T2", Name = "C", ClrType = typeof(string) },
            new AddForeignKeyOperation { Table = "T3", Name = "FK", Columns = ["Id"], PrincipalTable = "P", PrincipalColumns = ["Id"] },
            new DropForeignKeyOperation { Table = "T4", Name = "FK" },
            new AddPrimaryKeyOperation { Table = "T5", Name = "PK", Columns = ["Id"] },
            new DropPrimaryKeyOperation { Table = "T6", Name = "PK" },
            new AddUniqueConstraintOperation { Table = "T7", Name = "AK", Columns = ["C"] },
            new DropUniqueConstraintOperation { Table = "T8", Name = "AK" },
            new AddCheckConstraintOperation { Table = "T9", Name = "CK", Sql = "1 = 1" },
            new DropCheckConstraintOperation { Table = "T10", Name = "CK" },
            new RenameIndexOperation { Table = "T11", Name = "IX_Old", NewName = "IX_New" },
            new AddColumnOperation { Table = "T12", Name = "Note", ClrType = typeof(string), Comment = "desc" },
            autoInc,
            new AddColumnOperation { Table = "T14", Name = "Calc", ClrType = typeof(int), ComputedColumnSql = "1 + 1" },
        ];

        var tables = SqliteMigrationRebuildDetector.GetRebuildTables(up);

        for (var i = 1; i <= 14; i++)
            Assert.Contains($"T{i}", tables);
    }

    [Fact]
    public void RenameIndex_GeneratesDropAndCreateSql_WhenModelContainsTable()
    {
        var options = new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var db = new MakiDbContext(options);
        var designModel = db.GetService<IDesignTimeModel>().Model;
        var idx = designModel.GetEntityTypes()
            .SelectMany(e => e.GetIndexes())
            .First(i => i.GetDatabaseName() is not null && i.DeclaringEntityType.GetTableName() is not null);
        var table = idx.DeclaringEntityType.GetTableName()!;
        var op = new RenameIndexOperation { Table = table, Name = "IX_Old_Test", NewName = idx.GetDatabaseName()! };

        Assert.Contains(table, SqliteMigrationRebuildDetector.GetRebuildTables([op]));
        var sqlGen = db.GetService<IMigrationsSqlGenerator>();
        var cmds = sqlGen.Generate([op], designModel);
        Assert.Contains(cmds, c => c.CommandText.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(cmds, c => c.CommandText.Contains("CREATE", StringComparison.OrdinalIgnoreCase) && c.CommandText.Contains(idx.GetDatabaseName()!, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RemoveMigrationBlockedException_ExplainsGitFallback()
    {
        var ex = SqliteMigrationRebuildDetector.CreateRemoveMigrationBlockedException();
        Assert.Contains("git", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MakiDbContextModelSnapshot.cs", ex.Message, StringComparison.Ordinal);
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

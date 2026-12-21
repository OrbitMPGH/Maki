using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Maki.Api.Tests;

public class MigrationModelTests
{
    /// <summary>
    /// EF reads a migration's stored model only to rebuild a SQLite table. Anything not known to work
    /// without it counts as needing it. Keep in step with <c>scripts/add-migration.mjs</c>.
    /// </summary>
    private static bool NeedsModel(MigrationOperation operation) => operation switch
    {
        CreateTableOperation or DropTableOperation or RenameTableOperation => false,
        CreateIndexOperation or DropIndexOperation or RenameColumnOperation or SqlOperation => false,
        AddColumnOperation add => add.Comment is not null
            || add.ComputedColumnSql is not null
            || add.DefaultValueSql is not null
            || add.GetAnnotations().Any(a => a.Name.Contains("Autoincrement", StringComparison.Ordinal)),
        _ => true,
    };

    [Fact]
    public void Only_migrations_that_rebuild_a_table_store_the_model()
    {
        using var db = new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options);
        var assembly = db.GetService<IMigrationsAssembly>();

        var missing = new List<string>();
        var bloated = new List<string>();
        foreach (var (id, type) in assembly.Migrations)
        {
            var migration = assembly.CreateMigration(type, db.Database.ProviderName!);
            var stored = migration.TargetModel.GetEntityTypes().Any();
            var needed = migration.UpOperations.Any(NeedsModel);
            if (needed && !stored)
            {
                missing.Add(id);
            }
            else if (!needed && stored)
            {
                bloated.Add(id);
            }
        }

        Assert.True(missing.Count == 0,
            $"These rebuild a table and need the BuildTargetModel that dotnet ef wrote in their .Designer.cs: {string.Join(", ", missing)}");
        Assert.True(bloated.Count == 0,
            $"These store a copy of the schema they never use. Run: node scripts/add-migration.mjs ({string.Join(", ", bloated)})");
    }
}

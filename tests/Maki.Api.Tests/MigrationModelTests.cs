using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Maki.Api.Tests;

public class MigrationModelTests
{
    /// <summary>
    /// EF reads a migration's stored model to rebuild a SQLite table and to type a column that names no
    /// type. Anything not known to work without it counts as needing it. Keep in step with <c>scripts/add-migration.mjs</c>.
    /// </summary>
    private static bool NeedsModel(MigrationOperation operation) => operation switch
    {
        CreateTableOperation create => create.Columns.Any(c => c.ColumnType is null),
        DropTableOperation or RenameTableOperation => false,
        CreateIndexOperation or DropIndexOperation or RenameColumnOperation or SqlOperation => false,
        AddColumnOperation add => add.ColumnType is null
            || add.Comment is not null
            || add.ComputedColumnSql is not null
            || add.DefaultValueSql is not null
            || add.GetAnnotations().Any(a => a.Name.Contains("Autoincrement", StringComparison.Ordinal)),
        _ => true,
    };

    [Fact]
    public void Only_migrations_that_need_the_model_store_it()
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
            $"These need the BuildTargetModel in their .Designer.cs. For the newest migration run: node scripts/add-migration.mjs ({string.Join(", ", missing)})");
        Assert.True(bloated.Count == 0,
            $"These store a copy of the schema they never use. Run: node scripts/add-migration.mjs ({string.Join(", ", bloated)})");
    }
}

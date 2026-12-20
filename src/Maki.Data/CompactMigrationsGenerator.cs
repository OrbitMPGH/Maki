using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;

[assembly: DesignTimeServicesReference("Maki.Data.CompactMigrationsDesignTimeServices, Maki.Data")]

namespace Maki.Data;

/// <summary>
/// Discovered automatically by `dotnet ef` in the migrations assembly to keep generated
/// `*.Designer.cs` files compact while leaving `MakiDbContextModelSnapshot.cs` untouched.
/// </summary>
public sealed class CompactMigrationsDesignTimeServices : IDesignTimeServices
{
    public void ConfigureDesignTimeServices(IServiceCollection serviceCollection)
    {
        serviceCollection.AddSingleton<ICSharpSnapshotGenerator, CompactSnapshotGenerator>();
        serviceCollection.AddSingleton<IMigrationsCodeGenerator, CompactMigrationsGenerator>();
        serviceCollection.AddSingleton<IMigrationsScaffolder, CompactMigrationsScaffolder>();
    }
}

/// <summary>
/// Prevents `dotnet ef migrations remove` from overwriting `MakiDbContextModelSnapshot.cs` with an
/// empty or partial `TargetModel` from a compact historical `.Designer.cs`.
/// </summary>
public sealed class CompactMigrationsScaffolder(MigrationsScaffolderDependencies dependencies)
    : MigrationsScaffolder(dependencies)
{
    public override MigrationFiles RemoveMigration(string projectDir, string? rootNamespace, bool force, string? language, bool dryRun)
        => throw SqliteMigrationRebuildDetector.CreateRemoveMigrationBlockedException();
}

/// <summary>
/// Detects forward SQLite table-rebuild / model-dependent migration operations and computes the
/// minimal closure of entity types required in `BuildTargetModel` for those operations to generate SQL.
/// </summary>
public static class SqliteMigrationRebuildDetector
{
    public static InvalidOperationException CreateRemoveMigrationBlockedException()
        => new("Compact migrations omit full historical BuildTargetModel snapshots, so 'dotnet ef migrations remove' cannot safely regenerate MakiDbContextModelSnapshot.cs. Delete the migration files and restore MakiDbContextModelSnapshot.cs with git instead.");
    public static HashSet<string> GetRebuildTables(IEnumerable<MigrationOperation> upOperations)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Collect(upOperations, tables);
        return tables;
    }

    public static HashSet<string> GetRebuildTables(
        IEnumerable<MigrationOperation> upOperations,
        IEnumerable<MigrationOperation> downOperations)
        => GetRebuildTables(upOperations);

    public static HashSet<IEntityType> CollectRequiredEntityTypes(
        IEnumerable<IEntityType> allEntityTypes,
        IReadOnlySet<string> rebuildTables)
    {
        var required = new HashSet<IEntityType>();
        if (rebuildTables.Count == 0)
            return required;

        var queue = new Queue<IEntityType>();
        foreach (var entityType in allEntityTypes)
        {
            var tableName = entityType.GetTableName();
            if (!string.IsNullOrEmpty(tableName) && rebuildTables.Contains(tableName) && required.Add(entityType))
                queue.Enqueue(entityType);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            if (current.BaseType is { } baseType && required.Add(baseType))
                queue.Enqueue(baseType);

            foreach (var derived in current.GetDerivedTypes())
            {
                if (required.Add(derived))
                    queue.Enqueue(derived);
            }

            foreach (var fk in current.GetForeignKeys())
            {
                if (required.Add(fk.PrincipalEntityType))
                    queue.Enqueue(fk.PrincipalEntityType);
            }

            foreach (var fk in current.GetReferencingForeignKeys())
            {
                if (fk.IsOwnership && required.Add(fk.DeclaringEntityType))
                    queue.Enqueue(fk.DeclaringEntityType);
            }
        }

        return required;
    }

    private static void Collect(IEnumerable<MigrationOperation> operations, HashSet<string> tables)
    {
        foreach (var operation in operations)
        {
            var table = operation switch
            {
                DropColumnOperation op => op.Table,
                AlterColumnOperation op => op.Table,
                RenameIndexOperation op => op.Table,
                AddColumnOperation op when op.Comment is not null || op.ComputedColumnSql is not null || op.FindAnnotation("Sqlite:Autoincrement")?.Value is true => op.Table,
                AddForeignKeyOperation op => op.Table,
                DropForeignKeyOperation op => op.Table,
                AddPrimaryKeyOperation op => op.Table,
                DropPrimaryKeyOperation op => op.Table,
                AddUniqueConstraintOperation op => op.Table,
                DropUniqueConstraintOperation op => op.Table,
                AddCheckConstraintOperation op => op.Table,
                DropCheckConstraintOperation op => op.Table,
                _ => null,
            };

            if (!string.IsNullOrEmpty(table))
                tables.Add(table);
        }
    }
}

/// <summary>
/// Filters `BuildTargetModel` entity emission to rebuilt tables and their FK principals when scoped
/// by <see cref="CompactMigrationsGenerator"/>. Leaves full model snapshot generation untouched.
/// </summary>
public sealed class CompactSnapshotGenerator(CSharpSnapshotGeneratorDependencies dependencies)
    : CSharpSnapshotGenerator(dependencies)
{
    internal static readonly AsyncLocal<IReadOnlySet<string>?> ActiveRebuildTables = new();
    private static readonly AsyncLocal<HashSet<IEntityType>?> ActiveEntityTypes = new();

    protected override void GenerateEntityTypes(
        string modelBuilderName,
        IEnumerable<IEntityType> entityTypes,
        IndentedStringBuilder stringBuilder)
    {
        if (ActiveRebuildTables.Value is not { Count: > 0 } rebuildTables)
        {
            base.GenerateEntityTypes(modelBuilderName, entityTypes, stringBuilder);
            return;
        }

        var all = entityTypes as IList<IEntityType> ?? entityTypes.ToList();
        var required = SqliteMigrationRebuildDetector.CollectRequiredEntityTypes(all, rebuildTables);
        if (required.Count == 0)
        {
            base.GenerateEntityTypes(modelBuilderName, all, stringBuilder);
            return;
        }

        var filtered = all.Where(required.Contains).ToList();
        var previous = ActiveEntityTypes.Value;
        ActiveEntityTypes.Value = required;
        try
        {
            base.GenerateEntityTypes(modelBuilderName, filtered, stringBuilder);
        }
        finally
        {
            ActiveEntityTypes.Value = previous;
        }
    }

    protected override void GenerateEntityTypeNavigations(
        string modelBuilderName,
        IEntityType entityType,
        IndentedStringBuilder stringBuilder)
    {
        if (ActiveEntityTypes.Value is { } included
            && !entityType.GetDeclaredNavigations().Any(n => !n.IsOnDependent && !n.ForeignKey.IsOwnership && IsNavigationIncluded(n, included)))
        {
            return;
        }

        base.GenerateEntityTypeNavigations(modelBuilderName, entityType, stringBuilder);
    }

    protected override void GenerateNavigations(
        string entityTypeBuilderName,
        IEnumerable<INavigation> navigations,
        IndentedStringBuilder stringBuilder)
    {
        if (ActiveEntityTypes.Value is { } included)
            navigations = navigations.Where(n => IsNavigationIncluded(n, included));

        base.GenerateNavigations(entityTypeBuilderName, navigations, stringBuilder);
    }

    private static bool IsNavigationIncluded(INavigation navigation, HashSet<IEntityType> included)
        => included.Contains(navigation.TargetEntityType)
           && included.Contains(navigation.ForeignKey.DeclaringEntityType);
}

/// <summary>
/// Emits a minimal `*.Designer.cs` (attributes only, no `BuildTargetModel`) when a migration has
/// no SQLite table-rebuild operations, and scopes `BuildTargetModel` to rebuilt tables plus their
/// FK principals when a rebuild is present.
/// </summary>
public sealed class CompactMigrationsGenerator(
    MigrationsCodeGeneratorDependencies dependencies,
    CSharpMigrationsGeneratorDependencies csharpDependencies)
    : CSharpMigrationsGenerator(dependencies, csharpDependencies)
{
    private readonly ConcurrentDictionary<string, HashSet<string>> _rebuildTablesByMigration = new(StringComparer.Ordinal);

    public override string GenerateMigration(
        string? migrationNamespace,
        string migrationName,
        IReadOnlyList<MigrationOperation> upOperations,
        IReadOnlyList<MigrationOperation> downOperations)
    {
        // Maki migrations are forward-only (see docs/agent-notes/infra.md); EF Core uses N's TargetModel only for Up().
        _rebuildTablesByMigration[migrationName] = SqliteMigrationRebuildDetector.GetRebuildTables(upOperations);
        return base.GenerateMigration(migrationNamespace, migrationName, upOperations, downOperations);
    }

    public override string GenerateMetadata(
        string? migrationNamespace,
        Type contextType,
        string migrationName,
        string migrationId,
        IModel targetModel)
    {
        if (!_rebuildTablesByMigration.TryGetValue(migrationName, out var rebuildTables))
            return base.GenerateMetadata(migrationNamespace, contextType, migrationName, migrationId, targetModel);

        if (rebuildTables.Count == 0)
            return GenerateCompactMetadata(migrationNamespace, contextType, migrationName, migrationId);

        var previous = CompactSnapshotGenerator.ActiveRebuildTables.Value;
        CompactSnapshotGenerator.ActiveRebuildTables.Value = rebuildTables;
        try
        {
            return base.GenerateMetadata(migrationNamespace, contextType, migrationName, migrationId, targetModel);
        }
        finally
        {
            CompactSnapshotGenerator.ActiveRebuildTables.Value = previous;
        }
    }

    private string GenerateCompactMetadata(
        string? migrationNamespace,
        Type contextType,
        string migrationName,
        string migrationId)
    {
        var code = CSharpDependencies.CSharpHelper;
        var builder = new IndentedStringBuilder();
        builder.AppendLine("// <auto-generated />");

        var namespaces = new SortedSet<string>(StringComparer.Ordinal)
        {
            "Microsoft.EntityFrameworkCore",
            "Microsoft.EntityFrameworkCore.Infrastructure",
            "Microsoft.EntityFrameworkCore.Migrations",
        };
        if (!string.IsNullOrEmpty(contextType.Namespace))
            namespaces.Add(contextType.Namespace);

        foreach (var ns in namespaces)
            builder.Append("using ").Append(ns).AppendLine(";");

        builder
            .AppendLine()
            .AppendLine("#nullable disable")
            .AppendLine();

        if (!string.IsNullOrEmpty(migrationNamespace))
        {
            builder
                .Append("namespace ")
                .AppendLine(code.Namespace(migrationNamespace))
                .AppendLine("{");
            builder.IncrementIndent();
        }

        builder
            .Append("[DbContext(typeof(").Append(code.Reference(contextType)).AppendLine("))]")
            .Append("[Migration(").Append(code.Literal(migrationId)).AppendLine(")]")
            .Append("partial class ").AppendLine(code.Identifier(migrationName))
            .AppendLine("{")
            .AppendLine("}");

        if (!string.IsNullOrEmpty(migrationNamespace))
        {
            builder.DecrementIndent();
            builder.AppendLine("}");
        }

        return builder.ToString();
    }
}

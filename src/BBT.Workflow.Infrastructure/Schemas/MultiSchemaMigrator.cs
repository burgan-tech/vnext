using BBT.Workflow.Runtime;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Schemas;

/// <summary>
/// Migrates a PostgreSQL schema to the latest EF Core migration in an isolated context.
///
/// Each call builds a fresh <see cref="WorkflowDbContext"/> with its own
/// <see cref="DbContextOptions{TContext}"/> so that:
/// <list type="bullet">
///   <item>The migration history table is fully qualified: <c>schema.__Workflow_Migrations</c>.</item>
///   <item>Entity table mappings are schema-qualified via <c>StaticCurrentSchema</c>.</item>
///   <item>No <c>SET search_path</c> is ever issued — safe under PgBouncer.</item>
///   <item>The runtime <see cref="WorkflowDbContext"/> (registered in DI) is never reused,
///         keeping migration and runtime lifecycles fully independent.</item>
/// </list>
/// </summary>
public sealed class MultiSchemaMigrator<TContext>(
    IConfiguration configuration,
    ISchemaNameFormatter schemaNameFormatter,
    ILogger<MultiSchemaMigrator<TContext>> logger,
    ICurrentSchema currentSchema,
    IOptions<SchemaMigrationOptions> options,
    IDomainDatabaseResolver? databaseResolver = null
) : IMultiSchemaMigrator<TContext>
    where TContext : DbContext
{
    /// <inheritdoc />
    public async Task MigrateSchemaAsync(string schema, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(schema))
            throw new ArgumentException("Schema name cannot be null or empty.", nameof(schema));

        var schemaName = schemaNameFormatter.Format(schema);

        logger.LogInformation("Starting migration for schema: {Schema}", schemaName);

        // The current domain's database: a co-hosted domain may have its own (ConnectionStrings:Domains).
        var connectionString = (databaseResolver?.HasDedicatedDatabase() == true ? databaseResolver.ConnectionStringFor() : null)
            ?? configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("Connection string 'Default' is not configured.");

        var optionsBuilder = new DbContextOptionsBuilder<WorkflowDbContext>();
        optionsBuilder
            .UseNpgsql(connectionString, npgsql =>
            {
                // Schema-qualified history table — preserves existing migration records.
                npgsql.MigrationsHistoryTable("__Workflow_Migrations", schemaName);
                // Data migrations over large tables outlive Npgsql's 30 s default (SchemaMigration section).
                npgsql.CommandTimeout(options.Value.CommandTimeoutSeconds);
            })
            // This hand-built context carries no Aether schema-placeholder extension, so its model
            // keeps the schema in its table mappings (one model per schema, unlike the shared
            // runtime model) and EF Core's snapshot-diff check always sees a "mismatch". This is by
            // design — suppress the warning for the isolated migration context.
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        optionsBuilder.ReplaceService<IMigrationsSqlGenerator, MultiSchemaNpgsqlMigrationsSqlGenerator>();

        using (currentSchema.Change(schema))
        {
            await using var ctx = new WorkflowDbContext(optionsBuilder.Options, currentSchema);

            await EnsureSchemaExistsAsync(ctx, schemaName, cancellationToken);

            // MigrateAsync is fully idempotent:
            //   - creates __Workflow_Migrations history table if it does not exist yet
            //   - applies only the migrations not yet recorded in the history table
            //   - no-ops when all migrations are already applied
            // GetPendingMigrationsAsync is intentionally avoided because it issues a SELECT
            // against the history table before MigrateAsync has had a chance to create it,
            // causing a "relation does not exist" error on a brand-new schema.
            await ctx.Database.MigrateAsync(cancellationToken);

            logger.LogInformation("Migration completed for schema: {Schema}", schemaName);
        }
    }

    private static async Task EnsureSchemaExistsAsync(
        DbContext ctx, string schema, CancellationToken cancellationToken)
    {
        await ctx.Database.ExecuteSqlRawAsync(
            $"CREATE SCHEMA IF NOT EXISTS \"{schema}\"", cancellationToken);
    }
}

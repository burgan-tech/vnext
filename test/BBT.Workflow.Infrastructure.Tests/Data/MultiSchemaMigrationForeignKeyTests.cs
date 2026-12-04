using System;
using System.Linq;
using System.Threading.Tasks;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Schemas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Data;

/// <summary>
/// Foreign keys declared inside <c>CreateTable</c> with <c>principalSchema: null</c> (InstanceSecrets,
/// the AI agent tables) must reference the flow schema's own tables. They used to be emitted as
/// <c>REFERENCES "Instances"</c>, resolved through the connection's <c>search_path</c>: an existing
/// schema upgraded by a run with no raw-SQL migration failed with <c>42P01 relation "Instances" does
/// not exist</c> (0.0.107 preprod), and a <c>search_path</c> left behind by another schema's raw SQL
/// (session-level <c>SET</c>, shared server connections under PgBouncer) bound the key to that other
/// schema's table instead.
/// </summary>
public sealed class MultiSchemaMigrationForeignKeyTests : IAsyncLifetime
{
    private const string LastMigrationBefore0107 = "20261109120000_AddInstanceContinuationClaim";

    private PostgreSqlContainer _postgres = null!;
    private string _connectionString = null!;

    async Task IAsyncLifetime.InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("testdb").WithUsername("test").WithPassword("test")
            .Build();
        await _postgres.StartAsync();
        _connectionString = _postgres.GetConnectionString();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _postgres.StopAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public void GeneratedSql_QualifiesEveryForeignKeyPrincipal_WithTheFlowSchema()
    {
        const string schema = "flow-fk-sql";
        using var ctx = CreateContext(schema);
        var assembly = ctx.GetService<IMigrationsAssembly>();
        var generator = ctx.GetService<IMigrationsSqlGenerator>();

        var references = assembly.Migrations.Values
            .Select(type => assembly.CreateMigration(type, ctx.Database.ProviderName!))
            .SelectMany(migration => generator.Generate(migration.UpOperations, ctx.Model))
            .SelectMany(command => command.CommandText.Split('\n'))
            .Where(line => line.Contains("REFERENCES ", StringComparison.Ordinal))
            .ToList();

        references.ShouldNotBeEmpty();
        references.ShouldAllBe(line => line.Contains($"REFERENCES \"{schema}\".", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpgradingAnExistingSchema_OnAFreshConnection_BindsForeignKeysToItsOwnTables()
    {
        const string schema = "flow-fk-upgrade";

        // The schema as 0.0.106 left it.
        await using (var ctx = CreateContext(schema))
        {
            await ctx.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"");
            await ctx.GetService<IMigrator>().MigrateAsync(LastMigrationBefore0107);
        }
        NpgsqlConnection.ClearAllPools();

        // The 0.0.107 run: a new connection whose search_path is the server default.
        await using (var ctx = CreateContext(schema))
            await ctx.Database.MigrateAsync();

        (await CrossSchemaForeignKeyCountAsync()).ShouldBe(0);
        (await ForeignKeyCountAsync(schema, "AgentSessions", "Instances")).ShouldBe(1);
        (await ForeignKeyCountAsync(schema, "InstanceAgentRuns", "Instances")).ShouldBe(1);
        (await ForeignKeyCountAsync(schema, "InstanceAgentDecisions", "InstanceAgentRuns")).ShouldBe(1);
        (await ForeignKeyCountAsync(schema, "InstanceSecrets", "Instances")).ShouldBe(1);
    }

    [Fact]
    public async Task MigratingTwoSchemas_OnOneConnection_KeepsEachSchemasForeignKeysInside()
    {
        // One open connection for both schemas: the first schema's raw SQL must not leave a
        // search_path behind that the second schema's foreign keys resolve through.
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        foreach (var schema in new[] { "flow-fk-a", "flow-fk-b" })
        {
            await using var ctx = CreateContext(schema, connection);
            await ctx.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"");
            await ctx.Database.MigrateAsync();
        }

        (await CrossSchemaForeignKeyCountAsync()).ShouldBe(0);
        (await ForeignKeyCountAsync("flow-fk-b", "InstanceSecrets", "Instances")).ShouldBe(1);
    }

    private Task<long> CrossSchemaForeignKeyCountAsync() => ScalarAsync("""
        select count(*) from pg_constraint c
        join pg_class cc on cc.oid = c.conrelid join pg_namespace cn on cn.oid = cc.relnamespace
        join pg_class pc on pc.oid = c.confrelid join pg_namespace pn on pn.oid = pc.relnamespace
        where c.contype = 'f' and cn.nspname <> pn.nspname
        """);

    private Task<long> ForeignKeyCountAsync(string schema, string table, string principal) => ScalarAsync($"""
        select count(*) from pg_constraint c
        join pg_class cc on cc.oid = c.conrelid join pg_namespace cn on cn.oid = cc.relnamespace
        join pg_class pc on pc.oid = c.confrelid join pg_namespace pn on pn.oid = pc.relnamespace
        where c.contype = 'f' and cn.nspname = '{schema}' and cc.relname = '{table}'
          and pn.nspname = '{schema}' and pc.relname = '{principal}'
        """);

    private async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private WorkflowDbContext CreateContext(string schema, NpgsqlConnection? connection = null)
    {
        // Same shape as MultiSchemaMigrator.MigrateSchemaAsync, keyed by schema as the hosts do.
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>();
        if (connection is null)
            builder.UseNpgsql(_connectionString, n => n.MigrationsHistoryTable("__Workflow_Migrations", schema));
        else
            builder.UseNpgsql(connection, n => n.MigrationsHistoryTable("__Workflow_Migrations", schema));
        var options = builder
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .ReplaceService<IMigrationsSqlGenerator, MultiSchemaNpgsqlMigrationsSqlGenerator>()
            .ReplaceService<IModelCacheKeyFactory, SchemaAwareModelCacheKeyFactory>()
            .Options;
        return new WorkflowDbContext(options, new StaticCurrentSchema(schema));
    }
}

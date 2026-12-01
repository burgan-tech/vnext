using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Data;
using BBT.Workflow.Schemas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// Runs the real migration chain against PostgreSQL the way <see cref="MultiSchemaMigrator{TContext}"/>
/// does: migrate up to the migration before <c>RemovePackageSuffixFromVersions</c>, seed rows that carry
/// the retired <c>-pkg.PKG_VERSION+PKG_NAME</c> suffix, migrate to the latest and assert what the
/// conversion left behind. A system schema (<c>sys_tasks</c>) is used so the body rewrite runs too.
/// </summary>
public sealed class RemovePackageSuffixMigrationTests : IAsyncLifetime
{
    private const string PreviousMigration = "20261109142337_AddInstanceAgentTables";
    private const string Schema = "sys_tasks";

    private PostgreSqlContainer _postgres = null!;
    private string _connectionString = null!;

    async Task IAsyncLifetime.InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:16-alpine")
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
    public async Task Migration_StripsTheSuffix_AndKeepsBuildsOfOneArtifactInTheirOldOrder()
    {
        var component = Guid.NewGuid();
        var mixed = Guid.NewGuid();
        var untouched = Guid.NewGuid();

        await using (var ctx = CreateContext())
        {
            await ctx.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{Schema}\"");
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigration);

            await InsertInstanceAsync(ctx, component, "send-sms", "1.0.0-pkg.1.17.0+core");
            await InsertInstanceAsync(ctx, mixed, "send-mail", "1.0.0-rc.1-pkg.2.0.0+core");
            await InsertInstanceAsync(ctx, untouched, "send-push", "1.2.0");

            // Three builds of 1.0.0 stored out of order (1.9 < 1.17 < 1.18 only numerically), one
            // build of 1.0.1 whose body names package-stamped versions, and a pre-release.
            await InsertDataAsync(ctx, component, "1.0.0-pkg.1.18.0+core", 1, """{"b":"118","task":{"key":"t","version":"1.0.0-pkg.1.17.0+core"}}""");
            await InsertDataAsync(ctx, component, "1.0.0-pkg.1.17.0+core", 1, """{"b":"117"}""");
            await InsertDataAsync(ctx, component, "1.0.0-pkg.1.9.0+core", 1, """{"b":"19"}""");
            await InsertDataAsync(ctx, component, "1.0.1-pkg.1.18.0+core", 1, """{"b":"101","defaultVersion":"2.1.0-pkg.1.0.168","pre":"1.0.0-alpha.1-pkg.1.2.3+a+build.5"}""");
            await InsertDataAsync(ctx, component, "1.0.0-alpha.1-pkg.1.17.0+core+build.9", 1, """{"b":"alpha"}""");

            // Bare rows with a gap in VersionNo beside package rows and a metadata-only row of the
            // same artifact: the final ordinals must not collide while the rows are rewritten.
            await InsertDataAsync(ctx, mixed, "1.0.0", 1, """{"b":"bare1"}""");
            await InsertDataAsync(ctx, mixed, "1.0.0", 3, """{"b":"bare3"}""");
            await InsertDataAsync(ctx, mixed, "1.0.0-pkg.00.01.417+onboarding", 1, """{"b":"417"}""");
            await InsertDataAsync(ctx, mixed, "1.0.0-pkg.00.01.418+onboarding", 1, """{"b":"418"}""");
            await InsertDataAsync(ctx, mixed, "1.0.0+core", 1, """{"b":"meta"}""");
            await InsertDataAsync(ctx, mixed, "2.0.0", 1, """{"b":"200"}""");

            await InsertDataAsync(ctx, untouched, "1.0.0", 1, """{"b":"keep1","note":"1.0.0"}""");
            await InsertDataAsync(ctx, untouched, "1.0.0", 2, """{"b":"keep2"}""");

            await ctx.Database.MigrateAsync();
        }

        await using var verify = CreateContext();

        (await RowsAsync(verify, component)).ShouldBe(new[]
        {
            "1.0.0#1=19", "1.0.0#2=117", "1.0.0#3=118", "1.0.0-alpha.1#1=alpha", "1.0.1#1=101"
        });
        (await RowsAsync(verify, mixed)).ShouldBe(new[]
        {
            "1.0.0#1=bare1", "1.0.0#2=bare3", "1.0.0#3=meta", "1.0.0#4=417", "1.0.0#5=418", "2.0.0#1=200"
        });
        (await RowsAsync(verify, untouched)).ShouldBe(new[] { "1.0.0#1=keep1", "1.0.0#2=keep2" });

        // Versions written inside a stored body are rewritten in a system schema.
        (await ScalarAsync<string>(verify,
            $"SELECT \"Data\"->'task'->>'version' FROM \"{Schema}\".\"InstancesData\" WHERE \"Data\"->>'b' = '118'"))
            .ShouldBe("1.0.0");
        (await ScalarAsync<string>(verify,
            $"SELECT (\"Data\"->>'defaultVersion') || '|' || (\"Data\"->>'pre') FROM \"{Schema}\".\"InstancesData\" WHERE \"Data\"->>'b' = '101'"))
            .ShouldBe("2.1.0|1.0.0-alpha.1");

        var flowVersions = await verify.Instances.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.FlowVersion);
        flowVersions[component].ShouldBe("1.0.0");
        flowVersions[mixed].ShouldBe("1.0.0-rc.1");
        flowVersions[untouched].ShouldBe("1.2.0");

        (await ScalarAsync<long>(verify,
            $"SELECT count(*) FROM \"{Schema}\".\"InstancesData\" WHERE \"Version\" LIKE '%-pkg.%' OR \"Version\" LIKE '%+%' OR \"VersionNo\" < 1 OR \"Data\"::text LIKE '%-pkg.%'"))
            .ShouldBe(0);
    }

    [Fact]
    public async Task Migration_IsIdempotent_WhenReplayed()
    {
        var instance = Guid.NewGuid();
        await using var ctx = CreateContext();
        await ctx.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{Schema}\"");
        await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        await InsertInstanceAsync(ctx, instance, "replay", "1.0.0-pkg.1.0.0+core");
        await InsertDataAsync(ctx, instance, "1.0.0-pkg.1.0.0+core", 1, """{"b":"a"}""");
        await InsertDataAsync(ctx, instance, "1.0.0-pkg.1.0.1+core", 1, """{"b":"b"}""");
        await ctx.Database.MigrateAsync();

        var before = await RowsAsync(ctx, instance);

        var assembly = ctx.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(k => k.EndsWith("_RemovePackageSuffixFromVersions", StringComparison.Ordinal));
        var migration = assembly.CreateMigration(assembly.Migrations[id], ctx.Database.ProviderName!);
        foreach (var command in ctx.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, ctx.Model))
            await ctx.Database.ExecuteSqlRawAsync(command.CommandText.Replace("{", "{{").Replace("}", "}}"));

        before.ShouldBe(new[] { "1.0.0#1=a", "1.0.0#2=b" });
        (await RowsAsync(ctx, instance)).ShouldBe(before);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Task InsertInstanceAsync(WorkflowDbContext ctx, Guid id, string key, string flowVersion) =>
        ctx.Database.ExecuteSqlRawAsync(
            $"INSERT INTO \"{Schema}\".\"Instances\" (\"Id\",\"Key\",\"Flow\",\"FlowVersion\",\"Status\",\"Tags\",\"ExtraProperties\",\"CreatedAt\") " +
            "VALUES ({0}, {1}, 'sys-tasks', {2}, 'A', ARRAY[]::text[], {3}::jsonb, now())",
            id, key, flowVersion, "{}");

    private static Task InsertDataAsync(WorkflowDbContext ctx, Guid instanceId, string version, long versionNo, string json) =>
        ctx.Database.ExecuteSqlRawAsync(
            $"INSERT INTO \"{Schema}\".\"InstancesData\" (\"Id\",\"InstanceId\",\"Version\",\"VersionNo\",\"Data\",\"ETag\",\"EnteredAt\") " +
            "VALUES ({0}, {1}, {2}, {3}, {4}::jsonb, {5}, now())",
            Guid.NewGuid(), instanceId, version, versionNo, json, Guid.NewGuid().ToString("N")[..26]);

    private static async Task<string[]> RowsAsync(WorkflowDbContext ctx, Guid instanceId)
    {
        var rows = new List<string>();
        await using var command = ctx.Database.GetDbConnection().CreateCommand();
        command.CommandText =
            $"SELECT \"Version\" || '#' || \"VersionNo\" || '=' || (\"Data\"->>'b') FROM \"{Schema}\".\"InstancesData\" " +
            $"WHERE \"InstanceId\" = '{instanceId}' ORDER BY \"Version\", \"VersionNo\"";
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    private static async Task<T> ScalarAsync<T>(WorkflowDbContext ctx, string sql)
    {
        await using var command = ctx.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        var value = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(value!, typeof(T))!;
    }

    private WorkflowDbContext CreateContext()
    {
        // Same shape as MultiSchemaMigrator.MigrateSchemaAsync (plus the hosts' schema-aware model key)
        // so the migration SQL is generated by the production schema-aware generator.
        var options = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(_connectionString, npgsql => npgsql.MigrationsHistoryTable("__Workflow_Migrations", Schema))
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .ReplaceService<IMigrationsSqlGenerator, MultiSchemaNpgsqlMigrationsSqlGenerator>()
            .ReplaceService<IModelCacheKeyFactory, SchemaAwareModelCacheKeyFactory>()
            .Options;
        return new WorkflowDbContext(options, new StaticCurrentSchema(Schema));
    }
}

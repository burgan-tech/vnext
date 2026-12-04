using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Data;
using BBT.Workflow.Instances;
using BBT.Workflow.Migrations;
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
/// Runs <c>InstanceDataSequenceAndHeadVersion</c> through the production schema-aware migrator against PostgreSQL:
/// rows seeded under the old line-scoped <c>VersionNo</c> are renumbered per instance in write order, get their numeric
/// version parts, the instance row gets the head's columns from the <c>IsLatest</c> row, the index set is swapped, and
/// a replay changes nothing.
/// </summary>
public sealed class InstanceDataSequenceMigrationTests : IAsyncLifetime
{
    private const string PreviousMigration = "20261109142337_AddInstanceAgentTables";
    private const string Schema = "public";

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
    public async Task Migration_RenumbersInWriteOrder_FillsNumbers_AndCopiesTheHeadOntoTheInstance()
    {
        var instanceId = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var t0 = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);

        await using (var ctx = CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            await InsertInstanceAsync(ctx, instanceId, "renumber");
            await InsertInstanceAsync(ctx, empty, "no-data");

            // Old line-scoped ordinals: 1.0.0 #1, #2, then 1.0.1 #1, then a published older 0.9.0 line (#1) written
            // last, and a same-timestamp tie between a pre-release and its release.
            await InsertOldRowAsync(ctx, instanceId, "1.0.0", 1, t0, isLatest: false);
            await InsertOldRowAsync(ctx, instanceId, "1.0.0", 2, t0.AddSeconds(1), isLatest: false);
            await InsertOldRowAsync(ctx, instanceId, "1.0.1", 1, t0.AddSeconds(2), isLatest: false);
            await InsertOldRowAsync(ctx, instanceId, "2.0.0", 1, t0.AddSeconds(3), isLatest: true);
            await InsertOldRowAsync(ctx, instanceId, "2.0.0-alpha.1", 1, t0.AddSeconds(3), isLatest: false);
            await InsertOldRowAsync(ctx, instanceId, "0.9.0-pkg.1.2.3+core", 1, t0.AddSeconds(4), isLatest: false);
            await InsertOldRowAsync(ctx, instanceId, "free-text", 1, t0.AddSeconds(5), isLatest: false);

            await ctx.Database.MigrateAsync();
        }

        await using var verify = CreateContext();
        var rows = await verify.InstancesData.AsNoTracking()
            .Where(d => d.InstanceId == instanceId).OrderBy(d => d.Sequence).ToListAsync();

        rows.Select(r => r.Version).ShouldBe(
        [
            "1.0.0", "1.0.0", "1.0.1",
            "2.0.0-alpha.1", "2.0.0", // same EnteredAt: the pre-release below its release
            "0.9.0-pkg.1.2.3+core", "free-text"
        ]);
        rows.Select(r => r.Sequence).ShouldBe([1L, 2, 3, 4, 5, 6, 7]);
        rows[5].Major.ShouldBe(0);
        rows[5].Minor.ShouldBe(9);
        rows[5].Patch.ShouldBe(0);
        rows[6].Major.ShouldBeNull();

        var head = await verify.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        head.DataSequence.ShouldBe(5); // the IsLatest row, not the highest sequence
        head.DataMajor.ShouldBe(2);
        head.DataMinor.ShouldBe(0);
        head.DataPatch.ShouldBe(0);

        var none = await verify.Instances.AsNoTracking().SingleAsync(i => i.Id == empty);
        none.DataSequence.ShouldBeNull();
        none.DataMajor.ShouldBeNull();

        var indexes = await ScalarListAsync(verify,
            "SELECT indexname FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'InstancesData' ORDER BY indexname");
        indexes.ShouldContain("UX_InstancesData_Instance_Sequence");
        indexes.ShouldContain("UX_InstancesData_Instance_IsLatest");
        indexes.ShouldContain("IX_InstancesData_Data_Gin");
        indexes.ShouldNotContain("UX_InstancesData_Instance_Version_VersionNo");
        indexes.ShouldNotContain("IX_InstancesData_InstanceId");

        var isLatestDefinition = (await ScalarListAsync(verify,
            "SELECT indexdef FROM pg_indexes WHERE indexname = 'UX_InstancesData_Instance_IsLatest'")).Single();
        isLatestDefinition.ShouldContain("INCLUDE (\"Version\", \"Sequence\", \"ETag\", \"DataHash\", \"EnteredAt\")");
        isLatestDefinition.ShouldContain("WHERE (\"IsLatest\" = true)");
    }

    [Fact]
    public async Task Migration_KeepsTheIsLatestIndex_AndIsANoOpWhenReplayed()
    {
        var instanceId = Guid.NewGuid();
        await using var ctx = CreateContext();
        await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        await InsertInstanceAsync(ctx, instanceId, "replay");
        await InsertOldRowAsync(ctx, instanceId, "1.0.0", 1, DateTime.UtcNow, isLatest: true);
        var oidBefore = (await ScalarListAsync(ctx,
            "SELECT '\"UX_InstancesData_Instance_IsLatest\"'::regclass::oid::text")).Single();

        await ctx.Database.MigrateAsync();
        (await ScalarListAsync(ctx, "SELECT '\"UX_InstancesData_Instance_IsLatest\"'::regclass::oid::text")).Single()
            .ShouldBe(oidBefore);

        // Replay the Up body on the migrated schema: nothing fails, nothing changes.
        var before = await RowsAsync(ctx, instanceId);
        await ReplayUpAsync(ctx);
        (await RowsAsync(ctx, instanceId)).ShouldBe(before);
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.2.3-alpha.1-pkg.1.17.0+account")]
    [InlineData("10.20.30+meta")]
    [InlineData("1.0")]
    [InlineData("1")]
    [InlineData("1.0.0.4")]
    [InlineData("1234567890.0.0")]
    [InlineData("v1.0.0")]
    [InlineData("01.002.3-pkg.00.01.417")]
    public async Task Backfill_parses_exactly_like_the_runtime(string version)
    {
        await using var ctx = CreateContext();
        var row = (await ScalarListAsync(ctx,
            "SELECT coalesce((m)[1], '') || '|' || coalesce((m)[2], '') || '|' || coalesce((m)[3], '') " +
            $"FROM (SELECT regexp_match('{version}', '{InstanceDataSequenceAndHeadVersion.VersionNumbersPattern}') AS m) x")).Single();
        var sql = row.Split('|').Select(p => p.Length == 0 ? (int?)null : int.Parse(p)).ToArray();

        var (major, minor, patch) = InstanceDataVersionNumbers.Parse(version);
        sql.ShouldBe([major, minor, patch]);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Task InsertInstanceAsync(WorkflowDbContext ctx, Guid id, string key) =>
        ctx.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"Instances\" (\"Id\",\"Key\",\"Flow\",\"FlowVersion\",\"Status\",\"Tags\",\"ExtraProperties\",\"CreatedAt\") " +
            "VALUES ({0}, {1}, 'legacy-flow', '1.0.0', 'A', ARRAY[]::text[], {2}::jsonb, now())",
            id, key, "{}");

    private static Task InsertOldRowAsync(
        WorkflowDbContext ctx, Guid instanceId, string version, long versionNo, DateTime enteredAt, bool isLatest) =>
        ctx.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"InstancesData\" (\"Id\",\"InstanceId\",\"Version\",\"VersionNo\",\"IsLatest\",\"ETag\",\"DataHash\",\"Data\",\"EnteredAt\") " +
            "VALUES ({0}, {1}, {2}, {3}, {4}, {5}, 'h', {6}::jsonb, {7})",
            Guid.NewGuid(), instanceId, version, versionNo, isLatest, Ulid.NewUlid().ToString(), "{}", enteredAt);

    private static async Task<List<string>> RowsAsync(WorkflowDbContext ctx, Guid instanceId) =>
        await ScalarListAsync(ctx,
            "SELECT d.\"Version\" || '|' || d.\"Sequence\" || '|' || coalesce(d.\"Major\"::text, '-') || '|' || i.\"DataSequence\" " +
            $"FROM \"InstancesData\" d JOIN \"Instances\" i ON i.\"Id\" = d.\"InstanceId\" WHERE d.\"InstanceId\" = '{instanceId}' ORDER BY d.\"Sequence\"");

    private static async Task ReplayUpAsync(WorkflowDbContext ctx)
    {
        var assembly = ctx.GetService<IMigrationsAssembly>();
        var key = assembly.Migrations.Keys.Single(k => k.EndsWith("_InstanceDataSequenceAndHeadVersion", StringComparison.Ordinal));
        var migration = assembly.CreateMigration(assembly.Migrations[key], ctx.Database.ProviderName!);
        // Executed as plain commands: the backfill's regex quantifiers ({1,9}) are not format placeholders.
        var connection = ctx.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync();
        foreach (var command in ctx.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, ctx.Model))
        {
            await using var dbCommand = connection.CreateCommand();
            dbCommand.CommandText = command.CommandText;
            await dbCommand.ExecuteNonQueryAsync();
        }
    }

    private static async Task<List<string>> ScalarListAsync(WorkflowDbContext ctx, string sql)
    {
        await using var command = ctx.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            values.Add(reader.GetString(0));
        return values;
    }

    private WorkflowDbContext CreateContext()
    {
        // Same shape as MultiSchemaMigrator.MigrateSchemaAsync (see InstanceIncidentsBackfillMigrationTests).
        var options = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(_connectionString, npgsql => npgsql.MigrationsHistoryTable("__Workflow_Migrations", Schema))
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .ReplaceService<IMigrationsSqlGenerator, MultiSchemaNpgsqlMigrationsSqlGenerator>()
            .ReplaceService<IModelCacheKeyFactory, SchemaAwareModelCacheKeyFactory>()
            .Options;
        return new WorkflowDbContext(options, new StaticCurrentSchema(Schema));
    }
}

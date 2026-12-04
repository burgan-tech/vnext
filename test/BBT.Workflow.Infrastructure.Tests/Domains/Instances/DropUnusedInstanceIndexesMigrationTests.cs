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
using Npgsql;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// Verifies <c>DropUnusedInstanceIndexes</c> against PostgreSQL via <see cref="MultiSchemaNpgsqlMigrationsSqlGenerator"/>:
/// all 11 dropped indexes (10 model + 1 physical-only <c>IX_InstancesData_InstanceId</c>) are absent after migrating
/// to latest, the expected 48 physical workflow-table indexes remain, fallback queries still resolve through the
/// surviving indexes in <c>EXPLAIN</c>, and migrating <c>Down</c> restores all 59 physical workflow-table indexes cleanly.
/// </summary>
public sealed class DropUnusedInstanceIndexesMigrationTests : IAsyncLifetime
{
    private const string PreDropMigration = "20261109142337_AddInstanceAgentTables";

    private static readonly string[] DroppedIndexNames =
    [
        "IX_InstancesData_InstanceId",
        "IX_Instances_Active_LastTouched_Id",
        "IX_Instances_LongPollAckToken",
        "IX_Instances_HasActiveIncident",
        "IX_Instances_CurrentState_Status",
        "IX_Instances_Active_Key",
        "IX_InstancesCorrelations_ActiveBlockingSubFlow",
        "IX_InstanceJobs_Active_Flow_CreatedAt",
        "IX_InstanceJobs_Active_Domain_CreatedAt",
        "IX_InstanceAgentToolCalls_InstanceId",
        "IX_InstanceAgentDecisions_InstanceId"
    ];

    private static readonly string[] SurvivingCriticalIndexNames =
    [
        "IX_Instances_Key",
        "IX_Instances_CreatedAt_Id",
        "IX_Instances_HumanTaskV2",
        "IX_Instances_EffectiveState",
        "IX_InstancesCorrelations_ActiveByParent_Covering",
        "IX_InstancesCorrelations_ByParent",
        "UX_InstancesData_Instance_IsLatest",
        "UX_InstancesData_Instance_Version_VersionNo",
        "IX_InstanceTransitions_Instance_StartedAt",
        "IX_InstanceTransitions_CompletedManual",
        "IX_InstanceTransitions_Incomplete",
        "IX_InstanceJobs_Active_Instance_JobName",
        "IX_AgentSessions_OwnerInstanceId"
    ];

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
    public async Task MigrateToLatest_DropsAll11UnusedIndexes_AndKeepsExpectedWorkflowIndexes()
    {
        const string schema = "flow_idx_test";

        await using (var publicCtx = CreateContext("public", ignorePendingModelChanges: false))
        {
            publicCtx.Database.HasPendingModelChanges().ShouldBeFalse();
        }

        await using var ctx = CreateContext(schema);
        await ctx.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"");
        await ctx.Database.MigrateAsync();

        var indexesByTable = await GetIndexesByTableAsync(schema);
        var allIndexes = indexesByTable.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);

        foreach (var dropped in DroppedIndexNames)
        {
            allIndexes.ShouldNotContain(dropped);
        }

        foreach (var surviving in SurvivingCriticalIndexNames)
        {
            allIndexes.ShouldContain(surviving);
        }

        // 48 indexes across the 14 workflow tables, the same number the EF model declares.
        // IX_InstanceJobs_JobId is gone from both: 20251126135848 lost it with DropColumn("JobId"), and
        // this migration removes it from the model (DROP INDEX IF EXISTS).
        allIndexes.ShouldNotContain("IX_InstanceJobs_JobId");
        allIndexes.Count.ShouldBe(48);
        indexesByTable["Instances"].Count.ShouldBe(5);
        indexesByTable["InstancesData"].Count.ShouldBe(4);
        indexesByTable["InstancesCorrelations"].Count.ShouldBe(5);
        indexesByTable["InstanceTransitions"].Count.ShouldBe(5);
        indexesByTable["InstanceJobs"].Count.ShouldBe(2);
        indexesByTable["InstanceAgentToolCalls"].Count.ShouldBe(2);
        indexesByTable["InstanceAgentDecisions"].Count.ShouldBe(2);
    }

    [Fact]
    public async Task FallbackQueries_CanUseSurvivingIndexes()
    {
        const string schema = "flow_idx_explain";

        await using var ctx = CreateContext(schema);
        await ctx.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"");
        await ctx.Database.MigrateAsync();

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();

        await using (var setCmd = new NpgsqlCommand("SET LOCAL enable_seqscan = off", connection, tx))
        {
            await setCmd.ExecuteNonQueryAsync();
        }

        var keyPlan = await ExplainAsync(
            connection,
            tx,
            $"SELECT \"Id\" FROM \"{schema}\".\"Instances\" WHERE \"Status\" = 'A' AND \"Key\" = 'k'");
        keyPlan.ShouldContain("IX_Instances_Key");

        var subflowPlan = await ExplainAsync(
            connection,
            tx,
            $"SELECT 1 FROM \"{schema}\".\"InstancesCorrelations\" WHERE \"ParentInstanceId\" = '00000000-0000-0000-0000-000000000001' AND NOT \"IsCompleted\" AND \"SubFlowType\" = 'S'");
        subflowPlan.ShouldContain("IX_InstancesCorrelations_ActiveByParent_Covering");
        subflowPlan.ShouldContain("Index Only Scan");

        var transitionPlan = await ExplainAsync(
            connection,
            tx,
            $"SELECT \"Id\" FROM \"{schema}\".\"InstanceTransitions\" WHERE \"InstanceId\" = '00000000-0000-0000-0000-000000000001' AND \"FinishedAt\" IS NULL ORDER BY \"StartedAt\" DESC LIMIT 1");
        transitionPlan.ShouldContain("IX_InstanceTransitions_Incomplete");

        await tx.RollbackAsync();
    }

    [Fact]
    public async Task MigrateDown_RestoresAll11Indexes_AndReapplyDropsThem()
    {
        const string schema = "flow_idx_rollback";

        await using var ctx = CreateContext(schema);
        await ctx.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"");
        await ctx.Database.MigrateAsync();

        await ctx.GetService<IMigrator>().MigrateAsync(PreDropMigration);

        var restoredByTable = await GetIndexesByTableAsync(schema);
        var restoredIndexes = restoredByTable.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);
        restoredIndexes.Count.ShouldBe(59);
        foreach (var dropped in DroppedIndexNames)
        {
            restoredIndexes.ShouldContain(dropped);
        }

        await ctx.Database.MigrateAsync();

        var afterReapplyByTable = await GetIndexesByTableAsync(schema);
        var afterReapplyIndexes = afterReapplyByTable.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);
        afterReapplyIndexes.Count.ShouldBe(48);
        foreach (var dropped in DroppedIndexNames)
        {
            afterReapplyIndexes.ShouldNotContain(dropped);
        }
    }

    private async Task<Dictionary<string, List<string>>> GetIndexesByTableAsync(string schema)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT tablename, indexname FROM pg_indexes WHERE schemaname = @schema AND tablename <> '__Workflow_Migrations' ORDER BY tablename, indexname",
            connection);
        cmd.Parameters.AddWithValue("schema", schema);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var table = reader.GetString(0);
            var index = reader.GetString(1);
            if (!result.TryGetValue(table, out var list))
            {
                list = [];
                result[table] = list;
            }
            list.Add(index);
        }

        return result;
    }

    private static async Task<string> ExplainAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string sql)
    {
        await using var cmd = new NpgsqlCommand($"EXPLAIN (FORMAT TEXT) {sql}", connection, tx);
        var lines = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        return string.Join(Environment.NewLine, lines);
    }

    private WorkflowDbContext CreateContext(string schema, bool ignorePendingModelChanges = true)
    {
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(_connectionString, npgsql => npgsql.MigrationsHistoryTable("__Workflow_Migrations", schema));
        if (ignorePendingModelChanges)
            builder.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));

        var options = builder
            .ReplaceService<IMigrationsSqlGenerator, MultiSchemaNpgsqlMigrationsSqlGenerator>()
            .ReplaceService<IModelCacheKeyFactory, SchemaAwareModelCacheKeyFactory>()
            .Options;
        return new WorkflowDbContext(options, new StaticCurrentSchema(schema));
    }
}

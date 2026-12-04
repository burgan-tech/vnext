using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.MultiSchema;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Data;
using BBT.Workflow.Instances;
using BBT.Workflow.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// The instance row's head columns (<c>DataMajor</c>, <c>DataMinor</c>, <c>DataPatch</c>, <c>DataSequence</c>) describe the
/// <c>IsLatest</c> data row on every write path, because the data write service sets them in the statement that inserts
/// the row: start, subflow output mapping and task outputs (<c>AppendAsync</c>), updateData (<c>AppendAsync</c> with
/// <c>touchInstance</c>), the hop flush (<c>WriteBufferAsync</c>) and publish (<c>AppendExplicitAsync</c>, a lower version
/// included). EF never writes them, and the head row is read again only when another writer moved it.
/// </summary>
public sealed class InstanceDataHeadInvariantTests : IAsyncLifetime
{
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

        await using var ctx = CreateContext();
        await ctx.Database.EnsureCreatedAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _postgres.StopAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task Start_append_writes_the_head_columns_with_the_row()
    {
        var seeded = await CreateInstanceAsync();
        await using var ctx = CreateContext();
        var instance = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);

        var row = await CreateService(ctx).AppendAsync(instance, new JsonData("{\"a\":1}"), null, CancellationToken.None);

        row.ShouldNotBeNull();
        (row.Major, row.Minor, row.Patch, row.Sequence).ShouldBe((1, 0, 0, 1L));
        (await HeadAsync(seeded.Id)).ShouldBe((1, 0, 0, 1L));
        await AssertInvariantAsync(seeded.Id);
        instance.DataSequence.ShouldBe(1);
    }

    [Fact]
    public async Task UpdateData_append_writes_the_head_columns_and_ModifiedAt_together()
    {
        var seeded = await CreateInstanceAsync();
        await using var ctx = CreateContext();
        var instance = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);
        var service = CreateService(ctx);
        await service.AppendAsync(instance, new JsonData("{\"a\":1}"), null, CancellationToken.None);

        var row = await service.AppendAsync(
            instance, new JsonData("{\"b\":2}"), VersionStrategy.IncreaseMinor, CancellationToken.None, touchInstance: true);

        row.ShouldNotBeNull();
        (await HeadAsync(seeded.Id)).ShouldBe((1, 1, 0, 2L));
        await AssertInvariantAsync(seeded.Id);
        await using var read = CreateContext();
        (await read.Instances.AsNoTracking().Where(i => i.Id == seeded.Id).Select(i => i.ModifiedAt).SingleAsync())!.Value
            .ShouldBe(row.EnteredAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Hop_flush_writes_the_head_columns_with_the_buffered_row()
    {
        var seeded = await CreateInstanceAsync();
        await using var ctx = CreateContext();
        var instance = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);
        var service = CreateService(ctx);
        await service.AppendAsync(instance, new JsonData("{\"a\":1}"), null, CancellationToken.None);

        instance.EnableDataBuffering();
        await service.AppendAsync(instance, new JsonData("{\"b\":2}"), VersionStrategy.IncreasePatch, CancellationToken.None);
        await service.AppendAsync(instance, new JsonData("{\"c\":3}"), VersionStrategy.IncreasePatch, CancellationToken.None);
        await using var transaction = await ctx.Database.BeginTransactionAsync(); // the hop flush's transaction
        var written = await service.WriteBufferAsync(instance, null, CancellationToken.None);
        await transaction.CommitAsync();

        written.ShouldNotBeNull();
        written.Version.ShouldBe("1.0.1"); // one row per hop, one bump
        (await HeadAsync(seeded.Id)).ShouldBe((1, 0, 1, 2L));
        await AssertInvariantAsync(seeded.Id);
    }

    [Fact]
    public async Task Publish_of_a_lower_version_gets_the_next_sequence_but_leaves_the_head()
    {
        var seeded = await CreateInstanceAsync();
        await using var ctx = CreateContext();
        var instance = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);
        var service = CreateService(ctx);

        await service.AppendExplicitAsync(instance, Guid.NewGuid(), "2.0.0", new JsonData("{\"v\":2}"), CancellationToken.None);
        var lower = await service.AppendExplicitAsync(
            instance, Guid.NewGuid(), "1.0.5", new JsonData("{\"v\":1}"), CancellationToken.None);

        (lower.IsLatest, lower.Sequence, lower.Major, lower.Minor, lower.Patch).ShouldBe((false, 2L, 1, 0, 5));
        (await HeadAsync(seeded.Id)).ShouldBe((2, 0, 0, 1L));
        await AssertInvariantAsync(seeded.Id);
        instance.LatestData!.Version.ShouldBe("2.0.0");

        var higher = await service.AppendExplicitAsync(
            instance, Guid.NewGuid(), "2.1.0", new JsonData("{\"v\":3}"), CancellationToken.None);
        higher.Sequence.ShouldBe(3);
        (await HeadAsync(seeded.Id)).ShouldBe((2, 1, 0, 3L));
        await AssertInvariantAsync(seeded.Id);
    }

    [Fact]
    public async Task A_version_the_numbers_cannot_describe_leaves_them_null()
    {
        var seeded = await CreateInstanceAsync();
        await using var ctx = CreateContext();
        var instance = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);

        var row = await CreateService(ctx).AppendExplicitAsync(
            instance, Guid.NewGuid(), "draft", new JsonData("{\"v\":1}"), CancellationToken.None);

        (row.Major, row.Minor, row.Patch, row.Sequence).ShouldBe((null, null, null, 1L));
        (await HeadAsync(seeded.Id)).ShouldBe((null, null, null, 1L));
        await AssertInvariantAsync(seeded.Id);
    }

    [Fact]
    public async Task A_detached_instance_save_never_writes_the_head_columns()
    {
        // The whole-graph rewrite of a detached aggregate (Set.Update) must not put a stale DataSequence back over a
        // concurrent writer's: the columns are written only by the data INSERT statement.
        var seeded = await CreateInstanceAsync();
        await using (var ctx = CreateContext())
        {
            await CreateService(ctx).AppendAsync(
                Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion), new JsonData("{\"a\":1}"), null, CancellationToken.None);
        }

        Instance stale;
        await using (var ctx = CreateContext())
            stale = await ctx.Instances.AsNoTracking().SingleAsync(i => i.Id == seeded.Id);
        stale.DataSequence.ShouldBe(1);

        await using (var ctx = CreateContext())
        {
            await CreateService(ctx).AppendAsync(
                Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion), new JsonData("{\"b\":2}"),
                VersionStrategy.IncreasePatch, CancellationToken.None);
        }

        await using (var ctx = CreateContext())
        {
            stale.AddTags(["rewritten"]);
            ctx.Instances.Update(stale);
            await ctx.SaveChangesAsync();
        }

        (await HeadAsync(seeded.Id)).ShouldBe((1, 0, 1, 2L));
        await AssertInvariantAsync(seeded.Id);
    }

    [Fact]
    public async Task The_head_row_is_read_again_only_when_another_writer_moved_it()
    {
        var seeded = await CreateInstanceAsync();
        await using var ctx = CreateContext();
        var instance = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);
        var service = CreateService(ctx);
        await service.AppendAsync(instance, new JsonData("{\"a\":1}"), null, CancellationToken.None);

        // Change the head row's body behind the aggregate: a writer that re-read it would carry "tampered".
        await using (var raw = CreateContext())
        {
            await raw.Database.ExecuteSqlRawAsync(
                "UPDATE \"InstancesData\" SET \"Data\" = {0}::jsonb WHERE \"InstanceId\" = {1}",
                "{\"a\":1,\"tampered\":true}", seeded.Id);
        }

        var unmoved = await service.AppendAsync(
            instance, new JsonData("{\"b\":2}"), VersionStrategy.IncreasePatch, CancellationToken.None);
        unmoved!.Data.Json.ShouldNotContain("tampered"); // built on the aggregate's head, no InstancesData read

        await using (var other = CreateContext())
        {
            await CreateService(other).AppendAsync(
                Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion), new JsonData("{\"c\":3}"),
                VersionStrategy.IncreasePatch, CancellationToken.None);
        }

        var moved = await service.AppendAsync(
            instance, new JsonData("{\"d\":4}"), VersionStrategy.IncreasePatch, CancellationToken.None);
        moved!.Data.Json.ShouldContain("\"c\""); // the other writer's row, read by (InstanceId, Sequence)
        moved.Version.ShouldBe("1.0.3");
        moved.Sequence.ShouldBe(4);
        await AssertInvariantAsync(seeded.Id);
    }

    [Fact]
    public async Task The_hop_head_update_is_heap_only_and_updateData_pays_what_its_touch_paid()
    {
        // The head columns carry no index, so the data INSERT's CTE UPDATE of Instances is a HOT update when the page
        // has room: one extra heap tuple version per data write, no index entries. updateData's CTE also stamps
        // ModifiedAt, which feeds the indexed generated LastTouchedAt — not HOT, exactly as its former touch UPDATE.
        var seeded = await CreateInstanceAsync();
        await using var ctx = CreateContext();
        var instance = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);
        var service = CreateService(ctx);
        await service.AppendAsync(instance, new JsonData("{\"a\":1}"), null, CancellationToken.None);

        instance.EnableDataBuffering();
        await service.AppendAsync(instance, new JsonData("{\"b\":2}"), VersionStrategy.IncreasePatch, CancellationToken.None);
        await using (var transaction = await ctx.Database.BeginTransactionAsync())
        {
            var before = await PendingInstanceUpdatesAsync(ctx);
            await service.WriteBufferAsync(instance, null, CancellationToken.None);
            (await PendingInstanceUpdatesAsync(ctx) - before).ShouldBe(new UpdateCounts(1, 1));
            await transaction.CommitAsync();
        }

        await using var touch = CreateContext();
        var touched = Instance.Create(seeded.Id, seeded.Flow, seeded.FlowVersion);
        var touchService = CreateService(touch);
        await using (var transaction = await touch.Database.BeginTransactionAsync())
        {
            var before = await PendingInstanceUpdatesAsync(touch);
            await touchService.AppendAsync(
                touched, new JsonData("{\"c\":3}"), VersionStrategy.IncreaseMinor, CancellationToken.None, touchInstance: true);
            (await PendingInstanceUpdatesAsync(touch) - before).ShouldBe(new UpdateCounts(1, 0));
            await transaction.CommitAsync();
        }

        await AssertInvariantAsync(seeded.Id);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<(int?, int?, int?, long?)> HeadAsync(Guid instanceId)
    {
        await using var ctx = CreateContext();
        var head = await ctx.Instances.AsNoTracking().Where(i => i.Id == instanceId)
            .Select(i => new { i.DataMajor, i.DataMinor, i.DataPatch, i.DataSequence }).SingleAsync();
        return (head.DataMajor, head.DataMinor, head.DataPatch, head.DataSequence);
    }

    /// <summary>The instance row's head columns equal the one <c>IsLatest</c> row's numbers and sequence.</summary>
    private async Task AssertInvariantAsync(Guid instanceId)
    {
        await using var ctx = CreateContext();
        var latest = await ctx.InstancesData.AsNoTracking().SingleAsync(d => d.InstanceId == instanceId && d.IsLatest);
        (await HeadAsync(instanceId)).ShouldBe((latest.Major, latest.Minor, latest.Patch, latest.Sequence));
    }

    private sealed record UpdateCounts(long Updates, long HotUpdates)
    {
        public static UpdateCounts operator -(UpdateCounts after, UpdateCounts before) =>
            new(after.Updates - before.Updates, after.HotUpdates - before.HotUpdates);
    }

    /// <summary>
    /// The backend's not-yet-flushed update counts of the Instances table. They also hold earlier transactions on the
    /// pooled connection, and a backend flushes them only while idle, so a delta inside one transaction is exact.
    /// </summary>
    private static async Task<UpdateCounts> PendingInstanceUpdatesAsync(WorkflowDbContext ctx) =>
        await ctx.Database.SqlQueryRaw<UpdateCounts>(
                "SELECT n_tup_upd AS \"Updates\", n_tup_hot_upd AS \"HotUpdates\" FROM pg_stat_xact_user_tables " +
                "WHERE relname = 'Instances' AND schemaname = 'public'")
            .SingleAsync();

    private async Task<Instance> CreateInstanceAsync()
    {
        await using var ctx = CreateContext();
        var instance = Instance.Create(Guid.NewGuid(), "head-invariant-flow", "1.0.0");
        ctx.Instances.Add(instance);
        await ctx.SaveChangesAsync();
        return instance;
    }

    private WorkflowDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(_connectionString).Options,
            new StaticCurrentSchema("public"));

    private static InstanceDataWriteService CreateService(WorkflowDbContext context) => new(
        new FixedDbContextProvider(context),
        new ServiceCollection().BuildServiceProvider(),
        Substitute.For<IJsonSchemaValidator>(),
        Options.Create(new WorkflowExecutionOptions()),
        NullLogger<InstanceDataWriteService>.Instance);

    private sealed class FixedDbContextProvider(WorkflowDbContext context) : IAetherDbContextProvider<WorkflowDbContext>
    {
        public Task<WorkflowDbContext> GetDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(context);
    }
}

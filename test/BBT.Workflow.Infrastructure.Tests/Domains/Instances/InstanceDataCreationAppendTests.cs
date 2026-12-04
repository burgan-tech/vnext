using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.MultiSchema;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Data;
using BBT.Workflow.Instances;
using BBT.Workflow.Application.Tests.Telemetry;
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
/// Pins <see cref="InstanceDataWriteService.AppendCreatedAsync"/> against a real PostgreSQL: the initial data version
/// of an instance the creation transaction has just inserted is written without the row-lock prologue (the row is not
/// committed, so no other writer can see it and there is no head), with the transaction's timeouts in the same round
/// trip as the INSERT, and it is the same row the locked append writes. Outside its own creation transaction the
/// append falls back to the locked path.
/// </summary>
public sealed class InstanceDataCreationAppendTests : IAsyncLifetime
{
    private const string PipelineSource = "BBT.Workflow.Pipeline";
    private PostgreSqlContainer _postgresContainer = null!;
    private string _connectionString = null!;

    async Task IAsyncLifetime.InitializeAsync()
    {
        _postgresContainer = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("testdb")
            .WithUsername("test")
            .WithPassword("test")
            .Build();

        await _postgresContainer.StartAsync();
        _connectionString = _postgresContainer.GetConnectionString();

        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _postgresContainer.StopAsync();
        await _postgresContainer.DisposeAsync();
    }

    [Fact]
    public async Task Creation_append_skips_the_lock_prologue_and_writes_the_same_row()
    {
        await using var ctx = CreateContext();
        var service = CreateService(ctx);
        var instance = Instance.Create(Guid.NewGuid(), "creation-flow", "1.0.0", "creation-key");

        InstanceData? row;
        using (var spans = new TraceSpanCollector(PipelineSource))
        {
            await using var transaction = await ctx.Database.BeginTransactionAsync();
            ctx.Instances.Add(instance);
            await ctx.SaveChangesAsync();

            row = await service.AppendCreatedAsync(
                instance, new JsonData("{\"amount\":3}"), VersionStrategy.IncreasePatch, workflow: null);

            // The timeouts the prologue would have set ride the INSERT's batch, for the rest of the transaction.
            (await ShowAsync(ctx, "statement_timeout")).ShouldBe("10s");
            (await ShowAsync(ctx, "lock_timeout")).ShouldBe("5s");
            await transaction.CommitAsync();

            spans.Spans.ShouldNotContain(s => s.OperationName == "Db.LockAndReadHead");
            spans.Spans.Count(s => s.OperationName == "Db.InsertInstanceData").ShouldBe(1);
        }

        row.ShouldNotBeNull();
        (row!.Version, row.Sequence, row.IsLatest).ShouldBe(("1.0.0", 1L, true));
        instance.LatestData.ShouldBeSameAs(row);

        await using var verify = CreateContext();
        var stored = await verify.InstancesData.AsNoTracking().SingleAsync(d => d.InstanceId == instance.Id);
        stored.Id.ShouldBe(row.Id);
        stored.IsLatest.ShouldBeTrue();
        stored.Data.Json.Replace(" ", "").ShouldBe("{\"amount\":3}");
        var head = await verify.Instances.AsNoTracking().Where(i => i.Id == instance.Id)
            .Select(i => new { i.DataMajor, i.DataMinor, i.DataPatch, i.DataSequence }).SingleAsync();
        (head.DataMajor, head.DataMinor, head.DataPatch, head.DataSequence).ShouldBe((1, 0, 0, 1L));
    }

    [Fact]
    public async Task Creation_append_rolls_back_with_its_creation_transaction()
    {
        await using var ctx = CreateContext();
        var instance = Instance.Create(Guid.NewGuid(), "creation-flow", "1.0.0", "creation-rollback");

        await using (var transaction = await ctx.Database.BeginTransactionAsync())
        {
            ctx.Instances.Add(instance);
            await ctx.SaveChangesAsync();
            await CreateService(ctx).AppendCreatedAsync(
                instance, new JsonData("{\"a\":1}"), null, workflow: null);
            await transaction.RollbackAsync();
        }

        await using var verify = CreateContext();
        (await verify.InstancesData.AnyAsync(d => d.InstanceId == instance.Id)).ShouldBeFalse();
        (await verify.Instances.AnyAsync(i => i.Id == instance.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task Without_its_creation_transaction_the_append_takes_the_row_lock()
    {
        // A committed instance is visible to other writers: no shortcut.
        var instance = Instance.Create(Guid.NewGuid(), "creation-flow", "1.0.0", "creation-committed");
        await using (var seed = CreateContext())
        {
            seed.Instances.Add(instance);
            await seed.SaveChangesAsync();
        }

        await using var ctx = CreateContext();
        var loaded = Instance.Create(instance.Id, instance.Flow, instance.FlowVersion);
        InstanceData? row;
        using (var spans = new TraceSpanCollector(PipelineSource))
        {
            row = await CreateService(ctx).AppendCreatedAsync(loaded, new JsonData("{\"a\":1}"), null, workflow: null);
            spans.Spans.Count(s => s.OperationName == "Db.LockAndReadHead").ShouldBe(1);
        }

        (row!.Version, row.Sequence).ShouldBe(("1.0.0", 1L));
    }

    [Fact]
    public async Task An_aggregate_that_already_holds_a_data_row_takes_the_row_lock()
    {
        await using var ctx = CreateContext();
        var service = CreateService(ctx);
        var instance = Instance.Create(Guid.NewGuid(), "creation-flow", "1.0.0", "creation-has-head");

        await using var transaction = await ctx.Database.BeginTransactionAsync();
        ctx.Instances.Add(instance);
        await ctx.SaveChangesAsync();
        await service.AppendCreatedAsync(instance, new JsonData("{\"a\":1}"), null, workflow: null);

        InstanceData? second;
        using (var spans = new TraceSpanCollector(PipelineSource))
        {
            second = await service.AppendCreatedAsync(
                instance, new JsonData("{\"b\":2}"), VersionStrategy.IncreaseMinor, workflow: null);
            spans.Spans.Count(s => s.OperationName == "Db.LockAndReadHead").ShouldBe(1);
        }

        await transaction.CommitAsync();
        (second!.Version, second.Sequence).ShouldBe(("1.1.0", 2L));
        second.Data.Json.ShouldContain("\"a\"");
    }

    private static async Task<string> ShowAsync(WorkflowDbContext ctx, string setting) =>
        (await ctx.Database.SqlQueryRaw<string>($"SELECT current_setting('{setting}') AS \"Value\"").ToListAsync())
        .Single();

    private WorkflowDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(_connectionString)
            .Options;

        return new WorkflowDbContext(options, new StaticCurrentSchema("public"));
    }

    private static InstanceDataWriteService CreateService(WorkflowDbContext context) => new(
        new FixedDbContextProvider(context),
        new ServiceCollection().BuildServiceProvider(),
        Substitute.For<IJsonSchemaValidator>(),
        Options.Create(new WorkflowExecutionOptions()),
        NullLogger<InstanceDataWriteService>.Instance);

    private sealed class FixedDbContextProvider(WorkflowDbContext context)
        : IAetherDbContextProvider<WorkflowDbContext>
    {
        public Task<WorkflowDbContext> GetDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(context);
    }
}

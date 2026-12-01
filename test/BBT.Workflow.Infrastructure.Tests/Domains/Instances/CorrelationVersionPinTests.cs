using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Data;
using BBT.Workflow.Instances;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// <see cref="EfCoreInstanceCorrelationRepository.TryPinSubFlowVersionAsync"/> against a real PostgreSQL:
/// the pin is one single-column UPDATE, and the caller's tracked copy, pinned in memory too, is not
/// written a second time by the unit of work's final save.
/// </summary>
[Collection(EfCoreInstanceRepositoryPrepareSpanTests.SpanCollection)]
public sealed class CorrelationVersionPinTests : IAsyncLifetime
{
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
    public async Task A_pinned_tracked_copy_is_not_written_again_by_the_final_save()
    {
        var (instanceId, correlationId) = await SeedAsync();
        var recorder = new Recorder();
        await using var ctx = CreateContext(recorder);
        var parent = await ctx.Instances.Include(i => i.ChildCorrelations).SingleAsync(i => i.Id == instanceId);
        var correlation = parent.ChildCorrelations.Single(c => c.Id == correlationId);

        correlation.PinSubFlowVersion("1.0.3");
        var pinned = await CreateRepository(ctx).TryPinSubFlowVersionAsync(correlationId, "1.0.3");
        await ctx.SaveChangesAsync();

        pinned.ShouldBeTrue();
        var correlationWrites = recorder.Commands.Where(c => c.Contains("\"InstancesCorrelations\"")).ToList();
        correlationWrites.ShouldHaveSingleItem().ShouldContain("\"SubFlowVersion\"");
        ctx.Entry(correlation).State.ShouldBe(EntityState.Unchanged);

        var row = await ReadAsync(correlationId);
        row.SubFlowVersion.ShouldBe("1.0.3");
        row.ModifiedAt!.Value.ShouldBe(correlation.ModifiedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Another_pending_change_of_the_same_correlation_is_still_saved()
    {
        // Only the two pinned columns are accepted; the rest of the tracked copy's changes stay
        // pending and reach the database with the unit of work's save, as before.
        var (instanceId, correlationId) = await SeedAsync();
        await using var ctx = CreateContext();
        var parent = await ctx.Instances.Include(i => i.ChildCorrelations).SingleAsync(i => i.Id == instanceId);
        var correlation = parent.ChildCorrelations.Single(c => c.Id == correlationId);

        correlation.UpdateSubFlowState("child-review", DateTime.UtcNow);
        correlation.PinSubFlowVersion("1.0.3");
        await CreateRepository(ctx).TryPinSubFlowVersionAsync(correlationId, "1.0.3");
        await ctx.SaveChangesAsync();

        var row = await ReadAsync(correlationId);
        row.SubFlowVersion.ShouldBe("1.0.3");
        row.SubFlowCurrentState.ShouldBe("child-review");
    }

    [Fact]
    public async Task Without_a_tracked_copy_the_pin_still_writes_the_row()
    {
        var (_, correlationId) = await SeedAsync();
        await using var ctx = CreateContext();

        var pinned = await CreateRepository(ctx).TryPinSubFlowVersionAsync(correlationId, "1.0.3");

        pinned.ShouldBeTrue();
        (await ReadAsync(correlationId)).SubFlowVersion.ShouldBe("1.0.3");
    }

    [Fact]
    public async Task A_concurrently_settled_correlation_keeps_its_terminal_columns()
    {
        // The reason the pin is a single-column write: a sync child settles the correlation in its own
        // scope while the start call still runs. Neither the pin nor the final save may undo that.
        var (instanceId, correlationId) = await SeedAsync();
        await using var ctx = CreateContext();
        var parent = await ctx.Instances.Include(i => i.ChildCorrelations).SingleAsync(i => i.Id == instanceId);
        var correlation = parent.ChildCorrelations.Single(c => c.Id == correlationId);

        await using (var other = CreateContext())
        {
            var settled = await other.Set<InstanceCorrelation>().SingleAsync(c => c.Id == correlationId);
            settled.ApplyTerminalOutcome(SubItemTerminalOutcome.Completed, DateTime.UtcNow);
            await other.SaveChangesAsync();
        }

        correlation.PinSubFlowVersion("1.0.3");
        await CreateRepository(ctx).TryPinSubFlowVersionAsync(correlationId, "1.0.3");
        await ctx.SaveChangesAsync();

        var row = await ReadAsync(correlationId);
        row.SubFlowVersion.ShouldBe("1.0.3");
        row.IsCompleted.ShouldBeTrue();
        row.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Completed);
    }

    // ---- helpers -------------------------------------------------------------------------------

    private async Task<(Guid InstanceId, Guid CorrelationId)> SeedAsync()
    {
        var instance = Instance.Create(Guid.NewGuid(), "pin-flow", "1.0.0");
        var correlation = InstanceCorrelation.Create(Guid.NewGuid(), instance.Id, "child",
            Guid.NewGuid(), "S", "core", "child-flow", "1.0");
        instance.AddCorrelation(correlation);

        await using var ctx = CreateContext();
        ctx.Instances.Add(instance);
        await ctx.SaveChangesAsync();
        return (instance.Id, correlation.Id);
    }

    private async Task<InstanceCorrelation> ReadAsync(Guid correlationId)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<InstanceCorrelation>().AsNoTracking().SingleAsync(c => c.Id == correlationId);
    }

    private WorkflowDbContext CreateContext(Recorder? recorder = null)
    {
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        if (recorder is not null)
            builder.AddInterceptors(recorder);

        return new WorkflowDbContext(builder.Options, new StaticCurrentSchema("public"));
    }

    private static EfCoreInstanceCorrelationRepository CreateRepository(WorkflowDbContext context) => new(
        new FixedDbContextProvider(context),
        new ServiceCollection().BuildServiceProvider());

    /// <summary>Every write command EF sends, single statements and batches alike.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FixedDbContextProvider(WorkflowDbContext context)
        : IAetherDbContextProvider<WorkflowDbContext>
    {
        public Task<WorkflowDbContext> GetDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(context);
    }
}

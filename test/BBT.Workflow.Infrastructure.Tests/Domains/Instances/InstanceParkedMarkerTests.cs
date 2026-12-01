using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.MultiSchema;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Data;
using BBT.Workflow.DataSink;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Security;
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
/// vnext#1259 — the parked marker (<c>Instances.ParkedAt</c>) against a real PostgreSQL. A SubProcess wake may claim a Busy
/// row only while it carries the marker, so every path that acquires a row (each status compare-and-set, the unfault, the
/// updateData continuation claim, the wake's own claim) must clear it in the statement that acquires; a dropped
/// <c>SetProperty</c> would let a wake run beside the row's owner and no mocked test would notice. The wake's reads (the
/// snapshot and the owed ends) are pinned here too.
/// </summary>
public sealed class InstanceParkedMarkerTests(InstanceParkedMarkerTests.PostgresFixture fixture)
    : IClassFixture<InstanceParkedMarkerTests.PostgresFixture>
{
    private const string Gate = "gate";

    private static readonly TimeSpan ClaimTtl = TimeSpan.FromSeconds(60);

    public sealed class PostgresFixture : IAsyncLifetime
    {
        private PostgreSqlContainer _container = null!;

        public string ConnectionString { get; private set; } = null!;

        async Task IAsyncLifetime.InitializeAsync()
        {
            _container = new PostgreSqlBuilder()
                .WithImage("postgres:16-alpine")
                .WithDatabase("testdb")
                .WithUsername("test")
                .WithPassword("test")
                .Build();

            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();

            await using var context = CreateContext(ConnectionString);
            await context.Database.EnsureCreatedAsync();
        }

        async Task IAsyncLifetime.DisposeAsync()
        {
            await _container.StopAsync();
            await _container.DisposeAsync();
        }
    }

    // ── marking ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task MarkParked_SetsTheMarker_OnABusyRowOnly()
    {
        var busy = await SeedAsync(InstanceStatus.Busy);
        var active = await SeedAsync(InstanceStatus.Active);

        await using (var ctx = CreateContext())
        {
            var repository = CreateRepository(ctx);
            await repository.MarkParkedAsync(busy, DateTime.UtcNow);
            await repository.MarkParkedAsync(active, DateTime.UtcNow);
        }

        (await ReadParkedAtAsync(busy)).ShouldNotBeNull();
        (await ReadParkedAtAsync(active)).ShouldBeNull();
    }

    [Fact]
    public async Task TheMarkerIsBookkeeping_ItNeverMovesModifiedAt()
    {
        var id = await SeedAsync(InstanceStatus.Busy);
        var before = await ReadModifiedAtAsync(id);

        await using (var ctx = CreateContext())
        {
            var repository = CreateRepository(ctx);
            await repository.MarkParkedAsync(id, DateTime.UtcNow);
            await repository.ClearParkedAsync(id);
        }

        (await ReadModifiedAtAsync(id)).ShouldBe(before);
    }

    // ── every acquisition clears it ──────────────────────────────────────────

    [Fact]
    public async Task TheActiveToBusyCas_ClearsTheMarker()
    {
        // An Active row should never carry the marker; if one does (a stale marker left by a tracked save), the
        // acquisition must still not leave it behind on the Busy row it creates.
        var id = await SeedParkedAsync(InstanceStatus.Active);

        await using (var ctx = CreateContext())
        {
            (await CreateRepository(ctx).TryMarkBusyAsync(id)).ShouldBeTrue();
        }

        (await ReadParkedAtAsync(id)).ShouldBeNull();
    }

    [Fact]
    public async Task TheBusyRelease_ClearsTheMarker()
    {
        var id = await SeedParkedAsync(InstanceStatus.Busy);

        await using (var ctx = CreateContext())
        {
            (await CreateRepository(ctx).TryReleaseBusyAsync(id)).ShouldBeTrue();
        }

        (await ReadParkedAtAsync(id)).ShouldBeNull();
    }

    [Fact]
    public async Task TheStateGuardedReserve_ClearsTheMarker_AndFlipsOnlyInTheExpectedState()
    {
        var id = await SeedParkedAsync(InstanceStatus.Active);

        await using (var ctx = CreateContext())
        {
            var repository = CreateRepository(ctx);
            (await repository.TryMarkBusyInStateAsync(id, "elsewhere", effectiveStatus: null)).ShouldBeFalse();
            (await ReadStatusAsync(id)).ShouldBe(InstanceStatus.Active);

            (await repository.TryMarkBusyInStateAsync(id, Gate, effectiveStatus: null)).ShouldBeTrue();
        }

        (await ReadStatusAsync(id)).ShouldBe(InstanceStatus.Busy);
        (await ReadParkedAtAsync(id)).ShouldBeNull();
    }

    [Fact]
    public async Task TheUnfault_ClearsTheMarker_ARowThatFaultedWhileParkedKept()
    {
        var id = await SeedAsync(InstanceStatus.Active);
        await using (var ctx = CreateContext())
        {
            var instance = await ctx.Instances.SingleAsync(i => i.Id == id);
            instance.Fault("test-domain");
            await ctx.SaveChangesAsync();
        }
        await SetParkedAtAsync(id, DateTime.UtcNow);

        await using (var ctx = CreateContext())
        {
            var instance = await ctx.Instances.SingleAsync(i => i.Id == id);
            (await CreateRepository(ctx).TryUnfaultAsync(instance)).ShouldBeTrue();
        }

        (await ReadParkedAtAsync(id)).ShouldBeNull();
    }

    [Fact]
    public async Task TheUpdateDataContinuationClaim_ClearsTheMarker()
    {
        var id = await SeedParkedAsync(InstanceStatus.Busy);

        await using (var ctx = CreateContext())
        {
            (await CreateRepository(ctx).TryClaimContinuationAsync(id, Gate, DateTime.UtcNow, ClaimTtl)).ShouldBeTrue();
        }

        (await ReadParkedAtAsync(id)).ShouldBeNull();
    }

    [Fact]
    public async Task TheTakeoverClear_ClearsTheMarker_SoAWakeClaimAfterItLoses()
    {
        // A cancel/exit/timeout flip or a timer takeover of a parked row (InstanceBusyManager.MarkBusyAsync clears first,
        // then CASes): from the clear on, a SubProcess wake cannot take the row over beside the new owner.
        var id = await SeedParkedAsync(InstanceStatus.Busy);

        await using (var ctx = CreateContext())
        {
            var repository = CreateRepository(ctx);
            await repository.ClearParkedAsync(id);
            (await repository.TryMarkBusyAsync(id)).ShouldBeFalse(); // the takeover's CAS on a Busy row changes nothing
            (await repository.TryClaimParkedAsync(id, Gate, DateTime.UtcNow, ClaimTtl)).ShouldBeFalse();
        }

        (await ReadParkedAtAsync(id)).ShouldBeNull();
        (await ReadStatusAsync(id)).ShouldBe(InstanceStatus.Busy);
    }

    // ── the wake's claim ─────────────────────────────────────────────────────

    [Fact]
    public async Task TheWakeClaim_TakesAParkedRowOnce_AndClearsItsMarker()
    {
        var id = await SeedParkedAsync(InstanceStatus.Busy);
        var now = DateTime.UtcNow;

        await using (var ctx = CreateContext())
        {
            var repository = CreateRepository(ctx);
            (await repository.TryClaimParkedAsync(id, Gate, now, ClaimTtl)).ShouldBeTrue();
            // A second wake re-evaluates the WHERE and finds the marker gone.
            (await repository.TryClaimParkedAsync(id, Gate, now, ClaimTtl)).ShouldBeFalse();
        }

        (await ReadParkedAtAsync(id)).ShouldBeNull();
        (await ReadClaimAsync(id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task TheWakeClaim_NeverTakesABusyRowWithoutTheMarker()
    {
        // A Busy row without the marker is held by a running hop.
        var id = await SeedAsync(InstanceStatus.Busy);

        await using var ctx = CreateContext();
        (await CreateRepository(ctx).TryClaimParkedAsync(id, Gate, DateTime.UtcNow, ClaimTtl)).ShouldBeFalse();
    }

    [Fact]
    public async Task TheWakeClaim_RequiresTheStateItEvaluated()
    {
        var id = await SeedParkedAsync(InstanceStatus.Busy);

        await using var ctx = CreateContext();
        (await CreateRepository(ctx).TryClaimParkedAsync(id, "elsewhere", DateTime.UtcNow, ClaimTtl)).ShouldBeFalse();
        (await ReadParkedAtAsync(id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task TheWakeClaim_StandsAsideForALiveContinuationClaim_AndTakesAnExpiredOne()
    {
        var id = await SeedParkedAsync(InstanceStatus.Busy);
        var now = DateTime.UtcNow;
        await SetClaimAsync(id, now.AddSeconds(-5));

        await using (var ctx = CreateContext())
        {
            (await CreateRepository(ctx).TryClaimParkedAsync(id, Gate, now, ClaimTtl)).ShouldBeFalse();
        }

        await SetClaimAsync(id, now - ClaimTtl - TimeSpan.FromSeconds(1));
        await using (var ctx = CreateContext())
        {
            (await CreateRepository(ctx).TryClaimParkedAsync(id, Gate, now, ClaimTtl)).ShouldBeTrue();
        }
    }

    // ── the wake's reads ─────────────────────────────────────────────────────

    [Fact]
    public async Task TheSnapshot_ReadsTheMarker_AndOnlyAnOpenSubFlowAsAnOwner()
    {
        var parked = await SeedParkedAsync(InstanceStatus.Busy);
        var withSubFlow = await SeedAsync(InstanceStatus.Busy);
        await AddCorrelationAsync(withSubFlow, SubFlowType.SubFlow, completed: false);
        var withSubProcess = await SeedAsync(InstanceStatus.Active);
        await AddCorrelationAsync(withSubProcess, SubFlowType.SubProcess, completed: false);

        await using var ctx = CreateContext();
        var repository = CreateRepository(ctx);

        var a = (await repository.GetSubProcessWakeSnapshotAsync(parked))!;
        a.IsParked.ShouldBeTrue();
        a.HasOpenSubFlow.ShouldBeFalse();
        a.Status.ShouldBe(InstanceStatus.Busy);
        a.CurrentState.ShouldBe(Gate);
        a.FlowVersion.ShouldBe("1.0.0");

        (await repository.GetSubProcessWakeSnapshotAsync(withSubFlow))!.HasOpenSubFlow.ShouldBeTrue();
        (await repository.GetSubProcessWakeSnapshotAsync(withSubProcess))!.HasOpenSubFlow.ShouldBeFalse();
        (await repository.GetSubProcessWakeSnapshotAsync(Guid.NewGuid())).ShouldBeNull();
    }

    [Fact]
    public async Task TheOwedEnds_AreTheClosedUnsettledSubProcessRows_Only()
    {
        var parent = await SeedAsync(InstanceStatus.Busy);
        var owed = await AddCorrelationAsync(parent, SubFlowType.SubProcess, completed: true);
        await AddCorrelationAsync(parent, SubFlowType.SubProcess, completed: true, settled: true);
        await AddCorrelationAsync(parent, SubFlowType.SubProcess, completed: false);
        await AddCorrelationAsync(parent, SubFlowType.SubFlow, completed: true);

        await using var ctx = CreateContext();
        var ends = await new EfCoreInstanceCorrelationRepository(
                new FixedDbContextProvider(ctx), new ServiceCollection().BuildServiceProvider())
            .GetUnsettledEndedSubProcessesAsync(parent);

        ends.Select(e => e.SubFlowInstanceId).ShouldBe([owed]);
    }

    // ── plumbing ─────────────────────────────────────────────────────────────

    private static WorkflowDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new WorkflowDbContext(options, new StaticCurrentSchema("public"));
    }

    private WorkflowDbContext CreateContext() => CreateContext(fixture.ConnectionString);

    private static EfCoreInstanceRepository CreateRepository(WorkflowDbContext context) => new(
        new FixedDbContextProvider(context),
        new ServiceCollection().BuildServiceProvider(),
        Substitute.For<IRuntimeInfoProvider>(),
        Substitute.For<IDataSinkManager>(),
        new StaticCurrentSchema("public"),
        Substitute.For<ISchemaValidator>(),
        Options.Create(new WorkflowExecutionOptions()),
        NullLogger<EfCoreInstanceRepository>.Instance);

    private async Task<Guid> SeedAsync(InstanceStatus status)
    {
        await using var ctx = CreateContext();
        var instance = Instance.Create(Guid.NewGuid(), "test-flow", "1.0.0");
        instance.ChangeState(State.Create(Gate, StateType.Intermediate, StateSubType.None, VersionStrategy.IncreasePatch.Code));
        ctx.Instances.Add(instance);
        await ctx.SaveChangesAsync();

        if (status != InstanceStatus.Active)
        {
            await ctx.Instances.Where(i => i.Id == instance.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.Status, status));
        }

        return instance.Id;
    }

    private async Task<Guid> SeedParkedAsync(InstanceStatus status)
    {
        var id = await SeedAsync(status);
        await SetParkedAtAsync(id, DateTime.UtcNow);
        return id;
    }

    private async Task SetParkedAtAsync(Guid id, DateTime? value)
    {
        await using var ctx = CreateContext();
        await ctx.Instances.Where(i => i.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(i => EF.Property<DateTime?>(i, InstanceParkedMarker.ColumnName), value));
    }

    private async Task SetClaimAsync(Guid id, DateTime? value)
    {
        await using var ctx = CreateContext();
        await ctx.Instances.Where(i => i.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(i => EF.Property<DateTime?>(i, InstanceContinuationClaim.ColumnName), value));
    }

    private async Task<Guid> AddCorrelationAsync(Guid parent, SubFlowType type, bool completed, bool settled = false)
    {
        await using var ctx = CreateContext();
        var child = Guid.NewGuid();
        var correlation = InstanceCorrelation.Create(
            Guid.NewGuid(), parent, Gate, child, type.Code, "test-domain", "child-flow", "1.0.0");
        if (completed)
            correlation.ApplyTerminalOutcome(SubItemTerminalOutcome.Completed, DateTime.UtcNow);
        ctx.Set<InstanceCorrelation>().Add(correlation);
        await ctx.SaveChangesAsync();

        if (settled)
        {
            await ctx.Set<InstanceCorrelation>().Where(c => c.SubFlowInstanceId == child)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.SettledAt, DateTime.UtcNow));
        }

        return child;
    }

    private async Task<DateTime?> ReadParkedAtAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await ctx.Instances.AsNoTracking().Where(i => i.Id == id)
            .Select(i => EF.Property<DateTime?>(i, InstanceParkedMarker.ColumnName)).SingleAsync();
    }

    private async Task<DateTime?> ReadClaimAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await ctx.Instances.AsNoTracking().Where(i => i.Id == id)
            .Select(i => EF.Property<DateTime?>(i, InstanceContinuationClaim.ColumnName)).SingleAsync();
    }

    private async Task<InstanceStatus> ReadStatusAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await ctx.Instances.AsNoTracking().Where(i => i.Id == id).Select(i => i.Status).SingleAsync();
    }

    private async Task<DateTime?> ReadModifiedAtAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await ctx.Instances.AsNoTracking().Where(i => i.Id == id).Select(i => i.ModifiedAt).SingleAsync();
    }

    private sealed class FixedDbContextProvider(WorkflowDbContext context)
        : IAetherDbContextProvider<WorkflowDbContext>
    {
        public Task<WorkflowDbContext> GetDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(context);
    }
}

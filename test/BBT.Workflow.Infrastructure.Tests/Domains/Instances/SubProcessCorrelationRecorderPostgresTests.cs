using System;
using System.Collections.Generic;
using System.Data.Common;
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
using BBT.Workflow.SubFlow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// vnext#1259 — <see cref="SubProcessCorrelationRecorder"/> on a real PostgreSQL with the real repositories, one context
/// standing in for the hop's shared one and another for the child's end delivery: the record is visible to another
/// connection before the child is started; an end that closes it while the start runs survives the pin and the hop's
/// save; a withdrawn record stays gone after the hop's next save; a record an end already closed is kept; a record whose
/// save failed is never written by a later save.
/// </summary>
[Collection(EfCoreInstanceRepositoryPrepareSpanTests.SpanCollection)]
public sealed class SubProcessCorrelationRecorderPostgresTests : IAsyncLifetime
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private PostgreSqlContainer _postgres = null!;
    private string _connectionString = null!;

    async Task IAsyncLifetime.InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("testdb").WithUsername("test").WithPassword("test").Build();
        await _postgres.StartAsync();
        _connectionString = _postgres.GetConnectionString();

        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _services.DisposeAsync();
        await _postgres.StopAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task A_record_is_visible_to_another_connection_before_the_child_is_started()
    {
        var parentId = await SeedParentAsync();
        await using var hop = CreateContext();
        var correlation = NewCorrelation(parentId);

        (await Recorder(hop).RecordAsync(correlation)).IsSuccess.ShouldBeTrue();

        var row = await ReadAsync(correlation.Id);
        row.ShouldNotBeNull();
        row.IsCompleted.ShouldBeFalse();
        row.SubFlowType.ShouldBe(SubFlowType.SubProcess);
        row.SubFlowVersion.ShouldBe("1.0");
    }

    [Fact]
    public async Task An_end_that_closes_the_record_while_the_start_runs_survives_the_pin_and_the_hops_save()
    {
        var parentId = await SeedParentAsync();
        var writes = new WriteRecorder();
        await using var hop = CreateContext(writes);
        var recorder = Recorder(hop);
        var record = (await recorder.RecordAsync(NewCorrelation(parentId))).Value!;

        await CloseAsEndDeliveryAsync(parentId, record.Correlation.SubFlowInstanceId);
        await recorder.PinVersionAsync(record, "1.0.3");
        record.Parent.SetKey("touched-by-the-hop");
        writes.Commands.Clear();
        await hop.SaveChangesAsync();

        var row = (await ReadAsync(record.Correlation.Id))!;
        row.IsCompleted.ShouldBeTrue();
        row.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Completed);
        row.SubFlowVersion.ShouldBe("1.0.3");
        writes.Commands.ShouldNotContain(c => c.Contains("\"InstancesCorrelations\""));
    }

    [Fact]
    public async Task A_withdrawn_record_is_gone_and_the_hops_next_save_does_not_bring_it_back()
    {
        var parentId = await SeedParentAsync();
        var writes = new WriteRecorder();
        await using var hop = CreateContext(writes);
        var recorder = Recorder(hop);
        var record = (await recorder.RecordAsync(NewCorrelation(parentId))).Value!;

        (await recorder.WithdrawAsync(record)).ShouldBe(SubProcessCorrelationWithdrawal.Withdrawn);
        record.Parent.ChildCorrelations.ShouldBeEmpty();
        hop.ChangeTracker.Entries<InstanceCorrelation>().ShouldBeEmpty();

        record.Parent.SetKey("touched-by-the-hop");
        writes.Commands.Clear();
        await hop.SaveChangesAsync();

        (await ReadAsync(record.Correlation.Id)).ShouldBeNull();
        writes.Commands.ShouldNotContain(c => c.Contains("\"InstancesCorrelations\""));
    }

    [Fact]
    public async Task A_record_an_end_already_closed_is_kept_by_the_withdraw()
    {
        var parentId = await SeedParentAsync();
        var writes = new WriteRecorder();
        await using var hop = CreateContext(writes);
        var recorder = Recorder(hop);
        var record = (await recorder.RecordAsync(NewCorrelation(parentId))).Value!;
        await CloseAsEndDeliveryAsync(parentId, record.Correlation.SubFlowInstanceId);

        (await recorder.WithdrawAsync(record)).ShouldBe(SubProcessCorrelationWithdrawal.KeptClosed);

        record.Parent.SetKey("touched-by-the-hop");
        writes.Commands.Clear();
        await hop.SaveChangesAsync();
        var row = (await ReadAsync(record.Correlation.Id))!;
        row.IsCompleted.ShouldBeTrue();
        row.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Completed);
        writes.Commands.ShouldNotContain(c => c.Contains("\"InstancesCorrelations\""));
    }

    [Fact]
    public async Task A_withdraw_never_deletes_another_open_child_of_the_same_parent()
    {
        var parentId = await SeedParentAsync();
        await using var hop = CreateContext();
        var recorder = Recorder(hop);
        var kept = (await recorder.RecordAsync(NewCorrelation(parentId))).Value!;
        var failed = (await recorder.RecordAsync(NewCorrelation(parentId))).Value!;

        (await recorder.WithdrawAsync(failed)).ShouldBe(SubProcessCorrelationWithdrawal.Withdrawn);

        (await ReadAsync(kept.Correlation.Id)).ShouldNotBeNull();
        (await ReadAsync(failed.Correlation.Id)).ShouldBeNull();
        kept.Parent.ChildCorrelations.ShouldHaveSingleItem().Id.ShouldBe(kept.Correlation.Id);
    }

    [Fact]
    public async Task A_record_whose_insert_failed_is_never_written_by_a_later_save()
    {
        var parentId = await SeedParentAsync();
        var writes = new WriteRecorder { FailCorrelationInsertBeforeItRuns = true };
        await using var hop = CreateContext(writes);
        var correlation = NewCorrelation(parentId);

        var result = await Recorder(hop).RecordAsync(correlation);

        result.IsSuccess.ShouldBeFalse();
        writes.FailCorrelationInsertBeforeItRuns = false;
        var parent = await hop.Instances.SingleAsync(i => i.Id == parentId);
        parent.ChildCorrelations.ShouldBeEmpty();
        parent.SetKey("touched-by-the-hop");
        writes.Commands.Clear();
        await hop.SaveChangesAsync();
        (await ReadAsync(correlation.Id)).ShouldBeNull();
        writes.Commands.ShouldNotContain(c => WriteRecorder.IsCorrelationInsert(c));
    }

    [Fact]
    public async Task A_record_written_although_its_save_reported_a_failure_is_taken_back()
    {
        var parentId = await SeedParentAsync();
        var writes = new WriteRecorder { FailCorrelationInsertAfterItRan = true };
        await using var hop = CreateContext(writes);
        var correlation = NewCorrelation(parentId);

        var result = await Recorder(hop).RecordAsync(correlation);

        result.IsSuccess.ShouldBeFalse();
        writes.FailCorrelationInsertAfterItRan = false;
        writes.InsertedThenFailed.ShouldBeTrue("the interceptor must have let the INSERT run before failing the save");
        (await ReadAsync(correlation.Id)).ShouldBeNull();
        await hop.SaveChangesAsync();
        (await ReadAsync(correlation.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task A_record_whose_insert_and_delete_both_failed_is_still_never_written_by_a_later_save()
    {
        // A broken connection fails the save and then the take-back delete: the pending insert still leaves the context.
        var parentId = await SeedParentAsync();
        var writes = new WriteRecorder { FailCorrelationInsertBeforeItRuns = true, FailCorrelationDelete = true };
        await using var hop = CreateContext(writes);
        var correlation = NewCorrelation(parentId);

        var result = await Recorder(hop).RecordAsync(correlation);

        result.IsSuccess.ShouldBeFalse();
        writes.DeleteAttempted.ShouldBeTrue("the take-back must have tried the delete");
        writes.FailCorrelationInsertBeforeItRuns = false;
        writes.FailCorrelationDelete = false;
        hop.ChangeTracker.Entries<InstanceCorrelation>().ShouldBeEmpty();
        var parent = await hop.Instances.SingleAsync(i => i.Id == parentId);
        parent.ChildCorrelations.ShouldBeEmpty();
        parent.SetKey("touched-by-the-hop");
        writes.Commands.Clear();
        await hop.SaveChangesAsync();
        writes.Commands.ShouldNotContain(c => WriteRecorder.IsCorrelationInsert(c));
        (await ReadAsync(correlation.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task A_record_written_although_its_save_failed_and_whose_delete_failed_stays_but_is_never_written_again()
    {
        // The one residue the take-back cannot clean (logged 10293): the row went through and the delete did not. The
        // context still forgets it, so no save writes it a second time.
        var parentId = await SeedParentAsync();
        var writes = new WriteRecorder { FailCorrelationInsertAfterItRan = true, FailCorrelationDelete = true };
        await using var hop = CreateContext(writes);
        var correlation = NewCorrelation(parentId);

        (await Recorder(hop).RecordAsync(correlation)).IsSuccess.ShouldBeFalse();

        writes.FailCorrelationInsertAfterItRan = false;
        writes.FailCorrelationDelete = false;
        hop.ChangeTracker.Entries<InstanceCorrelation>().ShouldBeEmpty();
        var parent = await hop.Instances.SingleAsync(i => i.Id == parentId);
        parent.SetKey("touched-by-the-hop");
        writes.Commands.Clear();
        await hop.SaveChangesAsync();
        writes.Commands.ShouldNotContain(c => c.Contains("\"InstancesCorrelations\""));
        (await ReadAsync(correlation.Id))!.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task The_delete_never_touches_a_blocking_SubFlow_correlation()
    {
        // The withdraw is a SubProcess-only statement: an S child's record is never deleted by it, open or not.
        var parentId = await SeedParentAsync();
        var subFlow = InstanceCorrelation.Create(
            Guid.NewGuid(), parentId, "spawning", Guid.NewGuid(), SubFlowType.SubFlow.Code, "core", "doc", "1.0");
        await using (var seed = CreateContext())
        {
            seed.Set<InstanceCorrelation>().Add(subFlow);
            await seed.SaveChangesAsync();
        }

        await using var hop = CreateContext();
        var deleted = await new EfCoreInstanceCorrelationRepository(new FixedProvider(hop), _services)
            .TryDeleteOpenSubProcessAsync(subFlow.Id);

        deleted.ShouldBeFalse();
        (await ReadAsync(subFlow.Id)).ShouldNotBeNull();
    }

    // ---- helpers -------------------------------------------------------------------------------

    private SubProcessCorrelationRecorder Recorder(WorkflowDbContext context) => new(
        CreateInstanceRepository(context),
        new EfCoreInstanceCorrelationRepository(new FixedProvider(context), _services),
        NullLogger<SubProcessCorrelationRecorder>.Instance);

    private EfCoreInstanceRepository CreateInstanceRepository(WorkflowDbContext context)
    {
        var validator = Substitute.For<ISchemaValidator>();
        validator.ValidateSchemaAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<string>(0));
        validator.ValidateSchemaSync(Arg.Any<string?>()).Returns(call => call.ArgAt<string>(0));
        validator.ValidateTableName(Arg.Any<string?>()).Returns(call => call.ArgAt<string>(0));
        return new EfCoreInstanceRepository(new FixedProvider(context), _services, Substitute.For<IRuntimeInfoProvider>(),
            Substitute.For<IDataSinkManager>(), new StaticCurrentSchema("public"), validator,
            Options.Create(new WorkflowExecutionOptions()), NullLogger<EfCoreInstanceRepository>.Instance);
    }

    private async Task<Guid> SeedParentAsync()
    {
        var parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
        parent.ChangeState(State.Create("spawning", StateType.Intermediate, StateSubType.None, "Patch"));
        await using var context = CreateContext();
        context.Instances.Add(parent);
        await context.SaveChangesAsync();
        return parent.Id;
    }

    private static InstanceCorrelation NewCorrelation(Guid parentId) => InstanceCorrelation.Create(
        Guid.NewGuid(), parentId, "spawning", Guid.NewGuid(), SubFlowType.SubProcess.Code, "partner", "doc", "1.0");

    /// <summary>The child's end, delivered on its own connection while the parent's hop still holds its copy.</summary>
    private async Task CloseAsEndDeliveryAsync(Guid parentId, Guid subInstanceId)
    {
        await using var delivery = CreateContext();
        var parent = await delivery.Instances.Include(i => i.ChildCorrelations).SingleAsync(i => i.Id == parentId);
        parent.CompleteCorrelation(subInstanceId, SubItemTerminalOutcome.Completed).ShouldNotBeNull();
        await delivery.SaveChangesAsync();
    }

    private async Task<InstanceCorrelation?> ReadAsync(Guid correlationId)
    {
        await using var context = CreateContext();
        return await context.Set<InstanceCorrelation>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == correlationId);
    }

    private WorkflowDbContext CreateContext(WriteRecorder? writes = null)
    {
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        if (writes is not null)
            builder.AddInterceptors(writes);
        return new WorkflowDbContext(builder.Options, new StaticCurrentSchema("public"));
    }

    private sealed class FixedProvider(WorkflowDbContext context) : IAetherDbContextProvider<WorkflowDbContext>
    {
        public Task<WorkflowDbContext> GetDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(context);
    }

    /// <summary>Records every write command; can fail the correlation INSERT before or after it ran.</summary>
    private sealed class WriteRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public bool FailCorrelationInsertBeforeItRuns { get; set; }
        public bool FailCorrelationInsertAfterItRan { get; set; }
        public bool FailCorrelationDelete { get; set; }
        public bool InsertedThenFailed { get; private set; }
        public bool DeleteAttempted { get; private set; }

        // The table is schema-qualified (public."InstancesCorrelations"), and EF may batch it with other statements.
        public static bool IsCorrelationInsert(string commandText) =>
            commandText.Contains("INSERT INTO") && commandText.Contains("\"InstancesCorrelations\"");

        private static bool IsCorrelationInsert(DbCommand command) => IsCorrelationInsert(command.CommandText);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Before(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Before(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            After(command);
            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (FailCorrelationInsertAfterItRan && IsCorrelationInsert(command))
                await result.DisposeAsync();
            After(command);
            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        private void Before(DbCommand command)
        {
            if (!command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Commands.Add(command.CommandText);
            if (FailCorrelationInsertBeforeItRuns && IsCorrelationInsert(command))
                throw new InvalidOperationException("injected: the correlation INSERT never reached the database");
            if (FailCorrelationDelete && command.CommandText.Contains("DELETE FROM")
                                      && command.CommandText.Contains("\"InstancesCorrelations\""))
            {
                DeleteAttempted = true;
                throw new InvalidOperationException("injected: the take-back DELETE failed too");
            }
        }

        private void After(DbCommand command)
        {
            if (!FailCorrelationInsertAfterItRan || !IsCorrelationInsert(command))
                return;
            InsertedThenFailed = true;
            throw new InvalidOperationException("injected: the correlation INSERT ran, but the save reported a failure");
        }
    }
}

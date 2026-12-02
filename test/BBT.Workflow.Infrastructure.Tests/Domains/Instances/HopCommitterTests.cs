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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// <see cref="HopCommitter"/> against a real PostgreSQL: a hop's changes — the instance row and its transition
/// record — reach the database in one transaction, the record as one complete INSERT; the Busy→Active release
/// folded into that flush keeps its <c>WHERE Status = Busy</c> guard; and a column another unit of work wrote
/// set-based during the hop survives the flush.
/// </summary>
public sealed class HopCommitterTests(AttributeIndexPostgresFixture fixture) : IAsyncLifetime,
    IClassFixture<AttributeIndexPostgresFixture>
{
    private string _connection = null!;

    public async Task InitializeAsync()
    {
        var database = "hop_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.Postgres.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await command.ExecuteNonQueryAsync();
        }

        _connection = new NpgsqlConnectionStringBuilder(fixture.Postgres.GetConnectionString()) { Database = database }.ConnectionString;
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_hop_is_one_transaction_that_inserts_its_record_once_complete()
    {
        var instanceId = await SeedBusyInstanceAsync();
        var recorder = new Recorder();
        await using var db = CreateContext(recorder);
        var (committer, _, transitions) = CreateCommitter(db);
        var instance = await db.Instances.SingleAsync(i => i.Id == instanceId);

        var record = NewRecord(instanceId);
        await transitions.InsertAsync(record, false);
        instance.ChangeState(State("review"));
        record.Completed(instance.GetCurrentState);
        recorder.Reset();

        await committer.CommitAsync(instance);

        recorder.Commits.ShouldBe(1);
        recorder.Statements.Count(s => Writes(s, "INSERT INTO", "InstanceTransitions")).ShouldBe(1);
        recorder.Statements.ShouldNotContain(s => Writes(s, "UPDATE", "InstanceTransitions"));
        recorder.Statements.Count(s => Writes(s, "UPDATE", "Instances")).ShouldBe(1);

        await using var read = CreateContext();
        var stored = await read.InstanceTransitions.AsNoTracking().SingleAsync(t => t.Id == record.Id);
        stored.ToState.ShouldBe("review");
        stored.FinishedAt.ShouldNotBeNull();
        (await read.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId)).CurrentState.ShouldBe("review");
    }

    [Fact]
    public async Task The_folded_busy_release_commits_in_the_same_transaction_as_the_state()
    {
        var instanceId = await SeedBusyInstanceAsync();
        var recorder = new Recorder();
        await using var db = CreateContext(recorder);
        var (committer, instances, _) = CreateCommitter(db);
        var instance = await db.Instances.SingleAsync(i => i.Id == instanceId);
        instance.ChangeState(State("review"));
        recorder.Reset();

        var flipped = false;
        await committer.CommitAtRestAsync(instance, async ct => flipped = await instances.TryReleaseBusyAsync(instance, ct));

        flipped.ShouldBeTrue();
        recorder.Commits.ShouldBe(1);
        recorder.InTransaction.ShouldAllBe(inside => inside);
        // The CAS wrote the status; the flush's own UPDATE does not write it a second time.
        recorder.Statements.Single(s => Writes(s, "UPDATE", "Instances") && s.Contains("\"CurrentState\""))
            .ShouldNotContain("\"Status\" =");

        await using var read = CreateContext();
        var stored = await read.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        stored.Status.ShouldBe(InstanceStatus.Active);
        stored.CurrentState.ShouldBe("review");
    }

    /// <summary>
    /// The pipeline's shape: the run loaded the instance Active, admission flipped the row Busy in its own unit
    /// of work and the run mirrored Busy in memory — a pending status change. Someone else then settles the row.
    /// The release CAS loses, and the flush that closes the hop must not write the run's Busy over the winner.
    /// </summary>
    [Fact]
    public async Task A_lost_busy_guard_is_detected_and_the_winners_status_is_not_overwritten()
    {
        var instanceId = await SeedInstanceAsync(busy: false);
        await using var db = CreateContext();
        var (committer, instances, _) = CreateCommitter(db);
        var instance = await db.Instances.SingleAsync(i => i.Id == instanceId);

        await using (var admission = CreateContext())
            (await CreateRepository(admission).TryMarkBusyAsync(instanceId)).ShouldBeTrue();
        instance.Busy();
        instance.ChangeState(State("review"));

        await using (var other = CreateContext())
        {
            await other.Instances.Where(i => i.Id == instanceId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InstanceStatus.Faulted));
        }

        var flipped = true;
        await committer.CommitAtRestAsync(instance, async ct => flipped = await instances.TryReleaseBusyAsync(instance, ct));

        flipped.ShouldBeFalse();
        await using var read = CreateContext();
        var stored = await read.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        stored.Status.ShouldBe(InstanceStatus.Faulted);
        stored.CurrentState.ShouldBe("review");
    }

    [Fact]
    public async Task A_column_written_set_based_during_the_hop_is_not_overwritten_by_the_flush()
    {
        var instanceId = await SeedBusyInstanceAsync();
        await using var db = CreateContext();
        var (committer, _, _) = CreateCommitter(db);
        var instance = await db.Instances.SingleAsync(i => i.Id == instanceId);
        instance.ChangeState(State("review"));

        // A child's sub-state notification rewrites the parent's projection while the parent's hop runs.
        await using (var other = CreateContext())
        {
            await CreateRepository(other).SetEffectiveStatusAsync(instanceId, InstanceStatus.Completed);
        }

        await committer.CommitAsync(instance);

        await using var read = CreateContext();
        var stored = await read.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        stored.EffectiveStatus.ShouldBe(InstanceStatus.Completed);
        stored.CurrentState.ShouldBe("review");
    }

    [Fact]
    public async Task The_flush_stamps_modified_at_after_a_set_based_stamp_taken_during_the_hop()
    {
        var instanceId = await SeedBusyInstanceAsync();
        await using var db = CreateContext();
        var (committer, instances, _) = CreateCommitter(db);
        var instance = await db.Instances.SingleAsync(i => i.Id == instanceId);
        instance.ChangeState(State("review"));
        await Task.Delay(20);
        await instances.ArmLongPollAckAsync(instanceId, Guid.NewGuid());
        DateTime armedAt;
        await using (var read = CreateContext())
            armedAt = (await read.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId)).ModifiedAt!.Value;

        await committer.CommitAsync(instance);

        await using var after = CreateContext();
        (await after.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId)).ModifiedAt!.Value
            .ShouldBeGreaterThanOrEqualTo(armedAt);
    }

    [Fact]
    public async Task The_record_is_flushed_for_the_task_journal_only_while_it_is_not_in_the_database()
    {
        var instanceId = await SeedBusyInstanceAsync();
        var recorder = new Recorder();
        await using var db = CreateContext(recorder);
        var (committer, _, transitions) = CreateCommitter(db);
        var instance = await db.Instances.SingleAsync(i => i.Id == instanceId);
        var record = NewRecord(instanceId);
        await transitions.InsertAsync(record, false);
        recorder.Reset();

        await committer.EnsureRecordPersistedAsync(record, instance);
        recorder.Statements.Count(s => Writes(s, "INSERT INTO", "InstanceTransitions")).ShouldBe(1);

        recorder.Reset();
        await committer.EnsureRecordPersistedAsync(record, instance);
        recorder.Statements.ShouldBeEmpty();
    }

    /// <summary>Whether <paramref name="statement"/> is a <paramref name="verb"/> on <paramref name="table"/>, schema-qualified or not.</summary>
    private static bool Writes(string statement, string verb, string table)
        => statement.StartsWith(verb + " ", StringComparison.Ordinal)
           && statement.Split(' ', 4)[verb.Split(' ').Length].EndsWith("\"" + table + "\"", StringComparison.Ordinal);

    private Task<Guid> SeedBusyInstanceAsync() => SeedInstanceAsync(busy: true);

    private async Task<Guid> SeedInstanceAsync(bool busy)
    {
        await using var db = CreateContext();
        var instance = Instance.Create(Guid.NewGuid(), "hop-flow", "1.0.0", "hop-" + Guid.NewGuid().ToString("N"));
        instance.ChangeState(State("draft"));
        if (busy)
            instance.Busy();
        db.Instances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private static State State(string key) => Definitions.State.Create(key, StateType.Intermediate, StateSubType.None, VersionStrategy.IncreaseMinor.Code);

    private static InstanceTransition NewRecord(Guid instanceId) => InstanceTransition.Create(
        Guid.NewGuid(), instanceId, "submit", "draft", TriggerType.Manual, new JsonData("{}"), new JsonData("{}"));

    private WorkflowDbContext CreateContext(Recorder? recorder = null)
    {
        var options = new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(_connection);
        if (recorder != null) options.AddInterceptors(recorder);
        return new WorkflowDbContext(options.Options, new StaticCurrentSchema("public"));
    }

    private static (HopCommitter Committer, EfCoreInstanceRepository Instances, EfCoreInstanceTransitionRepository Transitions)
        CreateCommitter(WorkflowDbContext db)
    {
        var instances = CreateRepository(db);
        var transitions = new EfCoreInstanceTransitionRepository(
            new FixedProvider(db), new ServiceCollection().BuildServiceProvider(), Substitute.For<IDataSinkManager>());
        return (new HopCommitter(new FixedProvider(db), instances), instances, transitions);
    }

    private static EfCoreInstanceRepository CreateRepository(WorkflowDbContext db) => new(
        new FixedProvider(db),
        new ServiceCollection().BuildServiceProvider(),
        Substitute.For<IRuntimeInfoProvider>(),
        Substitute.For<IDataSinkManager>(),
        new StaticCurrentSchema("public"),
        Substitute.For<ISchemaValidator>(),
        Options.Create(new WorkflowExecutionOptions()),
        NullLogger<EfCoreInstanceRepository>.Instance);

    private sealed class FixedProvider(WorkflowDbContext context) : IAetherDbContextProvider<WorkflowDbContext>
    {
        public Task<WorkflowDbContext> GetDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(context);
    }

    /// <summary>The statements EF sends (a batch split into its statements), whether each ran in a transaction, and the commits.</summary>
    private sealed class Recorder : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public List<string> Statements { get; } = [];
        public List<bool> InTransaction { get; } = [];
        public int Commits { get; private set; }

        public void Reset()
        {
            Statements.Clear();
            InTransaction.Clear();
            Commits = 0;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Commits++;
            return Task.CompletedTask;
        }

        private void Record(DbCommand command)
        {
            foreach (var statement in command.CommandText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (statement.StartsWith("SELECT", StringComparison.Ordinal))
                    continue;
                Statements.Add(statement);
                InTransaction.Add(command.Transaction is not null);
            }
        }
    }
}

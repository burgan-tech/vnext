using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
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
/// <see cref="HopCommitter"/> against a real PostgreSQL: a hop's changes — the instance row, its transition
/// record, its task journal and its data as one version — reach the database in one transaction, the record as one
/// complete INSERT; the head check runs under the row lock inside that transaction; the Busy→Active release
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

        await committer.CommitAsync(instance, Flow);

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
        await committer.CommitAtRestAsync(instance, Flow, async ct => flipped = await instances.TryReleaseBusyAsync(instance, ct));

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
        await committer.CommitAtRestAsync(instance, Flow, async ct => flipped = await instances.TryReleaseBusyAsync(instance, ct));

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

        await committer.CommitAsync(instance, Flow);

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

        await committer.CommitAsync(instance, Flow);

        await using var after = CreateContext();
        (await after.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId)).ModifiedAt!.Value
            .ShouldBeGreaterThanOrEqualTo(armedAt);
    }

    /// <summary>
    /// D2: a hop with N tasks writes ONE data version (the merged result, ONE version bump — no gaps) and one
    /// journal row per task, with the instance and its transition record, in one transaction.
    /// Nothing reached the database before the flush.
    /// </summary>
    [Fact]
    public async Task A_hop_with_three_tasks_writes_one_data_version_and_three_journal_rows_in_one_transaction()
    {
        var instanceId = await SeedBusyInstanceAsync(initialData: """{"start":true}""");
        var recorder = new Recorder();
        await using var db = CreateContext(recorder);
        var (committer, _, transitions) = CreateCommitter(db);
        var writer = CreateWriter(db);
        var instance = await LoadHopInstanceAsync(db, instanceId);
        var record = NewRecord(instanceId);
        await transitions.InsertAsync(record, false);

        for (var i = 1; i <= 3; i++)
        {
            await writer.AppendAsync(instance, new JsonData($$"""{"task{{i}}":{{i}}}"""), VersionStrategy.IncreasePatch, workflow: Flow);
            instance.TaskJournal!.Stage(CompletedTask(record.Id, $"task-{i}", i), existsInDatabase: false);
        }

        // The tasks' merged output is visible in the hop, and nothing has been written yet.
        JsonDocument.Parse(instance.LatestData!.Data.Json).RootElement.GetProperty("task3").GetInt32().ShouldBe(3);
        (await CountAsync<InstanceData>(instanceId)).ShouldBe(1);
        recorder.Reset();

        instance.ChangeState(State("review"));
        record.Completed(instance.GetCurrentState);
        await committer.CommitAsync(instance, Flow);

        recorder.Commits.ShouldBe(1);
        recorder.InTransaction.ShouldAllBe(inside => inside);
        await using var read = CreateContext();
        var rows = await read.InstancesData.AsNoTracking().Where(d => d.InstanceId == instanceId).ToListAsync();
        rows.Count.ShouldBe(2);
        var latest = rows.Single(d => d.IsLatest);
        latest.Version.ShouldBe("1.0.1");
        JsonDocument.Parse(latest.Data.Json).RootElement.GetProperty("task2").GetInt32().ShouldBe(2);
        JsonDocument.Parse(latest.Data.Json).RootElement.GetProperty("start").GetBoolean().ShouldBeTrue();
        (await read.InstanceTasks.AsNoTracking().CountAsync(t => t.TransitionId == record.Id)).ShouldBe(3);
        (await read.InstanceTransitions.AsNoTracking().SingleAsync(t => t.Id == record.Id)).ToState.ShouldBe("review");

        // Taken into the aggregate after the commit: the written row is the latest, buffer and journal are empty.
        instance.LatestData!.Id.ShouldBe(latest.Id);
        instance.DataBuffer!.HasPendingChanges.ShouldBeFalse();
        instance.TaskJournal!.HasPending.ShouldBeFalse();
    }

    /// <summary>
    /// The head check runs under the instance row lock inside the flush: a version a concurrent updateData wrote
    /// after the hop loaded its data is detected and kept — the hop's delta lands on top of it, never over it.
    /// </summary>
    [Fact]
    public async Task A_head_written_concurrently_during_the_hop_is_kept_and_the_hop_lands_on_top_of_it()
    {
        var instanceId = await SeedBusyInstanceAsync(initialData: """{"amount":1}""");
        await using var db = CreateContext();
        var (committer, _, _) = CreateCommitter(db);
        var instance = await LoadHopInstanceAsync(db, instanceId);
        await CreateWriter(db).AppendAsync(instance, new JsonData("""{"task":"done"}"""), VersionStrategy.IncreasePatch, workflow: Flow);

        await using (var other = CreateContext())
        {
            var concurrent = await other.Instances.Include(i => i.DataList).SingleAsync(i => i.Id == instanceId);
            await CreateWriter(other).AppendAsync(concurrent, new JsonData("""{"amount":2}"""), VersionStrategy.IncreasePatch, workflow: Flow);
        }

        await committer.CommitAsync(instance, Flow);

        await using var read = CreateContext();
        var latest = await read.InstancesData.AsNoTracking().SingleAsync(d => d.InstanceId == instanceId && d.IsLatest);
        var content = JsonDocument.Parse(latest.Data.Json).RootElement;
        content.GetProperty("amount").GetInt32().ShouldBe(2);
        content.GetProperty("task").GetString().ShouldBe("done");
        latest.Version.ShouldBe("1.0.2");
        (await read.InstancesData.AsNoTracking().CountAsync(d => d.InstanceId == instanceId)).ShouldBe(3);
    }

    /// <summary>
    /// The parked-gate recheck reads two signals the data writer leaves behind under the row lock, at no extra command:
    /// the hop's flush records that it merged onto a head that moved during the hop, and a direct append (updateData)
    /// records the state the instance row was in at its write — the committed state, not the one it was loaded in.
    /// </summary>
    [Fact]
    public async Task The_writer_records_a_moved_head_at_the_flush_and_the_committed_state_at_a_direct_append()
    {
        var instanceId = await SeedBusyInstanceAsync(initialData: """{"amount":1}""");
        await using var db = CreateContext();
        var (committer, _, _) = CreateCommitter(db);
        var hop = await LoadHopInstanceAsync(db, instanceId);
        await CreateWriter(db).AppendAsync(hop, new JsonData("""{"task":"done"}"""), VersionStrategy.IncreasePatch, workflow: Flow);

        // An updateData loaded in "draft"; a chain then commits "gate" before the updateData writes its data.
        await using var other = CreateContext();
        var updateData = await other.Instances.Include(i => i.DataList).SingleAsync(i => i.Id == instanceId);
        await using (var chain = CreateContext())
        {
            await chain.Instances.Where(i => i.Id == instanceId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.CurrentState, "gate"));
        }
        await CreateWriter(other).AppendAsync(updateData, new JsonData("""{"stamp":true}"""), VersionStrategy.IncreasePatch, workflow: Flow);

        updateData.CurrentState.ShouldBe("draft");
        updateData.StateAtLastDataWrite.ShouldBe("gate");

        await committer.CommitAsync(hop, Flow);
        hop.DataBuffer!.FlushedOntoMovedHead.ShouldBeTrue();

        // The next flush describes itself only: nothing moved under it.
        await CreateWriter(db).AppendAsync(hop, new JsonData("""{"task":"again"}"""), VersionStrategy.IncreasePatch, workflow: Flow);
        await committer.CommitAsync(hop, Flow);
        hop.DataBuffer!.FlushedOntoMovedHead.ShouldBeFalse();
    }

    /// <summary>
    /// The row lock is held by the flush transaction: a concurrent updateData that arrives while the flush is
    /// open waits for its commit and then writes on top of the hop's version.
    /// </summary>
    [Fact]
    public async Task A_concurrent_writer_waits_for_the_flush_and_lands_after_it()
    {
        var instanceId = await SeedBusyInstanceAsync(initialData: """{"amount":1}""");
        await using var db = CreateContext();
        var (committer, instances, _) = CreateCommitter(db);
        var instance = await LoadHopInstanceAsync(db, instanceId);
        await CreateWriter(db).AppendAsync(instance, new JsonData("""{"task":"done"}"""), VersionStrategy.IncreasePatch, workflow: Flow);

        Task? concurrentWrite = null;
        await committer.CommitAtRestAsync(instance, Flow, async ct =>
        {
            await instances.TryReleaseBusyAsync(instance, ct);
            concurrentWrite = Task.Run(async () =>
            {
                await using var other = CreateContext();
                var concurrent = await other.Instances.Include(i => i.DataList).SingleAsync(i => i.Id == instanceId);
                await CreateWriter(other).AppendAsync(concurrent, new JsonData("""{"amount":2}"""), VersionStrategy.IncreasePatch, workflow: Flow);
            });
            await Task.Delay(300, ct);
            concurrentWrite.IsCompleted.ShouldBeFalse("the flush holds the instance row lock");
        });
        await concurrentWrite!;

        await using var read = CreateContext();
        var rows = await read.InstancesData.AsNoTracking().Where(d => d.InstanceId == instanceId)
            .OrderBy(d => d.EnteredAt).ToListAsync();
        rows.Select(r => r.Version).ShouldBe(["1.0.0", "1.0.1", "1.0.2"]);
        var latest = JsonDocument.Parse(rows[^1].Data.Json).RootElement;
        latest.GetProperty("task").GetString().ShouldBe("done");
        latest.GetProperty("amount").GetInt32().ShouldBe(2);
    }

    /// <summary>
    /// A flush that fails writes nothing and leaves the hop's data and journal staged, so the next flush (the fault
    /// path's) writes them — the journal rows a retry relies on are never lost between two flush attempts.
    /// </summary>
    [Fact]
    public async Task A_failed_flush_rolls_back_and_keeps_the_hop_staged_for_the_next_flush()
    {
        var instanceId = await SeedBusyInstanceAsync(initialData: """{"amount":1}""");
        await using var db = CreateContext();
        var (committer, _, transitions) = CreateCommitter(db);
        var instance = await LoadHopInstanceAsync(db, instanceId);
        var record = NewRecord(instanceId);
        await CreateWriter(db).AppendAsync(instance, new JsonData("""{"task":"done"}"""), VersionStrategy.IncreasePatch, workflow: Flow);
        // The record is not on the change set yet: the journal row's foreign key fails the save.
        instance.TaskJournal!.Stage(CompletedTask(record.Id, "task-1", 1), existsInDatabase: false);

        await Should.ThrowAsync<DbUpdateException>(() => committer.CommitAsync(instance, Flow));

        (await CountAsync<InstanceData>(instanceId)).ShouldBe(1);
        instance.DataBuffer!.HasPendingChanges.ShouldBeTrue();
        instance.TaskJournal.HasPending.ShouldBeTrue();

        await transitions.InsertAsync(record, false);
        await committer.CommitAsync(instance, Flow);

        (await CountAsync<InstanceData>(instanceId)).ShouldBe(2);
        await using var read = CreateContext();
        (await read.InstanceTasks.AsNoTracking().CountAsync(t => t.TransitionId == record.Id)).ShouldBe(1);
        instance.TaskJournal.HasPending.ShouldBeFalse();
    }

    /// <summary>
    /// The head lock's <c>SET LOCAL</c> timeouts (5 000 ms lock, 10 000 ms statement by default) are sized for the
    /// data write; they must not govern the rest of the flush transaction (the batched SaveChanges). After the data
    /// write the session's values are back — whether a row was written or the merge changed nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_head_lock_timeouts_end_with_the_data_write(bool headAlreadyCarriesTheDelta)
    {
        var instanceId = await SeedBusyInstanceAsync(initialData: """{"amount":1}""");
        await using var db = CreateContext();
        var writer = CreateWriter(db);
        var instance = await LoadHopInstanceAsync(db, instanceId);
        await writer.AppendAsync(instance, new JsonData("""{"amount":2}"""), VersionStrategy.IncreasePatch, workflow: Flow);
        if (headAlreadyCarriesTheDelta)
        {
            // A concurrent write already stored the same content: the merge under the lock changes nothing.
            await using var other = CreateContext();
            var concurrent = await other.Instances.Include(i => i.DataList).SingleAsync(i => i.Id == instanceId);
            await CreateWriter(other).AppendAsync(concurrent, new JsonData("""{"amount":2}"""), VersionStrategy.IncreasePatch, workflow: Flow);
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        var before = (await ShowAsync(db, "lock_timeout"), await ShowAsync(db, "statement_timeout"));

        var written = await writer.WriteBufferAsync(instance, Flow);

        (written is null).ShouldBe(headAlreadyCarriesTheDelta);
        (await ShowAsync(db, "lock_timeout"), await ShowAsync(db, "statement_timeout")).ShouldBe(before);
        await transaction.RollbackAsync();
    }

    private static async Task<string> ShowAsync(WorkflowDbContext db, string setting)
        => await db.Database.SqlQueryRaw<string>($"SELECT current_setting('{setting}') AS \"Value\"").SingleAsync();

    /// <summary>A retried hop's reused journal row is updated in the flush, never inserted a second time.</summary>
    [Fact]
    public async Task A_reused_journal_row_is_updated_in_the_flush()
    {
        var instanceId = await SeedBusyInstanceAsync();
        var record = NewRecord(instanceId);
        var first = new InstanceTask(Guid.NewGuid(), record.Id, "task-1", TaskTrigger.OnExecute, 1);
        first.Faulted("boom");
        await using (var seed = CreateContext())
        {
            seed.InstanceTransitions.Add(record);
            seed.InstanceTasks.Add(first);
            await seed.SaveChangesAsync();
        }

        await using var db = CreateContext();
        var (committer, _, _) = CreateCommitter(db);
        var instance = await LoadHopInstanceAsync(db, instanceId);
        var reused = await db.InstanceTasks.AsNoTracking().SingleAsync(t => t.Id == first.Id);
        reused.Completed(new JsonData("""{"ok":true}"""), isBusinessSuccess: true);
        instance.TaskJournal!.Stage(reused, existsInDatabase: true);

        await committer.CommitAsync(instance, Flow);

        await using var read = CreateContext();
        var stored = await read.InstanceTasks.AsNoTracking().SingleAsync(t => t.TransitionId == record.Id);
        stored.Id.ShouldBe(first.Id);
        stored.Status.ShouldBe(BBT.Workflow.Definitions.TaskStatus.Completed);
    }

    /// <summary>A history: none stage keeps its buffer across an inline hop's flush and writes it once, at the end.</summary>
    [Fact]
    public async Task A_history_none_stage_keeps_its_data_buffered_across_inline_hops()
    {
        var instanceId = await SeedBusyInstanceAsync(initialData: """{"amount":1}""");
        var oneShot = Definitions.Workflow.Create();
        oneShot.SetHistory(HistoryMode.None);
        await using var db = CreateContext();
        var (committer, _, _) = CreateCommitter(db);
        var instance = await LoadHopInstanceAsync(db, instanceId);
        var writer = CreateWriter(db);

        await writer.AppendAsync(instance, new JsonData("""{"hop":1}"""), VersionStrategy.IncreasePatch, workflow: oneShot);
        await committer.CommitAsync(instance, oneShot, continuesInline: true);
        (await CountAsync<InstanceData>(instanceId)).ShouldBe(1);

        await writer.AppendAsync(instance, new JsonData("""{"hop":2}"""), VersionStrategy.IncreasePatch, workflow: oneShot);
        await committer.CommitAsync(instance, oneShot);

        (await CountAsync<InstanceData>(instanceId)).ShouldBe(2);
    }

    /// <summary>Whether <paramref name="statement"/> is a <paramref name="verb"/> on <paramref name="table"/>, schema-qualified or not.</summary>
    private static bool Writes(string statement, string verb, string table)
        => statement.StartsWith(verb + " ", StringComparison.Ordinal)
           && statement.Split(' ', 4)[verb.Split(' ').Length].EndsWith("\"" + table + "\"", StringComparison.Ordinal);

    private static readonly Definitions.Workflow Flow = Definitions.Workflow.Create();

    private Task<Guid> SeedBusyInstanceAsync(string? initialData = null) => SeedInstanceAsync(busy: true, initialData);

    private async Task<Guid> SeedInstanceAsync(bool busy, string? initialData = null)
    {
        await using var db = CreateContext();
        var instance = Instance.Create(Guid.NewGuid(), "hop-flow", "1.0.0", "hop-" + Guid.NewGuid().ToString("N"));
        instance.ChangeState(State("draft"));
        if (busy)
            instance.Busy();
        db.Instances.Add(instance);
        await db.SaveChangesAsync();

        if (initialData is not null)
            await CreateWriter(db).AppendAsync(instance, new JsonData(initialData), VersionStrategy.None, workflow: Flow);
        return instance.Id;
    }

    /// <summary>The instance as a hop loads it: tracked, with its data, a data buffer and a task journal.</summary>
    private static async Task<Instance> LoadHopInstanceAsync(WorkflowDbContext db, Guid instanceId)
    {
        var instance = await db.Instances.Include(i => i.DataList).SingleAsync(i => i.Id == instanceId);
        instance.EnableTaskJournal();
        instance.EnableDataBuffering();
        return instance;
    }

    private static InstanceTask CompletedTask(Guid transitionId, string key, int order)
    {
        var task = new InstanceTask(Guid.NewGuid(), transitionId, key, TaskTrigger.OnExecute, order);
        task.Completed(new JsonData($$"""{"order":{{order}}}"""), isBusinessSuccess: true);
        return task;
    }

    private async Task<int> CountAsync<T>(Guid instanceId) where T : class
    {
        await using var read = CreateContext();
        return typeof(T) == typeof(InstanceData)
            ? await read.InstancesData.AsNoTracking().CountAsync(d => d.InstanceId == instanceId)
            : throw new NotSupportedException(typeof(T).Name);
    }

    private static InstanceDataWriteService CreateWriter(WorkflowDbContext db) => new(
        new FixedProvider(db),
        new ServiceCollection().BuildServiceProvider(),
        Substitute.For<BBT.Workflow.Validation.IJsonSchemaValidator>(),
        Options.Create(new WorkflowExecutionOptions()),
        NullLogger<InstanceDataWriteService>.Instance);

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
        var tasks = new EfCoreInstanceTaskRepository(
            new FixedProvider(db), new ServiceCollection().BuildServiceProvider(), Substitute.For<IDataSinkManager>());
        return (new HopCommitter(new FixedProvider(db), instances, tasks, CreateWriter(db)), instances, transitions);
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

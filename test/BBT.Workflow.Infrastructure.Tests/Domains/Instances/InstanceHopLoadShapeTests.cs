using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.MultiSchema;
using BBT.Aether.Users;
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
using NSubstitute;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// Pins the database commands of the pipeline's hop-1 instance load and of the Busy mirror that
/// follows the sync reserve, against a real PostgreSQL (same harness as
/// <see cref="EfCoreInstanceRepositoryPrepareSpanTests"/>):
/// <list type="bullet">
/// <item>With latest-only loading, <see cref="EfCoreInstanceRepository.FindByIdentifierAsync"/>
/// loads the same aggregate (latest data row + open correlations) in two commands instead of the
/// split query's three; so does the no-tracking <see cref="EfCoreInstanceRepository.FindByIdentifierAsReadOnlyAsync"/>
/// behind the read endpoints, and the state function's combined load reads every correlation once.</item>
/// <item><see cref="EfCoreInstanceRepository.AcceptPersistedBusyAsync"/> mirrors a Busy the CAS
/// already committed without the next SaveChanges writing <c>Status</c> again.</item>
/// </list>
/// </summary>
[Collection(EfCoreInstanceRepositoryPrepareSpanTests.SpanCollection)]
public sealed class InstanceHopLoadShapeTests : IAsyncLifetime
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
    public async Task LatestOnly_hop_load_uses_two_commands_and_keeps_the_aggregate_shape()
    {
        var seeded = await SeedAsync("hop-load-latest");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);

        var loaded = await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(2);
        loaded!.DataList.Count.ShouldBe(1);
        loaded.DataList.Single().IsLatest.ShouldBeTrue();
        loaded.ChildCorrelations.Count.ShouldBe(2);
        loaded.ChildCorrelations.ShouldAllBe(c => !c.IsCompleted);
        loaded.HasActiveSubFlow.ShouldBeTrue();
        ctx.Entry(loaded).State.ShouldBe(EntityState.Unchanged);
    }

    [Fact]
    public async Task LatestOnly_hop_load_resolves_a_key_identifier()
    {
        var seeded = await SeedAsync("hop-load-by-key");
        await using var ctx = CreateContext();
        var repository = CreateRepository(ctx, latestOnly: true);

        var loaded = await repository.FindByIdentifierAsync("hop-load-by-key", CancellationToken.None);

        loaded.ShouldNotBeNull();
        loaded!.Id.ShouldBe(seeded.Id);
        loaded.DataList.Count.ShouldBe(1);
        loaded.ChildCorrelations.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Full_history_load_keeps_the_split_query()
    {
        // Latest-only off: DataList is the whole history, so the split (three commands) stays —
        // joining it with the correlations would multiply the history rows.
        var seeded = await SeedAsync("hop-load-full");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: false);

        var loaded = await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(3);
        loaded!.DataList.Count.ShouldBe(2);
        loaded.ChildCorrelations.Count.ShouldBe(2);
    }

    [Fact]
    public async Task LatestOnly_read_only_load_uses_two_commands_and_keeps_the_aggregate_shape()
    {
        // The read endpoints' load (GET instance, data/view/schema/master functions): was the split
        // query's three commands, now the instance + latest row in one and the open correlations in
        // a second — the same aggregate, still detached.
        var seeded = await SeedAsync("read-only-latest");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);

        var loaded = await repository.FindByIdentifierAsReadOnlyAsync(seeded.Id.ToString(), CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(2);
        recorder.Commands[1].ShouldContain("\"InstancesCorrelations\"");
        loaded!.DataList.Count.ShouldBe(1);
        loaded.DataList.Single().IsLatest.ShouldBeTrue();
        loaded.IsDataPartiallyLoaded.ShouldBeTrue();
        loaded.ChildCorrelations.Count.ShouldBe(2);
        loaded.ChildCorrelations.ShouldAllBe(c => !c.IsCompleted);
        loaded.HasActiveSubFlow.ShouldBeTrue();
        ctx.Entry(loaded).State.ShouldBe(EntityState.Detached);
        ctx.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Fact]
    public async Task LatestOnly_read_only_load_resolves_a_key_identifier()
    {
        var seeded = await SeedAsync("read-only-by-key");
        await using var ctx = CreateContext();
        var repository = CreateRepository(ctx, latestOnly: true);

        var loaded = await repository.FindByIdentifierAsReadOnlyAsync("read-only-by-key", CancellationToken.None);

        loaded.ShouldNotBeNull();
        loaded!.Id.ShouldBe(seeded.Id);
        loaded.DataList.Count.ShouldBe(1);
        loaded.ChildCorrelations.Count.ShouldBe(2);
    }

    [Fact]
    public async Task LatestOnly_hop_load_without_an_open_correlation_is_one_command()
    {
        // The row's EXISTS answered "nothing open": no correlation command, the collection is
        // marked loaded, and a completed correlation does not count.
        var seeded = await SeedAsync("hop-load-no-open", withCorrelations: false);
        await AddCompletedCorrelationAsync(seeded.Id);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);

        var loaded = await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(1);
        recorder.Commands[0].ShouldContain("EXISTS");
        loaded!.DataList.ShouldHaveSingleItem().IsLatest.ShouldBeTrue();
        loaded.IsDataPartiallyLoaded.ShouldBeTrue();
        loaded.ChildCorrelations.ShouldBeEmpty();
        loaded.HasActiveSubFlow.ShouldBeFalse();
        ctx.Entry(loaded).State.ShouldBe(EntityState.Unchanged);
        ctx.Entry(loaded).Collection(i => i.ChildCorrelations).IsLoaded.ShouldBeTrue();
        ctx.ChangeTracker.Entries<InstanceCorrelation>().ShouldBeEmpty();
    }

    [Fact]
    public async Task LatestOnly_hop_load_without_an_open_correlation_resolves_a_key_identifier()
    {
        var seeded = await SeedAsync("hop-load-no-open-key", withCorrelations: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);

        var loaded = await CreateRepository(ctx, latestOnly: true)
            .FindByIdentifierAsync("hop-load-no-open-key", CancellationToken.None);

        loaded!.Id.ShouldBe(seeded.Id);
        recorder.Commands.Count.ShouldBe(1);
        loaded.DataList.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LatestOnly_hop_load_with_only_a_SubProcess_open_still_loads_it()
    {
        // The flag is "any open correlation", not "an open SubFlow": a P child is part of the aggregate.
        var seeded = await SeedAsync("hop-load-open-p", withCorrelations: false);
        await AddCorrelationAsync(seeded.Id, "P", completed: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);

        var loaded = await CreateRepository(ctx, latestOnly: true)
            .FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None);

        recorder.Commands.Count.ShouldBe(2);
        loaded!.ChildCorrelations.ShouldHaveSingleItem().SubFlowType.ShouldBe(SubFlowType.SubProcess);
        loaded.HasActiveSubFlow.ShouldBeFalse();
    }

    [Fact]
    public async Task LatestOnly_read_only_load_without_an_open_correlation_is_one_command()
    {
        var seeded = await SeedAsync("read-only-no-open", withCorrelations: false);
        await AddCompletedCorrelationAsync(seeded.Id);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);

        var loaded = await repository.FindByIdentifierAsReadOnlyAsync(seeded.Id.ToString(), CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(1);
        loaded!.DataList.ShouldHaveSingleItem().IsLatest.ShouldBeTrue();
        loaded.IsDataPartiallyLoaded.ShouldBeTrue();
        loaded.ChildCorrelations.ShouldBeEmpty();
        ctx.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_only_load_answers_null_for_an_unknown_identifier()
    {
        await SeedAsync("read-only-known");
        await using var ctx = CreateContext();
        var repository = CreateRepository(ctx, latestOnly: true);

        (await repository.FindByIdentifierAsReadOnlyAsync(Guid.NewGuid().ToString(), CancellationToken.None))
            .ShouldBeNull();
        var (instance, all) = await repository.FindByIdentifierAsReadOnlyWithAllCorrelationsAsync(
            "read-only-unknown", CancellationToken.None);
        instance.ShouldBeNull();
        all.ShouldBeEmpty();
    }

    [Fact]
    public async Task Full_history_read_only_load_keeps_the_split_query()
    {
        var seeded = await SeedAsync("read-only-full");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: false);

        var loaded = await repository.FindByIdentifierAsReadOnlyAsync(seeded.Id.ToString(), CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(3);
        loaded!.DataList.Count.ShouldBe(2);
        loaded.IsDataPartiallyLoaded.ShouldBeFalse();
        loaded.ChildCorrelations.Count.ShouldBe(2);
    }

    [Fact]
    public async Task State_load_reads_every_correlation_once_and_derives_the_open_set()
    {
        // The state function's load: the aggregate (open-only collection) AND the full set it lists,
        // from ONE correlation command — previously the open-correlation include plus a separate
        // GetByParentAsync read.
        var seeded = await SeedAsync("state-load-latest");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);

        var (loaded, all) = await repository.FindByIdentifierAsReadOnlyWithAllCorrelationsAsync(
            seeded.Id.ToString(), CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(2);
        recorder.Commands.Count(c => c.Contains("\"InstancesCorrelations\"")).ShouldBe(1);
        all.Count.ShouldBe(3);
        all.Count(c => c.IsCompleted).ShouldBe(1);
        loaded!.ChildCorrelations.Count.ShouldBe(2);
        loaded.ChildCorrelations.ShouldAllBe(c => !c.IsCompleted);
        loaded.HasActiveSubFlow.ShouldBeTrue();
        loaded.DataList.Count.ShouldBe(1);
        loaded.IsDataPartiallyLoaded.ShouldBeTrue();
        ctx.ChangeTracker.Entries().ShouldBeEmpty();

        // Same rows and the same ORDER BY as the dedicated correlation read it replaces (the rows
        // tie on ParentState/CompletedAt here, so the order itself is compared through the SQL).
        var correlationSql = recorder.Commands.Single(c => c.Contains("\"InstancesCorrelations\""));
        recorder.Commands.Clear();
        var expected = await new EfCoreInstanceCorrelationRepository(
                new FixedDbContextProvider(ctx), new ServiceCollection().BuildServiceProvider())
            .GetByParentAsync(seeded.Id, CancellationToken.None);
        all.Select(c => c.Id).ShouldBe(expected.Select(c => c.Id), ignoreOrder: true);
        OrderByClause(correlationSql).ShouldBe(OrderByClause(recorder.Commands.Single()));
    }

    [Fact]
    public async Task Full_history_state_load_reads_every_correlation_once()
    {
        var seeded = await SeedAsync("state-load-full");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: false);

        var (loaded, all) = await repository.FindByIdentifierAsReadOnlyWithAllCorrelationsAsync(
            "state-load-full", CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(3);
        all.Count.ShouldBe(3);
        loaded!.DataList.Count.ShouldBe(2);
        loaded.ChildCorrelations.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AcceptPersistedBusy_does_not_write_Status_again_on_the_next_save()
    {
        var seeded = await SeedAsync("busy-mirror", withCorrelations: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);
        var loaded = (await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None))!;

        await MarkBusyInAnotherUnitOfWorkAsync(seeded.Id);
        await repository.AcceptPersistedBusyAsync(loaded, CancellationToken.None);

        loaded.IsBusy.ShouldBeTrue();
        loaded.SetStage("after-reserve");
        recorder.Commands.Clear();
        await ctx.SaveChangesAsync();

        var update = recorder.Commands.Single(c => c.StartsWith("UPDATE", StringComparison.Ordinal));
        update.ShouldContain("\"Stage\"");
        update.ShouldNotContain("\"Status\"");
        (await ReadStatusAsync(seeded.Id)).ShouldBe(InstanceStatus.Busy.Code);
    }

    [Fact]
    public async Task AcceptPersistedBusy_keeps_the_write_while_the_audit_stamp_is_pending()
    {
        // The removed write was also what stamped an empty ModifiedBy with the caller. While that
        // stamp is pending (first change of the instance, caller known), the write must stay — the
        // response's metadata.modifiedBy depends on it.
        var seeded = await SeedAsync("busy-audit-pending", withCorrelations: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true, CallerServices("alice"));
        var loaded = (await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None))!;
        loaded.ModifiedBy.ShouldBeNullOrEmpty();

        await MarkBusyInAnotherUnitOfWorkAsync(seeded.Id);
        await repository.AcceptPersistedBusyAsync(loaded, CancellationToken.None);

        loaded.IsBusy.ShouldBeTrue();
        ctx.Entry(loaded).Property(nameof(Instance.Status)).IsModified.ShouldBeTrue();
    }

    /// <summary>
    /// The hop's Busy release is folded into its flush: the release CAS runs first and aligns Status. When the
    /// write AcceptPersistedBusyAsync kept for the pending ModifiedBy stamp was the row's only change (a start
    /// that rests in its initial state), the flush must still send an UPDATE for the audit interceptor to stamp
    /// — otherwise metadata.modifiedBy stays empty.
    /// </summary>
    [Fact]
    public async Task Busy_release_keeps_the_write_the_pending_audit_stamp_needs()
    {
        var seeded = await SeedAsync("release-audit-pending", withCorrelations: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true, CallerServices("alice"));
        var loaded = (await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None))!;
        await MarkBusyInAnotherUnitOfWorkAsync(seeded.Id);
        await repository.AcceptPersistedBusyAsync(loaded, CancellationToken.None);

        (await repository.TryReleaseBusyAsync(loaded, CancellationToken.None)).ShouldBeTrue();
        recorder.Commands.Clear();
        await ctx.SaveChangesAsync();

        var update = recorder.Commands.Single(c => c.StartsWith("UPDATE", StringComparison.Ordinal));
        update.ShouldContain("\"ModifiedAt\"");
        update.ShouldNotContain("\"Status\"");
        (await ReadStatusAsync(seeded.Id)).ShouldBe(InstanceStatus.Active.Code);
    }

    [Fact]
    public async Task Busy_release_sends_no_write_once_the_audit_stamp_is_done()
    {
        var seeded = await SeedAsync("release-audit-done", withCorrelations: false, modifiedBy: "alice");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true, CallerServices("alice"));
        var loaded = (await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None))!;
        await MarkBusyInAnotherUnitOfWorkAsync(seeded.Id);
        await repository.AcceptPersistedBusyAsync(loaded, CancellationToken.None);

        (await repository.TryReleaseBusyAsync(loaded, CancellationToken.None)).ShouldBeTrue();
        recorder.Commands.Clear();
        await ctx.SaveChangesAsync();

        recorder.Commands.ShouldNotContain(c => c.StartsWith("UPDATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcceptPersistedBusy_drops_the_write_once_the_audit_stamp_is_done()
    {
        var seeded = await SeedAsync("busy-audit-done", withCorrelations: false, modifiedBy: "alice");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true, CallerServices("alice"));
        var loaded = (await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None))!;

        await MarkBusyInAnotherUnitOfWorkAsync(seeded.Id);
        await repository.AcceptPersistedBusyAsync(loaded, CancellationToken.None);

        ctx.Entry(loaded).Property(nameof(Instance.Status)).IsModified.ShouldBeFalse();
    }

    [Fact]
    public async Task In_memory_Busy_alone_writes_Status_again_on_the_next_save()
    {
        // Control for the test above: this is the redundant write AcceptPersistedBusyAsync removes.
        var seeded = await SeedAsync("busy-control", withCorrelations: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);
        var loaded = (await repository.FindByIdentifierAsync(seeded.Id.ToString(), CancellationToken.None))!;

        await MarkBusyInAnotherUnitOfWorkAsync(seeded.Id);
        loaded.Busy();
        loaded.SetStage("after-reserve");
        recorder.Commands.Clear();
        await ctx.SaveChangesAsync();

        recorder.Commands.Single(c => c.StartsWith("UPDATE", StringComparison.Ordinal))
            .ShouldContain("\"Status\"");
    }

    /// <summary>
    /// The start hop takes the instance its request has just committed instead of loading it
    /// (<c>TryAttachHandedOverAsync</c>). Attached Unchanged in the next unit of work, it must behave as a
    /// loaded one: no read, and a later save writes only the column the hop changed — never the data
    /// rows or correlations reachable from it.
    /// </summary>
    [Fact]
    public async Task Created_instance_attached_in_the_next_unit_of_work_writes_only_what_the_hop_changes()
    {
        var created = await SeedAsync("attach-created", withCorrelations: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);

        (await repository.TryAttachHandedOverAsync(created, CancellationToken.None)).ShouldBeTrue();

        recorder.Commands.ShouldBeEmpty();
        ctx.ChangeTracker.Entries().ShouldAllBe(e => e.State == EntityState.Unchanged);
        ctx.ChangeTracker.Entries<InstanceData>().Count().ShouldBe(2);

        created.SetStage("after-attach");
        await repository.UpdateAsync(created, true, CancellationToken.None);

        recorder.Commands.Count.ShouldBe(1);
        recorder.Commands[0].ShouldStartWith("UPDATE");
        recorder.Commands[0].ShouldContain("\"Stage\"");
        recorder.Commands[0].ShouldNotContain("InstancesData");
        await using var verify = CreateContext();
        (await verify.Instances.AsNoTracking().SingleAsync(i => i.Id == created.Id)).Stage.ShouldBe("after-attach");
    }

    [Fact]
    public async Task Created_instance_is_not_attached_over_a_copy_the_unit_of_work_already_tracks()
    {
        var created = await SeedAsync("attach-conflict", withCorrelations: false);
        await using var ctx = CreateContext();
        var repository = CreateRepository(ctx, latestOnly: true);
        (await repository.FindByIdentifierAsync(created.Id.ToString(), CancellationToken.None)).ShouldNotBeNull();

        (await repository.TryAttachHandedOverAsync(created, CancellationToken.None)).ShouldBeFalse();

        ctx.Entry(created).State.ShouldBe(EntityState.Detached);
    }

    [Fact]
    public async Task Created_instance_with_events_left_on_it_is_not_attached()
    {
        // A save in this unit of work would publish them a second time.
        var created = await SeedAsync("attach-events", withCorrelations: false);
        created.Complete("test-domain");
        await using var ctx = CreateContext();

        (await CreateRepository(ctx, latestOnly: true).TryAttachHandedOverAsync(created, CancellationToken.None))
            .ShouldBeFalse();

        ctx.Entry(created).State.ShouldBe(EntityState.Detached);
    }

    [Fact]
    public async Task Subflow_start_load_is_one_command_with_the_latest_data_and_the_one_correlation()
    {
        // StartSubflowJobHandler's reload: both filtered includes are at most one row, so one joined
        // statement replaces the split query's three without repeating anything.
        var seeded = await SeedAsync("subflow-start-load");
        var target = seeded.ChildCorrelations.First(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);

        var loaded = await repository.FindForSubflowStartAsync(seeded.Id, target.Id, CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(1);
        loaded!.DataList.ShouldHaveSingleItem().Id.ShouldBe(seeded.DataList.Single(d => d.IsLatest).Id);
        loaded.LatestData.ShouldNotBeNull();
        loaded.ChildCorrelations.ShouldHaveSingleItem().Id.ShouldBe(target.Id);
        ctx.Entry(loaded).State.ShouldBe(EntityState.Unchanged);
        ctx.Entry(loaded.ChildCorrelations.Single()).State.ShouldBe(EntityState.Unchanged);
    }

    [Fact]
    public async Task Subflow_start_load_finds_the_correlation_by_id_whatever_its_state()
    {
        // Same filter as before the single query: by id only, so a correlation a sync child already
        // closed is still the one the handler pins.
        var seeded = await SeedAsync("subflow-start-load-closed");
        var closed = seeded.ChildCorrelations.Single(c => c.IsCompleted);
        await using var ctx = CreateContext();

        var loaded = await CreateRepository(ctx, latestOnly: true)
            .FindForSubflowStartAsync(seeded.Id, closed.Id, CancellationToken.None);

        loaded!.ChildCorrelations.ShouldHaveSingleItem().Id.ShouldBe(closed.Id);
        loaded.DataList.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Subflow_start_load_answers_null_for_an_unknown_instance()
    {
        await using var ctx = CreateContext();

        var loaded = await CreateRepository(ctx, latestOnly: true)
            .FindForSubflowStartAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        loaded.ShouldBeNull();
    }

    [Fact]
    public async Task Subflow_completion_load_is_one_command_with_the_latest_data_and_the_childs_correlation()
    {
        // SubflowCompletionService's parent load: the latest row and the correlation of the completing
        // child (unique by SubFlowInstanceId) are each at most one row — one joined statement.
        var seeded = await SeedAsync("subflow-completion-load");
        var target = seeded.ChildCorrelations.First(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);

        var loaded = await CreateRepository(ctx, latestOnly: true)
            .FindForSubflowCompletionAsync(seeded.Id, target.SubFlowInstanceId, CancellationToken.None);

        loaded.ShouldNotBeNull();
        recorder.Commands.Count.ShouldBe(1);
        loaded!.DataList.ShouldHaveSingleItem().Id.ShouldBe(seeded.DataList.Single(d => d.IsLatest).Id);
        loaded.IsDataPartiallyLoaded.ShouldBeTrue();
        loaded.ChildCorrelations.ShouldHaveSingleItem().Id.ShouldBe(target.Id);
        ctx.Entry(loaded).State.ShouldBe(EntityState.Unchanged);
        ctx.Entry(loaded.ChildCorrelations.Single()).State.ShouldBe(EntityState.Unchanged);
    }

    [Fact]
    public async Task Subflow_completion_load_finds_a_closed_correlation_and_answers_empty_for_an_unknown_child()
    {
        // Same filter as the split query it replaces: by child id whatever the correlation's state (the
        // duplicate check reads IsCompleted), and no correlation at all for a child it never started.
        var seeded = await SeedAsync("subflow-completion-closed");
        var closed = seeded.ChildCorrelations.Single(c => c.IsCompleted);
        await using var ctx = CreateContext();
        var repository = CreateRepository(ctx, latestOnly: true);

        var withClosed = await repository.FindForSubflowCompletionAsync(
            seeded.Id, closed.SubFlowInstanceId, CancellationToken.None);
        withClosed!.ChildCorrelations.ShouldHaveSingleItem().IsCompleted.ShouldBeTrue();

        ctx.ChangeTracker.Clear();
        var unknownChild = await repository.FindForSubflowCompletionAsync(
            seeded.Id, Guid.NewGuid(), CancellationToken.None);
        unknownChild!.ChildCorrelations.ShouldBeEmpty();
        unknownChild.DataList.Count.ShouldBe(1);
        (await repository.FindForSubflowCompletionAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None))
            .ShouldBeNull();
    }

    [Fact]
    public async Task Intake_load_with_only_an_active_SubFlow_is_one_command_and_matches_the_snapshot_projection()
    {
        var seeded = await SeedAsync("intake-active-s", withCorrelations: false);
        await AddCompletedCorrelationAsync(seeded.Id);
        await AddCorrelationAsync(seeded.Id, "S", completed: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);

        var load = await CreateRepository(ctx, latestOnly: true)
            .LoadForIntakeAsync(seeded.Id.ToString(), CancellationToken.None);

        recorder.Commands.Count.ShouldBe(1);
        load.ShouldNotBeNull();
        var instance = load!.Instance.ShouldNotBeNull();
        instance.DataList.ShouldHaveSingleItem().IsLatest.ShouldBeTrue();
        instance.IsDataPartiallyLoaded.ShouldBeTrue();
        var active = instance.ChildCorrelations.ShouldHaveSingleItem();
        active.SubFlowType.ShouldBe(SubFlowType.SubFlow);
        instance.HasActiveSubFlow.ShouldBeTrue();
        ctx.ChangeTracker.Entries().ShouldBeEmpty();
        load.Snapshot.ActiveSubFlow!.InstanceId.ShouldBe(active.SubFlowInstanceId);
        load.Snapshot.ShouldBe(await ProjectedSnapshotAsync(seeded.Id.ToString()));
    }

    [Fact]
    public async Task Intake_load_without_an_open_correlation_is_one_command_and_matches_the_snapshot_projection()
    {
        var seeded = await SeedAsync("intake-no-open", withCorrelations: false);
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);

        var load = await CreateRepository(ctx, latestOnly: true)
            .LoadForIntakeAsync("intake-no-open", CancellationToken.None);

        recorder.Commands.Count.ShouldBe(1);
        load!.Instance!.Id.ShouldBe(seeded.Id);
        load.Instance.ChildCorrelations.ShouldBeEmpty();
        load.Snapshot.HasActiveSubFlow.ShouldBeFalse();
        load.Snapshot.ShouldBe(await ProjectedSnapshotAsync(seeded.Id.ToString()));
    }

    [Fact]
    public async Task Intake_load_with_a_SubProcess_beside_the_SubFlow_reads_the_open_set_in_a_second_command()
    {
        var seeded = await SeedAsync("intake-s-and-p");
        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);

        var load = await CreateRepository(ctx, latestOnly: true)
            .LoadForIntakeAsync(seeded.Id.ToString(), CancellationToken.None);

        recorder.Commands.Count.ShouldBe(2);
        load!.Instance!.ChildCorrelations.Count.ShouldBe(2);
        load.Instance.ChildCorrelations.ShouldAllBe(c => !c.IsCompleted);
        load.Snapshot.ShouldBe(await ProjectedSnapshotAsync(seeded.Id.ToString()));
    }

    [Fact]
    public async Task Intake_load_answers_null_for_an_unknown_identifier_and_carries_no_aggregate_without_latest_only()
    {
        var seeded = await SeedAsync("intake-full-history", withCorrelations: false);
        await using var ctx = CreateContext();

        (await CreateRepository(ctx, latestOnly: true).LoadForIntakeAsync("no-such-key", CancellationToken.None))
            .ShouldBeNull();
        var full = await CreateRepository(ctx, latestOnly: false)
            .LoadForIntakeAsync(seeded.Id.ToString(), CancellationToken.None);
        full!.Instance.ShouldBeNull();
        full.Snapshot.ShouldBe(await ProjectedSnapshotAsync(seeded.Id.ToString()));
    }

    /// <summary>
    /// The execution entry's unit of work takes the instance the intake read: attached Unchanged with its data row
    /// and open correlation, a later save writes only what the hop changed.
    /// </summary>
    [Fact]
    public async Task Intake_instance_attached_in_the_executions_unit_of_work_writes_only_what_the_hop_changes()
    {
        var seeded = await SeedAsync("intake-attach", withCorrelations: false);
        await AddCorrelationAsync(seeded.Id, "S", completed: false);
        Instance read;
        await using (var intake = CreateContext())
            read = (await CreateRepository(intake, latestOnly: true)
                .LoadForIntakeAsync(seeded.Id.ToString(), CancellationToken.None))!.Instance!;

        var recorder = new CommandRecorder();
        await using var ctx = CreateContext(recorder);
        var repository = CreateRepository(ctx, latestOnly: true);
        (await repository.TryAttachHandedOverAsync(read, CancellationToken.None)).ShouldBeTrue();
        ctx.ChangeTracker.Entries().ShouldAllBe(e => e.State == EntityState.Unchanged);
        ctx.ChangeTracker.Entries<InstanceCorrelation>().ShouldHaveSingleItem();

        read.SetStage("after-intake");
        await repository.UpdateAsync(read, true, CancellationToken.None);

        recorder.Commands.ShouldHaveSingleItem().ShouldStartWith("UPDATE");
        recorder.Commands[0].ShouldNotContain("InstancesCorrelations");
        recorder.Commands[0].ShouldNotContain("InstancesData");
    }

    private async Task<InstanceExecutionSnapshot?> ProjectedSnapshotAsync(string identifier)
    {
        await using var ctx = CreateContext();
        return await CreateRepository(ctx, latestOnly: true).GetExecutionSnapshotAsync(identifier, CancellationToken.None);
    }

    private static string OrderByClause(string sql) => sql[sql.IndexOf("ORDER BY", StringComparison.Ordinal)..];

    private async Task<Instance> SeedAsync(string key, bool withCorrelations = true, string? modifiedBy = null)
    {
        var instance = Instance.Create(Guid.NewGuid(), "hop-load-flow", "1.0.0", key);
        if (modifiedBy is not null)
        {
            instance.ModifiedBy = modifiedBy;
            instance.ModifiedByBehalfOf = modifiedBy;
        }
        var history = new InstanceData(Guid.NewGuid(), instance.Id, "1.0.0", new JsonData("{\"step\":1}"), false)
            { Sequence = 1 };
        var latest = new InstanceData(Guid.NewGuid(), instance.Id, "1.0.1", new JsonData("{\"step\":2}"), true)
            { Sequence = 2 };
        instance.AcceptPersistedData(history);
        instance.AcceptPersistedData(latest);

        if (withCorrelations)
        {
            var completed = CreateCorrelation(instance.Id, "S");
            completed.Completed();
            instance.AddCorrelation(completed);
            instance.AddCorrelation(CreateCorrelation(instance.Id, "S"));
            instance.AddCorrelation(CreateCorrelation(instance.Id, "P"));
        }

        await using var ctx = CreateContext();
        ctx.Instances.Add(instance);
        await ctx.SaveChangesAsync();
        return instance;
    }

    private Task AddCompletedCorrelationAsync(Guid instanceId) => AddCorrelationAsync(instanceId, "S", completed: true);

    private async Task AddCorrelationAsync(Guid instanceId, string subFlowType, bool completed)
    {
        var correlation = CreateCorrelation(instanceId, subFlowType);
        if (completed)
        {
            correlation.Completed();
        }

        await using var ctx = CreateContext();
        ctx.Set<InstanceCorrelation>().Add(correlation);
        await ctx.SaveChangesAsync();
    }

    private async Task MarkBusyInAnotherUnitOfWorkAsync(Guid instanceId)
    {
        // What sync admission's reserve does: a set-based CAS on its own context.
        await using var other = CreateContext();
        var flipped = await CreateRepository(other, latestOnly: true)
            .TryMarkBusyAsync(instanceId, CancellationToken.None);
        flipped.ShouldBeTrue();
    }

    private async Task<string> ReadStatusAsync(Guid instanceId)
    {
        await using var ctx = CreateContext();
        var row = await ctx.Instances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        return row.Status.Code;
    }

    private static InstanceCorrelation CreateCorrelation(Guid instanceId, string subFlowType) =>
        InstanceCorrelation.Create(
            id: Guid.NewGuid(),
            instanceId: instanceId,
            parentState: "review",
            subFlowInstanceId: Guid.NewGuid(),
            subFlowType: subFlowType,
            subFlowDomain: "sub-domain",
            subFlowName: "sub-flow",
            subFlowVersion: "1.0.0");

    private WorkflowDbContext CreateContext(CommandRecorder? recorder = null)
    {
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(_connectionString);
        if (recorder is not null)
        {
            builder.AddInterceptors(recorder);
        }

        return new WorkflowDbContext(builder.Options, new StaticCurrentSchema("public"));
    }

    private static ServiceProvider CallerServices(string user)
    {
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.ActorUserName.Returns(user);
        currentUser.UserName.Returns(user);
        return new ServiceCollection().AddSingleton(currentUser).BuildServiceProvider();
    }

    private static EfCoreInstanceRepository CreateRepository(
        WorkflowDbContext context, bool latestOnly, IServiceProvider? services = null) => new(
        new FixedDbContextProvider(context),
        services ?? new ServiceCollection().BuildServiceProvider(),
        Substitute.For<IRuntimeInfoProvider>(),
        Substitute.For<IDataSinkManager>(),
        new StaticCurrentSchema("public"),
        Substitute.For<ISchemaValidator>(),
        Options.Create(new WorkflowExecutionOptions { LatestOnlyInstanceLoading = latestOnly }),
        NullLogger<EfCoreInstanceRepository>.Instance);

    /// <summary>Records the text of every command EF sends, in order.</summary>
    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText.TrimStart());
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText.TrimStart());
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FixedDbContextProvider(WorkflowDbContext context)
        : IAetherDbContextProvider<WorkflowDbContext>
    {
        public Task<WorkflowDbContext> GetDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(context);
    }
}

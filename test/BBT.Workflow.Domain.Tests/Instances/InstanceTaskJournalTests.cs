using System;
using System.Linq;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// The task journal a hop stages for its flush: shared by every snapshot of the instance (script context,
/// parallel branches), one row per task occurrence, and a written row leaves the journal.
/// </summary>
public class InstanceTaskJournalTests
{
    [Fact]
    public void Snapshots_share_the_hop_journal_and_data_buffer()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.EnableTaskJournal();
        instance.EnableDataBuffering();

        var branch = instance.CreateSnapshot();
        branch.TaskJournal!.Stage(NewTask(Guid.NewGuid(), "task-1"), existsInDatabase: false);

        branch.TaskJournal.ShouldBeSameAs(instance.TaskJournal);
        branch.DataBuffer.ShouldBeSameAs(instance.DataBuffer);
        instance.TaskJournal!.HasPending.ShouldBeTrue();
    }

    [Fact]
    public async Task Parallel_branches_stage_without_losing_a_row()
    {
        var journal = new InstanceTaskJournal();
        var transitionId = Guid.NewGuid();

        await Task.WhenAll(Enumerable.Range(1, 50).Select(order => Task.Run(
            () => journal.Stage(NewTask(transitionId, $"task-{order}", order), existsInDatabase: false))));

        journal.Pending.Count.ShouldBe(50);
    }

    [Fact]
    public void A_retried_occurrence_replaces_its_row_and_keeps_the_database_flag()
    {
        // The engine's in-hop retry stages the same occurrence (ExecutionKey) again: one row, the last attempt's.
        var journal = new InstanceTaskJournal();
        var transitionId = Guid.NewGuid();
        var firstAttempt = NewTask(transitionId, "task-1");
        var secondAttempt = NewTask(transitionId, "task-1");

        journal.Stage(firstAttempt, existsInDatabase: true);
        journal.Stage(secondAttempt, existsInDatabase: false);

        journal.Pending.ShouldHaveSingleItem().ShouldBe(new StagedTask(secondAttempt, ExistsInDatabase: true));
    }

    [Fact]
    public void Written_rows_leave_the_journal_but_a_newer_staging_stays()
    {
        var journal = new InstanceTaskJournal();
        var transitionId = Guid.NewGuid();
        var written = NewTask(transitionId, "task-1");
        var other = NewTask(transitionId, "task-2", 2);
        journal.Stage(written, existsInDatabase: false);
        journal.Stage(other, existsInDatabase: false);
        var flushed = journal.Pending;

        var restaged = NewTask(transitionId, "task-2", 2);
        journal.Stage(restaged, existsInDatabase: false);
        journal.MarkWritten(flushed);

        journal.Pending.ShouldHaveSingleItem().Task.ShouldBeSameAs(restaged);
    }

    private static InstanceTask NewTask(Guid transitionId, string key, int order = 1)
        => new(Guid.NewGuid(), transitionId, key, TaskTrigger.OnExecute, order);
}

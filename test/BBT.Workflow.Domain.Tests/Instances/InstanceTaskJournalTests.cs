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
        branch.TaskJournal!.Stage(NewTask(Guid.NewGuid(), "task-1"));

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
            () => journal.Stage(NewTask(transitionId, $"task-{order}", order)))));

        journal.Pending.Count.ShouldBe(50);
    }

    [Fact]
    public void A_retried_occurrence_replaces_its_row()
    {
        // The engine's in-hop retry stages the same occurrence (ExecutionKey) again: one row, the last attempt's.
        var journal = new InstanceTaskJournal();
        var transitionId = Guid.NewGuid();
        var firstAttempt = NewTask(transitionId, "task-1");
        var secondAttempt = NewTask(transitionId, "task-1");

        journal.Stage(firstAttempt);
        journal.Stage(secondAttempt);

        journal.Pending.ShouldHaveSingleItem().ShouldBeSameAs(secondAttempt);
    }

    [Fact]
    public void A_retried_hop_replaces_the_rows_of_its_record_once()
    {
        // A retry re-runs every task on the faulted hop's record: its write replaces the rows the faulted attempt
        // left, and only that write — the replacement leaves the journal with it.
        var journal = new InstanceTaskJournal();
        var record = Guid.NewGuid();
        journal.ReplaceRowsOf(record);
        journal.HasPending.ShouldBeTrue();
        var rows = journal.Pending;

        journal.MarkWritten(rows, journal.ReplacesRowsOf);

        journal.ReplacesRowsOf.ShouldBeNull();
        journal.HasPending.ShouldBeFalse();
    }

    [Fact]
    public void Discard_empties_the_journal_and_its_replacement()
    {
        var journal = new InstanceTaskJournal();
        journal.Stage(NewTask(Guid.NewGuid(), "task-1"));
        journal.ReplaceRowsOf(Guid.NewGuid());

        journal.Discard();

        journal.Pending.ShouldBeEmpty();
        journal.ReplacesRowsOf.ShouldBeNull();
    }

    [Fact]
    public void Written_rows_leave_the_journal_but_a_newer_staging_stays()
    {
        var journal = new InstanceTaskJournal();
        var transitionId = Guid.NewGuid();
        var written = NewTask(transitionId, "task-1");
        var other = NewTask(transitionId, "task-2", 2);
        journal.Stage(written);
        journal.Stage(other);
        var flushed = journal.Pending;

        var restaged = NewTask(transitionId, "task-2", 2);
        journal.Stage(restaged);
        journal.MarkWritten(flushed, replacedRowsOf: null);

        journal.Pending.ShouldHaveSingleItem().ShouldBeSameAs(restaged);
    }

    private static InstanceTask NewTask(Guid transitionId, string key, int order = 1)
        => new(Guid.NewGuid(), transitionId, key, TaskTrigger.OnExecute, order);
}

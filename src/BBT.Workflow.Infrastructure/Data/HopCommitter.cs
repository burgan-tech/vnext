using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Workflow.Execution.Persistence;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Instances;
using Microsoft.EntityFrameworkCore;

namespace BBT.Workflow.Data;

/// <inheritdoc cref="IHopCommitter" />
/// <remarks>
/// Scoped: one per hop scope. The instance row goes through the instance repository's <c>UpdateAsync</c> so the
/// repository's write rules still apply (the write-once <c>Type</c> column stays out of the UPDATE, pending
/// incidents are inserted) and EF writes the changed columns only — a column another unit of work wrote
/// set-based during the hop (a sub-state or effective-status projection) is not overwritten unless this
/// hop changed it too. New journal rows join the same <c>SaveChanges</c> as the transition record they reference,
/// so EF inserts the record first; a row a retried hop reused is updated set-based in the same transaction.
/// </remarks>
public sealed class HopCommitter(
    IAetherDbContextProvider<WorkflowDbContext> dbContextProvider,
    IInstanceRepository instanceRepository,
    IInstanceTaskRepository instanceTaskRepository,
    IInstanceDataWriteService instanceDataWriteService) : IHopCommitter
{
    private const string FlushActivityName = "Hop.Flush";

    /// <inheritdoc />
    public Task CommitAsync(
        Instance instance,
        Definitions.Workflow workflow,
        bool continuesInline = false,
        CancellationToken cancellationToken = default)
        => FlushAsync(instance, workflow, restWrites: null, continuesInline, cancellationToken);

    /// <inheritdoc />
    public Task CommitAtRestAsync(
        Instance instance,
        Definitions.Workflow workflow,
        Func<CancellationToken, Task> restWrites,
        CancellationToken cancellationToken = default)
        => FlushAsync(instance, workflow, restWrites, continuesInline: false, cancellationToken);

    private async Task FlushAsync(
        Instance instance,
        Definitions.Workflow workflow,
        Func<CancellationToken, Task>? restWrites,
        bool continuesInline,
        CancellationToken cancellationToken)
    {
        using (PipelineStepActivityHelper.StartOperationActivity(FlushActivityName))
        {
            await FlushInSpanAsync(instance, workflow, restWrites, continuesInline, cancellationToken);
        }
    }

    private async Task FlushInSpanAsync(
        Instance instance,
        Definitions.Workflow workflow,
        Func<CancellationToken, Task>? restWrites,
        bool continuesInline,
        CancellationToken cancellationToken)
    {
        var context = await dbContextProvider.GetDbContextAsync(cancellationToken);

        // Describes THIS flush only (a hop that writes no data must not inherit an earlier hop's verdict).
        instance.DataBuffer?.RecordFlushHead(false);

        // A history: none stage writes its data once, at the end of the stage — not between its inline hops.
        var writesData = instance.DataBuffer is { HasPendingChanges: true }
                         && !(continuesInline && workflow.SuppressesHistory);
        var journal = instance.TaskJournal?.Pending ?? [];
        var updatesJournal = journal.Any(staged => staged.ExistsInDatabase);

        // A plain SaveChanges is a transaction of its own. Anything written beside it — the guarded rest writes, the
        // data row under its row lock, a reused journal row's set-based update — needs one that spans them all.
        // Opened here, at the flush, never at hop start: nothing of the hop's task work runs inside it. Inside a
        // transaction somebody else opened, the commit is theirs.
        var needsTransaction = restWrites is not null || writesData || updatesJournal;
        var transaction = needsTransaction && context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var inserted = new List<InstanceTask>();
        InstanceData? written = null;
        await using (transaction)
        {
            try
            {
                // The rest-point writes go first so their in-memory consequences (the aligned status, a pending
                // ModifiedAt stamp) are part of the save that follows.
                if (restWrites is not null)
                    await restWrites(cancellationToken);

                if (writesData)
                    written = await instanceDataWriteService.WriteBufferAsync(instance, workflow, cancellationToken);

                await WriteJournalAsync(journal, inserted, cancellationToken);
                await SaveAsync(context, instance, cancellationToken);

                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                // Nothing of this flush was committed: the journal rows go back to the hop's journal only (still
                // staged there), so a second flush — the fault path's — adds them again instead of finding them Added.
                foreach (var task in inserted)
                    context.Entry(task).State = EntityState.Detached;
                throw;
            }
        }

        if (writesData)
            await instanceDataWriteService.AcceptBufferWriteAsync(instance, written, cancellationToken);
        instance.TaskJournal?.MarkWritten(journal);
    }

    /// <summary>
    /// Puts the hop's journal rows on the flush: a new row is added to the change tracker (inserted by the save, after
    /// the transition record it references), a row a retried hop reused is updated set-based.
    /// </summary>
    private async Task WriteJournalAsync(
        IReadOnlyList<StagedTask> journal,
        List<InstanceTask> inserted,
        CancellationToken cancellationToken)
    {
        foreach (var staged in journal)
        {
            if (staged.ExistsInDatabase)
            {
                await instanceTaskRepository.MarkCompletedAsync(staged.Task, cancellationToken);
                continue;
            }

            await instanceTaskRepository.InsertAsync(staged.Task, false, cancellationToken);
            inserted.Add(staged.Task);
        }
    }

    private async Task SaveAsync(WorkflowDbContext context, Instance instance, CancellationToken cancellationToken)
    {
        StampWhenWritten(context, instance);
        await instanceRepository.UpdateAsync(instance, saveChanges: true, cancellationToken);
    }

    /// <summary>
    /// The flush is the write that changes the instance row, so it carries the row's <c>ModifiedAt</c>.
    /// A stamp taken earlier in the hop (by the state change, in memory) would otherwise land after
    /// set-based stamps the hop committed in between — the long-poll arm, the guarded Busy release — and
    /// move <c>ModifiedAt</c> backwards. A row the hop did not change gets no stamp. A detached aggregate
    /// is left as it is: its save rewrites every column anyway.
    /// </summary>
    private static void StampWhenWritten(WorkflowDbContext context, Instance instance)
    {
        var entry = context.Entry(instance);
        if (entry.State is not (EntityState.Unchanged or EntityState.Modified))
            return;

        entry.DetectChanges();
        if (entry.Properties.Any(p => p.IsModified && p.Metadata.Name != nameof(Instance.Type)))
            instance.MarkModified();
    }
}

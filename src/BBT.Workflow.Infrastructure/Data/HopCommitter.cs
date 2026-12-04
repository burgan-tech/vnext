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
/// so EF inserts the record first; the rows an earlier attempt of a retried hop left are deleted set-based in the same
/// transaction, before the inserts.
/// </remarks>
public sealed class HopCommitter(
    IAetherDbContextProvider<WorkflowDbContext> dbContextProvider,
    IInstanceRepository instanceRepository,
    IInstanceTaskRepository instanceTaskRepository,
    IInstanceTransitionRepository instanceTransitionRepository,
    IInstanceDataWriteService instanceDataWriteService) : IHopCommitter
{
    private const string FlushActivityName = "Hop.Flush";

    /// <inheritdoc />
    public Task CommitAsync(
        Instance instance,
        Definitions.Workflow workflow,
        bool continuesInline = false,
        CancellationToken cancellationToken = default)
        => FlushAsync(instance, workflow, release: null, restWrites: null, continuesInline, cancellationToken);

    /// <inheritdoc />
    public Task CommitAtRestAsync(
        Instance instance,
        Definitions.Workflow workflow,
        BusyRelease? release,
        Func<CancellationToken, Task> restWrites,
        CancellationToken cancellationToken = default)
        => FlushAsync(instance, workflow, release, restWrites, continuesInline: false, cancellationToken);

    /// <inheritdoc />
    public async Task<DiscardedHop> DiscardAsync(
        Instance instance,
        InstanceTransition? record,
        CancellationToken cancellationToken = default)
    {
        var context = await dbContextProvider.GetDbContextAsync(cancellationToken);

        // Only a record still waiting for its INSERT is the fault's to write. A retry's reused record is in the database
        // (tracked Unchanged); so is one a mid-hop save already flushed (a job row's autoSave).
        var unwritten = record is not null && context.Entry(record).State == EntityState.Added ? record : null;
        var journal = instance.TaskJournal;
        var discarded = new DiscardedHop(
            unwritten,
            journal?.Pending ?? [],
            journal?.ReplacesRowsOf,
            [.. instance.GetPendingIncidents()]);

        // The flow's unit of work commits after the fault, and this DbContext serves that chain alone: every pending
        // change on it is the failed hop's (the hops before it are flushed). Clearing it is what keeps the failed hop's
        // state change, record and correlations out of that commit.
        context.ChangeTracker.Clear();
        instance.DiscardHop();
        return discarded;
    }

    /// <inheritdoc />
    public async Task<Instance> CommitFaultAsync(
        Instance hopInstance,
        DiscardedHop discarded,
        Definitions.Workflow workflow,
        Func<CancellationToken, Task<Instance>> fault,
        CancellationToken cancellationToken = default)
    {
        using (PipelineStepActivityHelper.StartOperationActivity(FlushActivityName))
        {
            return await CommitFaultInSpanAsync(hopInstance, discarded, workflow, fault, cancellationToken);
        }
    }

    private async Task<Instance> CommitFaultInSpanAsync(
        Instance hopInstance,
        DiscardedHop discarded,
        Definitions.Workflow workflow,
        Func<CancellationToken, Task<Instance>> fault,
        CancellationToken cancellationToken)
    {
        var context = await dbContextProvider.GetDbContextAsync(cancellationToken);
        var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        InstanceData? written = null;
        var writesData = hopInstance.DataBuffer is { HasPendingChanges: true };
        var inserted = new List<object>();
        Instance faulted;
        await using (transaction)
        {
            try
            {
                // The stage's data first: the reload below must see it, and the fault event carries it.
                if (writesData)
                    written = await instanceDataWriteService.WriteBufferAsync(hopInstance, workflow, cancellationToken);

                faulted = await fault(cancellationToken);

                if (discarded.Record is { } record)
                {
                    await instanceTransitionRepository.InsertAsync(record, false, cancellationToken);
                    inserted.Add(record);
                }

                await WriteJournalAsync(discarded.JournalRows, discarded.ReplacesRowsOf, inserted, cancellationToken);
                await SaveAsync(context, faulted, cancellationToken);

                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                foreach (var entity in inserted)
                    context.Entry(entity).State = EntityState.Detached;
                throw;
            }
        }

        // The discarded aggregate is not used again (the faulted reload replaces it, and that reload already holds
        // the row it read inside this transaction): only its buffer is closed, so nothing writes the data twice.
        hopInstance.DataBuffer?.MarkFlushed(written);
        return faulted;
    }

    private async Task FlushAsync(
        Instance instance,
        Definitions.Workflow workflow,
        BusyRelease? release,
        Func<CancellationToken, Task>? restWrites,
        bool continuesInline,
        CancellationToken cancellationToken)
    {
        using (PipelineStepActivityHelper.StartOperationActivity(FlushActivityName))
        {
            await FlushInSpanAsync(instance, workflow, release, restWrites, continuesInline, cancellationToken);
        }
    }

    private async Task FlushInSpanAsync(
        Instance instance,
        Definitions.Workflow workflow,
        BusyRelease? release,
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
        var replacesRowsOf = instance.TaskJournal?.ReplacesRowsOf;

        // A plain SaveChanges is a transaction of its own. Anything written beside it — the guarded rest writes, the
        // data row under its row lock, a retried hop's replaced journal rows — needs one that spans them all.
        // Opened here, at the flush, never at hop start: nothing of the hop's task work runs inside it. Inside a
        // transaction somebody else opened, the commit is theirs.
        var needsTransaction = restWrites is not null || writesData || replacesRowsOf is not null;
        var transaction = needsTransaction && context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var inserted = new List<object>();
        InstanceData? written = null;
        await using (transaction)
        {
            try
            {
                // A hop that rests and writes data sends its Busy release in the data write's lock round trip
                // (first statement, before the timeouts); its in-memory consequences are taken right after, so the
                // rest-point writes below read the outcome instead of sending the CAS.
                var releaseRidesDataWrite = writesData && release is not null;
                if (releaseRidesDataWrite)
                {
                    written = await instanceDataWriteService.WriteBufferAsync(
                        instance, workflow, cancellationToken, release);
                    await instanceRepository.AcceptBusyReleaseAsync(instance, release!, cancellationToken);
                }

                // The rest-point writes go before the save so their in-memory consequences (the aligned status, a
                // pending ModifiedAt stamp) are part of it.
                if (restWrites is not null)
                    await restWrites(cancellationToken);

                if (writesData && !releaseRidesDataWrite)
                    written = await instanceDataWriteService.WriteBufferAsync(instance, workflow, cancellationToken);

                await WriteJournalAsync(journal, replacesRowsOf, inserted, cancellationToken);
                await SaveAsync(context, instance, cancellationToken);

                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                // Nothing of this flush was committed: the journal rows go back to the hop's journal only (still
                // staged there), so the fault that follows takes them from there instead of finding them Added.
                foreach (var entity in inserted)
                    context.Entry(entity).State = EntityState.Detached;
                throw;
            }
        }

        if (writesData)
            await instanceDataWriteService.AcceptBufferWriteAsync(instance, written, cancellationToken);
        else
            instance.DataBuffer?.Checkpoint(); // a history: none hop's data stays pending; a later failure keeps it

        instance.TaskJournal?.MarkWritten(journal, replacesRowsOf);
    }

    /// <summary>
    /// Puts journal rows on the write: the rows an earlier attempt left on <paramref name="replacesRowsOf"/> are deleted
    /// first (set-based, on the write's transaction), then every row is added to the change tracker — inserted by the
    /// save, after the transition record it references.
    /// </summary>
    private async Task WriteJournalAsync(
        IReadOnlyList<InstanceTask> journal,
        Guid? replacesRowsOf,
        List<object> inserted,
        CancellationToken cancellationToken)
    {
        if (replacesRowsOf is { } transitionId)
            await instanceTaskRepository.DeleteByTransitionIdAsync(transitionId, cancellationToken);

        foreach (var task in journal)
        {
            await instanceTaskRepository.InsertAsync(task, false, cancellationToken);
            inserted.Add(task);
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

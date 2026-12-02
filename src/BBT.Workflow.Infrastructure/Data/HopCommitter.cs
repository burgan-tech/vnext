using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Workflow.Execution.Persistence;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Instances;
using Microsoft.EntityFrameworkCore;

namespace BBT.Workflow.Data;

/// <inheritdoc cref="IHopCommitter" />
/// <remarks>
/// Scoped: one per hop scope. The flush goes through the instance repository's <c>UpdateAsync</c> so the
/// repository's write rules still apply (the write-once <c>Type</c> column stays out of the UPDATE, pending
/// incidents are inserted) and EF writes the changed columns only — a column another unit of work wrote
/// set-based during the hop (a sub-state or effective-status projection) is not overwritten unless this
/// hop changed it too.
/// </remarks>
public sealed class HopCommitter(
    IAetherDbContextProvider<WorkflowDbContext> dbContextProvider,
    IInstanceRepository instanceRepository) : IHopCommitter
{
    private const string FlushActivityName = "Hop.Flush";

    /// <inheritdoc />
    public async Task CommitAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        using (PipelineStepActivityHelper.StartOperationActivity(FlushActivityName))
        {
            var context = await dbContextProvider.GetDbContextAsync(cancellationToken);
            await SaveAsync(context, instance, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task CommitAtRestAsync(
        Instance instance,
        Func<CancellationToken, Task> restWrites,
        CancellationToken cancellationToken = default)
    {
        using (PipelineStepActivityHelper.StartOperationActivity(FlushActivityName))
        {
            var context = await dbContextProvider.GetDbContextAsync(cancellationToken);

            // Inside a transaction somebody else opened, the commit is theirs.
            if (context.Database.CurrentTransaction is not null)
            {
                await restWrites(cancellationToken);
                await SaveAsync(context, instance, cancellationToken);
                return;
            }

            // Opened here, at the flush, never at hop start: nothing of the hop's task work runs inside it.
            // The rest-point writes go first so their in-memory consequences (the aligned status, a pending
            // ModifiedAt stamp) are part of the save that follows.
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            await restWrites(cancellationToken);
            await SaveAsync(context, instance, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task EnsureRecordPersistedAsync(
        InstanceTransition record,
        Instance instance,
        CancellationToken cancellationToken = default)
    {
        var context = await dbContextProvider.GetDbContextAsync(cancellationToken);
        if (context.Entry(record).State != EntityState.Added)
            return;

        using (PipelineStepActivityHelper.StartOperationActivity(FlushActivityName))
        {
            await SaveAsync(context, instance, cancellationToken);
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

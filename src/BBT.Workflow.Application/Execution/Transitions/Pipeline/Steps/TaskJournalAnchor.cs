using BBT.Workflow.Execution.Persistence;
using BBT.Workflow.Instances;

namespace BBT.Workflow.Execution.Pipeline.Steps;

/// <summary>
/// The one mid-hop flush the lifecycle task steps still make: the task journal (<c>InstanceTasks</c>)
/// commits each row in a unit of work of its own and references the transition record by foreign key,
/// so a record that so far only lives in the hop's change set is written before the hop's first task
/// runs. Goes away when the journal joins the hop's flush.
/// </summary>
internal static class TaskJournalAnchor
{
    /// <summary>
    /// Flushes the hop when its transition record is not in the database yet; a no-op otherwise (a
    /// retry's reused record, a record an earlier task step of the hop already wrote, <c>history: none</c>).
    /// </summary>
    public static Task EnsureAsync(
        IHopCommitter hopCommitter,
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!context.Items.TryGetValue(WellKnownItems.InstanceTransition, out var value)
            || value is not InstanceTransition record)
        {
            return Task.CompletedTask;
        }

        return hopCommitter.EnsureRecordPersistedAsync(record, context.Instance, cancellationToken);
    }
}

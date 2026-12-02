using BBT.Workflow.Instances;

namespace BBT.Workflow.Execution.Persistence;

/// <summary>
/// The one writer of a transition hop. Lifecycle steps mutate the change-tracked instance and the
/// transition record in memory, task outputs merge into the hop's in-memory data
/// (<see cref="Instance.DataBuffer"/>) and task journal rows are staged on <see cref="Instance.TaskJournal"/>; the
/// committer writes all of it in ONE database transaction when the hop ends: the hop's data as one
/// <c>InstancesData</c> version (its head checked under the instance row lock), one <c>InstanceTasks</c> row per task,
/// the instance row (changed columns only) and the transition record (docs/architecture/workflow-execution-pipeline.md
/// § Hop flush).
/// </summary>
/// <remarks>
/// No transaction is open while the hop runs its tasks: the physical transaction is the flush itself.
/// The Busy flag taken at admission, not a database lock, keeps a second writer out of the hop. What the flush wrote
/// is taken into the aggregate (latest data row, rebased buffer, cleared journal) only after the commit, so a flush
/// that fails leaves the hop's changes in memory and can be written again by the fault path.
/// </remarks>
public interface IHopCommitter
{
    /// <summary>
    /// Writes everything this hop changed: the hop's data, its task journal, the instance row (changed columns only),
    /// the transition record and any other row tracked on the flow's unit of work.
    /// </summary>
    /// <param name="instance">The hop's change-tracked instance.</param>
    /// <param name="workflow">The instance's workflow definition (the data's master schema; <c>history</c> mode).</param>
    /// <param name="continuesInline">
    /// <c>true</c> when an inline follow-up hop runs next on the same instance: a <c>history: none</c> stage keeps its
    /// data buffered for the stage's single write. Every other flush writes the data.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task CommitAsync(
        Instance instance,
        Definitions.Workflow workflow,
        bool continuesInline = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the hop that ends at a rest point. <paramref name="restWrites"/> — the guarded
    /// Busy→Active release and its in-memory consequences — runs inside the flush's transaction,
    /// before the save, so the resting status commits atomically with the state it rests in. A lost
    /// guard is reported by <paramref name="restWrites"/> itself and never overwritten by the save.
    /// </summary>
    /// <param name="instance">The hop's change-tracked instance.</param>
    /// <param name="workflow">The instance's workflow definition.</param>
    /// <param name="restWrites">The set-based rest-point writes; they run on the flush's transaction.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task CommitAtRestAsync(
        Instance instance,
        Definitions.Workflow workflow,
        Func<CancellationToken, Task> restWrites,
        CancellationToken cancellationToken = default);
}

using BBT.Workflow.Instances;

namespace BBT.Workflow.Execution.Persistence;

/// <summary>
/// The one writer of a transition hop. Lifecycle steps mutate the change-tracked instance and the
/// transition record in memory; the committer sends everything the hop changed on the flow's unit of
/// work in a single <c>SaveChanges</c> — one database transaction, its commands batched — when the hop
/// ends (docs/architecture/workflow-execution-pipeline.md § Hop flush).
/// </summary>
/// <remarks>
/// No transaction is open while the hop runs its tasks: the physical transaction is the flush itself.
/// The Busy flag taken at admission, not a database lock, keeps a second writer out of the hop.
/// </remarks>
public interface IHopCommitter
{
    /// <summary>
    /// Writes everything this hop changed: the instance row (changed columns only), the transition
    /// record and any other row tracked on the flow's unit of work.
    /// </summary>
    /// <param name="instance">The hop's change-tracked instance.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task CommitAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the hop that ends at a rest point. <paramref name="restWrites"/> — the guarded
    /// Busy→Active release and its in-memory consequences — runs inside the flush's transaction,
    /// before the save, so the resting status commits atomically with the state it rests in. A lost
    /// guard is reported by <paramref name="restWrites"/> itself and never overwritten by the save.
    /// </summary>
    /// <param name="instance">The hop's change-tracked instance.</param>
    /// <param name="restWrites">The set-based rest-point writes; they run on the flush's transaction.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task CommitAtRestAsync(
        Instance instance,
        Func<CancellationToken, Task> restWrites,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes sure the transition record exists in the database before the hop's first task journal row
    /// is written. The journal (<c>InstanceTasks</c>) still commits in units of its own and references
    /// the record by foreign key, so a record that only lives in this hop's change set is flushed here,
    /// together with whatever else the hop changed so far. A record that is already persisted — reused
    /// by a retry, or flushed by an earlier task step of the same hop — costs nothing.
    /// </summary>
    /// <param name="record">The hop's transition record.</param>
    /// <param name="instance">The hop's change-tracked instance.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task EnsureRecordPersistedAsync(
        InstanceTransition record,
        Instance instance,
        CancellationToken cancellationToken = default);
}

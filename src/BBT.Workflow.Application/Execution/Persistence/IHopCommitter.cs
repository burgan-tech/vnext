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
/// is taken into the aggregate (latest data row, rebased buffer, cleared journal) only after the commit.
/// <para>
/// A hop that FAILS is discarded (<see cref="DiscardAsync"/>): nothing of its work is written — no data, no state
/// change. The fault then writes, in a transaction of its own (<see cref="CommitFaultAsync"/>), the instance Faulted at
/// its last committed state, the failure's incident, the failed hop's record (unfinished, so retry re-runs it) and the
/// journal rows of the tasks it ran (diagnostic evidence; a retry's write replaces them).
/// </para>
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
    /// <para>
    /// When the hop decided on a release (<paramref name="release"/>) and writes data, the release's CAS travels in
    /// the data write's lock round trip (<see cref="IInstanceDataWriteService.WriteBufferAsync"/>) and its in-memory
    /// consequences are taken before <paramref name="restWrites"/> runs, which then reads its outcome instead of
    /// sending it. A hop that writes no data leaves the CAS to <paramref name="restWrites"/>.
    /// </para>
    /// </summary>
    /// <param name="instance">The hop's change-tracked instance.</param>
    /// <param name="workflow">The instance's workflow definition.</param>
    /// <param name="release">The guarded Busy release the rest point decided on, or null.</param>
    /// <param name="restWrites">The set-based rest-point writes; they run on the flush's transaction.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task CommitAtRestAsync(
        Instance instance,
        Definitions.Workflow workflow,
        BusyRelease? release,
        Func<CancellationToken, Task> restWrites,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Throws away a failed hop: every change it left on the flow's unit of work (the instance's state, key, tags, the
    /// transition record, a SubFlow correlation — nothing tracked there is committed by that unit of work afterwards),
    /// its data appends (the buffer rolls back to the last completed hop of the stage), its journal, incidents and events.
    /// Returns what the fault writes in their place.
    /// </summary>
    /// <param name="instance">The failed hop's instance.</param>
    /// <param name="record">
    /// The hop's transition record, if it built one. It is handed to the fault only when it is not in the database yet
    /// (a record a retry reused, or one a mid-hop save already wrote, is left as it is).
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<DiscardedHop> DiscardAsync(
        Instance instance,
        InstanceTransition? record,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a fault in ONE transaction: the data the stage still holds for its completed hops (a <c>history: none</c>
    /// stage only — every other hop's data is written by its own flush), then <paramref name="fault"/> (reload the
    /// instance and fault it; it sees that data), the failed hop's record and journal rows (replacing an earlier
    /// attempt's rows) and the faulted instance with its incidents.
    /// </summary>
    /// <param name="hopInstance">The discarded hop's instance: owner of the stage's data buffer.</param>
    /// <param name="discarded">What <see cref="DiscardAsync"/> returned.</param>
    /// <param name="workflow">The instance's workflow definition.</param>
    /// <param name="fault">Loads the instance to fault on this unit of work and faults it; returns it.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The faulted instance, as written.</returns>
    Task<Instance> CommitFaultAsync(
        Instance hopInstance,
        DiscardedHop discarded,
        Definitions.Workflow workflow,
        Func<CancellationToken, Task<Instance>> fault,
        CancellationToken cancellationToken = default);
}

/// <summary>What a discarded hop leaves for the fault that follows it (<see cref="IHopCommitter.DiscardAsync"/>).</summary>
/// <param name="Record">The hop's transition record, not in the database yet; null when there is none to write.</param>
/// <param name="JournalRows">The journal rows of the tasks the hop ran, the failing one included.</param>
/// <param name="ReplacesRowsOf">The record whose earlier rows these replace (a retried hop); null otherwise.</param>
/// <param name="Incidents">The incidents the hop recorded for its failure.</param>
public sealed record DiscardedHop(
    InstanceTransition? Record,
    IReadOnlyList<InstanceTask> JournalRows,
    Guid? ReplacesRowsOf,
    IReadOnlyList<InstanceIncident> Incidents);

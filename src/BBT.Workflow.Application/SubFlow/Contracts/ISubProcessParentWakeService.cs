namespace BBT.Workflow.SubFlow;

/// <summary>
/// The fan-in wake of vnext#1259: when a SubProcess (<c>P</c>) child a waiting state names in
/// <c>wakeOnSubProcessEnd</c> ends, the parent's automatic transitions in that state are re-evaluated once, through
/// the normal admission compare-and-sets, and never beside a hop that owns the parent.
/// </summary>
/// <remarks>
/// <para>
/// The child's end leaves its correlation closed but unsettled — the wake is owed. A wake settles the ends it covered:
/// those its evaluation read (no winner, or a winner that was handed off), those the parent's current state does not
/// wait on (a later hop reads them, already closed), and every end of a parent that has itself ended. It leaves them
/// unsettled when a hop owns the parent: that owner re-checks the parent's unsettled ends once it comes to rest
/// (<see cref="AfterRestAsync"/>).
/// </para>
/// <para>
/// The evaluation is a non-owning resume of the parent from <c>ClearBusyOnResumeStep</c> (no transition record, no
/// data, no status change, no timer re-arm). A winner is handed off exactly like an updateData continuation's: a
/// reserve from Active guarded by the state, or the claim of a parked Busy row (<see cref="Instances.InstanceParkedMarker"/>).
/// </para>
/// </remarks>
public interface ISubProcessParentWakeService
{
    /// <summary>
    /// Wakes <paramref name="request"/>'s parent for its owed SubProcess ends. Loops over the parent's unsettled ends
    /// (a winner's chain may end more children while it runs) at most a few passes. A wake already running for the
    /// same parent in this async flow returns at once — it loops itself.
    /// </summary>
    /// <exception cref="SubProcessWakeFailedException">
    /// The evaluation failed, or owed ends were left after the last pass; the ends stay unsettled for a redelivery.
    /// </exception>
    Task WakeAsync(SubProcessWakeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// The owner's rest re-check: called by the transition runner after a run that owned (or may have owned) the parent
    /// of a flow that declares <c>wakeOnSubProcessEnd</c> ended — on every exit, the failed ones included. Wakes the
    /// parent for any end a wake deferred while that run owned it, wherever the parent came to rest. Never throws: the
    /// run already committed.
    /// </summary>
    Task AfterRestAsync(SubProcessWakeRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A request to wake a parent for its owed SubProcess ends (vnext#1259).</summary>
/// <param name="Domain">The parent's domain.</param>
/// <param name="Flow">The parent's flow key.</param>
/// <param name="ParentInstanceId">The parent instance.</param>
/// <param name="Headers">Headers for the evaluation (the carried-header policy of a child's end); empty when none.</param>
public sealed record SubProcessWakeRequest(
    string Domain,
    string Flow,
    Guid ParentInstanceId,
    IReadOnlyDictionary<string, string?>? Headers = null);

/// <summary>The evaluation of a SubProcess wake failed (vnext#1259); the owed ends stay unsettled.</summary>
public sealed class SubProcessWakeFailedException(Guid parentInstanceId, string? errorCode, string? message)
    : Exception($"SubProcess wake of instance {parentInstanceId} failed: {errorCode} {message}")
{
    /// <summary>The parent instance.</summary>
    public Guid ParentInstanceId { get; } = parentInstanceId;

    /// <summary>The evaluation's error code.</summary>
    public string? ErrorCode { get; } = errorCode;
}

namespace BBT.Workflow.Instances;

/// <summary>
/// Outcome of an attempt to mark an instance as Busy.
/// </summary>
public enum BusyMarkOutcome
{
    /// <summary>The instance was transitioned to Busy.</summary>
    Marked = 0,

    /// <summary>The instance was already Busy — a transition is queued or executing.</summary>
    AlreadyBusy = 1,

    /// <summary>No mark applied: the instance was not found or is Completed.</summary>
    Skipped = 2
}

/// <summary>
/// Manages the Busy status of workflow instances with isolated transactions.
/// Consolidates pre-pipeline busy marking, async pre-enqueue marking, and SubFlow chain propagation.
/// </summary>
public interface IInstanceBusyManager
{
    /// <summary>
    /// Marks a single instance as Busy in an isolated RequiresNew transaction.
    /// Idempotent: silently no-ops when the instance is already Busy, Completed, or not found.
    /// </summary>
    /// <returns>
    /// True when this call actually changed the status. Callers that may have to compensate the
    /// flip need it: releasing a Busy that was already held by someone else would free another
    /// owner's instance.
    /// </returns>
    Task<bool> MarkBusyAsync(Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The reserved cancel's takeover of a Faulted instance (vnext#1252): Faulted → Busy, its open
    /// incidents resolved and its open transition records closed as failed, all in one transaction, applied
    /// in memory on <paramref name="instance"/> as well. Nothing is written when the instance is no longer
    /// Faulted — a retry or another cancel took it first.
    /// </summary>
    /// <param name="instance">The caller's tracked copy, with its incidents loaded. After the takeover commits, its
    /// change-tracker baseline is aligned (<c>IInstanceRepository.AcceptPersistedStatusAsync</c>), so the caller's
    /// own commit does not write the pre-takeover columns again.</param>
    /// <returns>True when this call took the instance over; false when it was no longer Faulted.</returns>
    Task<bool> TryUnfaultIntoBusyAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks an instance as Busy and propagates down the active SubFlow chain via the
    /// instance command gateway (cross-domain capable).
    /// Idempotent: silently no-ops when the instance is already Busy or Completed.
    /// </summary>
    /// <returns>
    /// The status a client polling <paramref name="instanceId"/> would observe once the walk reached
    /// the bottom of the chain — the leaf's status, or this instance's own when it has no active
    /// SubFlow. Null when nothing could be determined (instance gone, or a cross-domain hop whose
    /// far side reported no status); a null must never be read as Busy. Every visited level's
    /// <see cref="Instance.EffectiveStatus"/> is stamped with it on the way back up.
    /// </returns>
    Task<InstanceStatus?> MarkBusyWithPropagationAsync(Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to mark an instance as Busy with SubFlow propagation, reporting the prior state.
    /// Unlike <see cref="MarkBusyWithPropagationAsync"/>, an already-Busy instance short-circuits
    /// with <see cref="BusyMarkOutcome.AlreadyBusy"/> (no propagation) so callers can reject the
    /// request instead of silently proceeding.
    /// </summary>
    Task<BusyMarkOutcome> TryMarkBusyWithPropagationAsync(Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="TryMarkBusyWithPropagationAsync(Guid,CancellationToken)"/> for a caller that has
    /// just loaded the aggregate (the pipeline's admission): the CAS runs straight away instead of
    /// re-reading the row, and the subflow to propagate to is taken from
    /// <paramref name="loaded"/>'s open correlations. The row is read only when the CAS loses, to
    /// tell <see cref="BusyMarkOutcome.Skipped"/> (terminal or gone) from
    /// <see cref="BusyMarkOutcome.AlreadyBusy"/> exactly as the re-reading overload would.
    /// </summary>
    Task<BusyMarkOutcome> TryMarkBusyWithPropagationAsync(Instance loaded, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="TryMarkBusyWithPropagationAsync(Instance,CancellationToken)"/> guarded by the state as well
    /// (vnext#1259): the flip happens only while the row is Active in <paramref name="expectedState"/>. Used by a
    /// SubProcess wake, whose winner was evaluated in that state; a parent that moved on is not reserved.
    /// </summary>
    Task<BusyMarkOutcome> TryMarkBusyInStateWithPropagationAsync(
        Instance loaded, string expectedState, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a reservation whose follow-up work never ran (compensation): settles Busy back
    /// to Active. No-ops when the instance is not Busy or is Completed. Must be called under
    /// the short status lock and only by the accept path that performed the reserve.
    /// </summary>
    /// <param name="effectiveStatus">Written with the flip when the caller knows this instance owns
    /// the client-visible status (no active SubFlow below it); omitted otherwise.</param>
    Task<bool> TryReleaseAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default,
        InstanceStatus? effectiveStatus = null);

    /// <summary>
    /// Compensating mirror of <see cref="MarkBusyWithPropagationAsync"/>: walks the active SubFlow
    /// chain and settles back to Active only the instances the chain reserve actually flipped.
    /// <para>
    /// An instance holding an open SubFlow correlation is Busy for that subflow's whole lifetime by
    /// design (<c>Instance.AddCorrelation</c>), so the chain reserve never flipped it and this
    /// release must NOT clear it — it only recurses past it. Effectively only the leaf is released.
    /// Same rule the settlement path re-checks before resolving a deferred Active status.
    /// </para>
    /// </summary>
    Task ReleaseWithPropagationAsync(Guid instanceId, CancellationToken cancellationToken = default);
}

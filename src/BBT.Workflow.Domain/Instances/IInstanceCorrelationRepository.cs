using BBT.Aether.Domain.Repositories;

namespace BBT.Workflow.Instances;

/// <summary>
/// Repository interface for managing workflow instance correlations.
/// This interface provides data access methods for handling parent-child relationships
/// between workflow instances, particularly for SubFlow and SubProcess scenarios.
/// </summary>
public interface IInstanceCorrelationRepository : IRepository<InstanceCorrelation, Guid>
{
    /// <summary>
    /// Finds all correlations where the specified instance ID is the parent instance.
    /// Includes both active and completed correlations for building full instance-correlation trees.
    /// </summary>
    /// <param name="parentInstanceId">The unique identifier of the parent workflow instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>
    /// A task representing the asynchronous operation.
    /// The result contains all correlations where the instance is a parent (active and completed).
    /// </returns>
    /// <summary>
    /// The parent's SubProcess (<c>P</c>) correlations that are closed but not yet settled — the ends a SubProcess wake
    /// still owes the parent (vnext#1259). A <c>P</c> nobody waits on is settled when it closes, so it never appears
    /// here. No tracking; ordered by closing time.
    /// </summary>
    Task<List<InstanceCorrelation>> GetUnsettledEndedSubProcessesAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default);

    Task<List<InstanceCorrelation>> GetByParentAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The same read as <see cref="GetByParentAsync"/> for MANY parents at once — one statement for
    /// a whole level of a correlation tree instead of one per node.
    /// </summary>
    /// <remarks>
    /// All parents must live in the schema the caller has switched <c>ICurrentSchema</c> to, which
    /// is what makes a single statement correct: a level of the tree is grouped by flow before it
    /// gets here. Callers group the answer by <see cref="InstanceCorrelation.ParentInstanceId"/>;
    /// a parent with no children simply contributes no rows, so the result is NOT padded and its
    /// length says nothing about how many parents were asked for.
    /// </remarks>
    /// <param name="parentInstanceIds">The parent instances to read children for.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>Every correlation (active and completed) whose parent is in the set.</returns>
    Task<List<InstanceCorrelation>> GetByParentsAsync(
        IReadOnlyCollection<Guid> parentInstanceIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds active correlations where the specified instance ID is the parent instance.
    /// This method is used to identify all active child flows for a given parent workflow.
    /// </summary>
    /// <param name="parentInstanceId">The unique identifier of the parent workflow instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>
    /// A task representing the asynchronous operation.
    /// The result contains a collection of active correlations where the instance is a parent.
    /// </returns>
    Task<List<InstanceCorrelation>> GetActiveByParentAsync(
        Guid parentInstanceId, 
        CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Checks whether there are any active SubFlow correlations for the specified parent instance.
    /// This method provides a fast existence check without retrieving the actual correlation records.
    /// </summary>
    /// <param name="parentInstanceId">The unique identifier of the parent workflow instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>
    /// A task representing the asynchronous operation.
    /// The result contains true if any active SubFlow correlations exist for the parent instance, false otherwise.
    /// </returns>
    Task<bool> AnyActiveSubFlowByParentAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Finds the active SubFlow correlation for the specified parent instance.
    /// This method retrieves the correlation record linking a parent workflow to its active SubFlow.
    /// </summary>
    /// <param name="parentInstanceId">The unique identifier of the parent workflow instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>
    /// A task representing the asynchronous operation.
    /// The result contains the active SubFlow correlation if found, null if no active SubFlow exists for the parent.
    /// </returns>
    Task<InstanceCorrelation?> FindActiveSubFlowByParentAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only variant of <see cref="FindActiveSubFlowByParentAsync"/> (AsNoTracking) for read paths
    /// that only need the child's identity, such as the data function's per-poll SubFlow probe.
    /// </summary>
    /// <param name="parentInstanceId">The unique identifier of the parent workflow instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>The untracked active SubFlow correlation, or null when the parent has none.</returns>
    Task<InstanceCorrelation?> FindActiveSubFlowByParentAsReadOnlyAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Finds a correlation by SubFlow instance ID.
    /// This method is used when a SubFlow or SubProcess completes to find the correlation record
    /// linking it to the parent workflow.
    /// </summary>
    /// <param name="subInstanceId">The unique identifier of the SubFlow or SubProcess instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>
    /// A task representing the asynchronous operation.
    /// The result contains the correlation record if found, null otherwise.
    /// </returns>
    Task<InstanceCorrelation?> FindBySubInstanceIdAsync(
        Guid subInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only reverse lookup: finds the correlation where the given instance is the sub-flow child.
    /// Additive monitor-support method (AsNoTracking). Does not alter FindBySubInstanceIdAsync.
    /// </summary>
    /// <param name="subInstanceId">The unique identifier of the sub-flow child instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>
    /// A task representing the asynchronous operation.
    /// The result contains the correlation record if found, null otherwise.
    /// </returns>
    Task<InstanceCorrelation?> FindBySubInstanceIdAsReadOnlyAsync(
        Guid subInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Durably pins the correlation to the child's resolved flow version. A single-column write, so a
    /// child that already completed (and settled the correlation in its own scope while the start call
    /// was still running) is never overwritten by a stale tracked copy. When the caller has already
    /// pinned a copy tracked by the same context, its two pinned columns are accepted as persisted, so
    /// the unit of work's final save does not write them a second time.
    /// </summary>
    Task<bool> TryPinSubFlowVersionAsync(
        Guid correlationId,
        string resolvedVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a SubProcess correlation whose child's start failed (or whose own record write failed), in one statement
    /// and only while it is still open: an end that already closed it (a start whose answer was lost although the child
    /// ran) keeps it. Database only — the tracked copy is left to <see cref="ForgetUnstartedSubProcessAsync"/>.
    /// </summary>
    /// <returns>Whether the open correlation was deleted.</returns>
    Task<bool> TryDeleteOpenSubProcessAsync(
        Guid correlationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes a SubProcess correlation of a child that was never started out of the hop's context and out of its parent
    /// aggregate (<see cref="Instance.RemoveUnstartedSubProcess"/>) in one synchronous section, so no later save of the
    /// shared context writes it (back). Touches no database row: call it after the row was deleted, or after a record
    /// whose own save failed (pending insert).
    /// </summary>
    Task ForgetUnstartedSubProcessAsync(Instance parent, Guid correlationId);

    /// <summary>
    /// Durably marks a completed correlation as fully settled. The terminal outcome predicate
    /// prevents a stale delivery from settling a correlation won by a different outcome.
    /// </summary>
    Task<bool> TryMarkSettledAsync(
        Guid subInstanceId,
        SubItemTerminalOutcome outcome,
        DateTime settledAt,
        CancellationToken cancellationToken = default);
}

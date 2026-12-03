using BBT.Aether.Domain.Repositories;
using BBT.Workflow.Definitions;

namespace BBT.Workflow.Instances;

/// <summary>
/// Repository for managing InstanceTask entities.
/// </summary>
public interface IInstanceTaskRepository : IRepository<InstanceTask, Guid>
{
    /// <summary>
    /// Gets all instance tasks for a specific transition.
    /// </summary>
    /// <param name="transitionId">The transition ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of instance tasks.</returns>
    Task<List<InstanceTask>> GetByTransitionIdAsync(
        Guid transitionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all instance tasks for a SET of transitions in one query. Read-only (AsNoTracking),
    /// ordered by <c>StartedAt</c>. Exists so timeline-style readers batch instead of issuing one
    /// query per transition (the Monitor instance timeline used to be an N+1).
    /// </summary>
    /// <param name="transitionIds">The transition IDs.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>All matching tasks; group by <see cref="InstanceTask.TransitionId"/> caller-side.</returns>
    Task<List<InstanceTask>> GetByTransitionIdsAsync(
        IReadOnlyCollection<Guid> transitionIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a single instance task by its unique identifier.
    /// Non-tracking (AsNoTracking) — intended for read-only monitoring queries only.
    /// </summary>
    /// <param name="id">The task entity ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The matching task, or null if none exists.</returns>
    Task<InstanceTask?> GetByIdAsReadOnlyAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes, set-based and at once (no change tracker), every journal row of <paramref name="transitionId"/>: the rows
    /// an earlier attempt of a retried hop left. A transition record's journal is the rows of its latest attempt, so the
    /// retry's write calls this inside its own transaction before it inserts its rows.
    /// </summary>
    /// <param name="transitionId">The transition record whose rows are replaced.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task DeleteByTransitionIdAsync(
        Guid transitionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: per-task execution aggregation across the current schema (additive, monitor-only).
    /// </summary>
    /// <param name="since">
    /// Lower bound on <c>StartedAt</c>. Bounds the aggregation's scan — without it the GROUP BY
    /// reads the whole (append-only, unbounded) table. Null means unbounded, for callers that
    /// explicitly want the all-time view.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<TaskExecutionStat>> GetTaskStatsAsync(
        DateTime? since = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: returns all tasks belonging to the given instance, joined with their parent
    /// transition's definition key and state context. Ordered by <c>StartedAt</c> ascending.
    /// Additive — monitor-only.
    /// </summary>
    Task<List<InstanceTaskRow>> GetByInstanceIdAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: the instance's full task journal in execution order (StartedAt ascending), joined
    /// with each task's parent transition context. Backs the public tasks function. Selects
    /// only the metadata columns — the jsonb payloads stay in the database (the Faulted rows'
    /// Response is the one conditional exception, see <see cref="InstanceTaskHistoryRow"/>).
    /// </summary>
    Task<List<InstanceTaskHistoryRow>> GetHistoryByInstanceIdAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: the identity of the task journal row <paramref name="taskId"/> — but only when
    /// that task belongs to <paramref name="instanceId"/>. Returns null otherwise, so the
    /// actions function cannot serve a task across instances.
    /// </summary>
    Task<InstanceTaskRef?> GetRefForInstanceAsync(
        Guid instanceId,
        Guid taskId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: the metrics columns of every task belonging to the given SET of transition rows,
    /// ordered by <c>StartedAt</c> then <c>Id</c>. Backs the transition/state <c>metrics</c>
    /// endpoints (vnext-client-sdk-core#60). Like <see cref="GetHistoryByInstanceIdAsync"/> it
    /// projects columns in SQL so the jsonb payloads never leave the database (the Faulted rows'
    /// Response is the one conditional exception, see <see cref="InstanceTaskMetricsRow"/>). Group
    /// the result by <see cref="InstanceTaskMetricsRow.TransitionId"/> caller-side.
    /// </summary>
    Task<List<InstanceTaskMetricsRow>> GetMetricsRowsByTransitionIdsAsync(
        IReadOnlyCollection<Guid> transitionIds,
        CancellationToken cancellationToken = default);
}

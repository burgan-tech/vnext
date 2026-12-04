using System.Runtime.CompilerServices;
using BBT.Aether.Uow;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;

namespace BBT.Workflow.Tasks.Persistence.Strategies;

/// <summary>
/// Task journal (<c>InstanceTasks</c>) persistence for the tasks of a workflow hop (origin <see cref="TaskExecutionOrigin.Flow"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Written by the hop's flush, not here.</b> A completed or faulted task stages its final row — status, business
/// status, request/response and timings — on the hop's <see cref="InstanceTaskJournal"/>; <c>IHopCommitter</c> writes
/// every staged row in the same transaction as the instance, the transition record and the hop's data. A task branch
/// therefore never touches the DbContext to journal itself, and the row's visibility follows the hop's commit: a hop
/// that commits has all of its rows, a hop interrupted by a crash has none.
/// </para>
/// <para>
/// The retry probe stays: a retried hop reuses its original transition record, so a row a previous attempt committed
/// is found here and the flush updates it instead of inserting a second one under the same
/// <see cref="InstanceTask.ExecutionKey"/> (<c>UX_InstanceTasks_ExecutionKey</c>).
/// </para>
/// </remarks>
public sealed class StandardTaskPersistenceStrategy(
    IInstanceTaskRepository instanceTaskRepository,
    IUnitOfWorkManager unitOfWorkManager) : ITaskPersistenceStrategy
{
    /// <summary>
    /// Journal entities known to exist in the database — a row the retry probe found and reused. Static because a
    /// parallel branch resolves its own (scoped) strategy: the probe and the completion of one task may run on two
    /// instances of this class.
    /// </summary>
    private static readonly ConditionalWeakTable<InstanceTask, object> PersistedRows = new();

    private static readonly object Persisted = new();

    /// <summary>
    /// Determines if this strategy should handle the task persistence.
    /// Returns true for the tasks of a workflow hop.
    /// </summary>
    /// <param name="origin">The component that initiated task execution.</param>
    /// <returns>True if the task should be persisted to database, false otherwise.</returns>
    public bool CanHandle(TaskExecutionOrigin origin)
    {
        return origin == TaskExecutionOrigin.Flow;
    }

    /// <summary>
    /// Resolves the journal entity a task execution writes to: on a retry, the row a previous
    /// attempt already persisted (found by its <see cref="InstanceTask.ExecutionKey"/>); otherwise
    /// the caller's new entity, which is NOT written here — the hop's flush inserts it once, with its final state.
    /// </summary>
    /// <param name="instanceTask">The InstanceTask of this execution.</param>
    /// <param name="taskTrigger">
    /// The hook this occurrence runs under. Folded into the idempotency probe's key alongside
    /// <paramref name="order"/> so the probe targets this specific occurrence, not just the
    /// (transition, task) pair — see <see cref="InstanceTask.ExecutionKey"/>.
    /// </param>
    /// <param name="order">The occurrence's execution order within its hook.</param>
    /// <param name="skipLookup">
    /// True when the transition record is new in this pipeline run — no journal row can exist for its id, so the
    /// probe would be a guaranteed-empty SELECT per task. Retries pass false and keep the probe, which finds and
    /// reuses the previous attempt's row (including legacy rows without an <c>ExecutionKey</c>).
    /// </param>
    /// <param name="cancellationToken">Cancellation token for async operation control.</param>
    public async Task<InstanceTask> HandleCreationAsync(
        InstanceTask instanceTask,
        TaskTrigger taskTrigger,
        int order,
        bool skipLookup = false,
        CancellationToken cancellationToken = default)
    {
        if (skipLookup)
            return instanceTask;

        // A unit of work of its own: the probe can run on a parallel branch, which must not touch the hop's
        // DbContext. No database transaction — task execution for one instance is serialized by the Busy flag.
        await using var uow = unitOfWorkManager.Begin(new UnitOfWorkOptions
        {
            Scope = UnitOfWorkScopeOption.RequiresNew
        });

        var existing = await instanceTaskRepository.FindByTransitionAndTaskAsync(
            instanceTask.TransitionId,
            instanceTask.TaskId,
            taskTrigger,
            order,
            cancellationToken);
        await uow.CommitAsync(cancellationToken);

        if (existing is null)
            return instanceTask;

        PersistedRows.AddOrUpdate(existing, Persisted);
        return existing;
    }

    /// <summary>
    /// Stages the row with its final state on the hop's journal: an INSERT at the flush for a task executed for the
    /// first time, a set-based UPDATE of the completion columns for a row a retry reused.
    /// </summary>
    /// <param name="instanceTask">The InstanceTask with its final state.</param>
    /// <param name="journal">The running hop's journal.</param>
    /// <exception cref="InvalidOperationException">No journal: a workflow task runs only inside a transition hop.</exception>
    public void HandleCompletion(InstanceTask instanceTask, InstanceTaskJournal? journal)
    {
        if (journal is null)
        {
            throw new InvalidOperationException(
                $"Task '{instanceTask.TaskId}' completed outside a transition hop: there is no task journal to stage its row on.");
        }

        journal.Stage(instanceTask, existsInDatabase: PersistedRows.TryGetValue(instanceTask, out _));
    }
}

using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;

namespace BBT.Workflow.Tasks.Persistence.Strategies;

/// <summary>
/// Task journal (<c>InstanceTasks</c>) persistence for the tasks of a workflow hop (origin <see cref="TaskExecutionOrigin.Flow"/>).
/// </summary>
/// <remarks>
/// <b>Written by the hop's write, not here.</b> A completed or faulted task stages its final row — status, business
/// status, request/response and timings — on the hop's <see cref="InstanceTaskJournal"/>; <c>IHopCommitter</c> writes
/// every staged row in the same transaction as the instance, the transition record and the hop's data, or — when the hop
/// fails — together with the fault. A task branch therefore never touches the DbContext to journal itself, and nothing is
/// looked up per task: a retry re-runs every task of the faulted hop and its write replaces the rows the earlier attempt
/// left (<see cref="InstanceTaskJournal.ReplaceRowsOf"/>).
/// </remarks>
public sealed class StandardTaskPersistenceStrategy : ITaskPersistenceStrategy
{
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
    /// Stages the row with its final state on the hop's journal; the hop's write inserts it.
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

        journal.Stage(instanceTask);
    }
}

using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;

namespace BBT.Workflow.Tasks.Persistence;

/// <summary>
/// Strategy interface for handling task persistence based on different trigger types.
/// This interface enables different persistence behaviors for various TaskTrigger scenarios
/// while maintaining separation of concerns and following SOLID principles.
/// </summary>
public interface ITaskPersistenceStrategy
{
    /// <summary>
    /// Determines if this strategy should handle the given task execution context.
    /// </summary>
    /// <param name="origin">The component that initiated task execution.</param>
    /// <returns>True if this strategy should handle the task, false otherwise.</returns>
    bool CanHandle(TaskExecutionOrigin origin);

    /// <summary>
    /// Hands the completed (or faulted) InstanceTask to the hop's journal, if this origin keeps one. Nothing is
    /// written here: the hop's flush writes the staged row together with the rest of the hop.
    /// </summary>
    /// <param name="instanceTask">The InstanceTask with its final state.</param>
    /// <param name="journal">The running hop's journal (shared by every snapshot of the instance).</param>
    void HandleCompletion(InstanceTask instanceTask, InstanceTaskJournal? journal);
}

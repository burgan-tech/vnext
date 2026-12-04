using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;

namespace BBT.Workflow.Tasks.Persistence.Strategies;

/// <summary>
/// Extension implementation of task persistence strategy that skips database persistence
/// for Extension task execution scenarios.
/// </summary>
/// <remarks>
/// This strategy is used for extension tasks that should not be persisted to the database.
/// Extension tasks are typically used for data enrichment purposes and don't need to be
/// part of the permanent workflow execution history.
/// </remarks>
public sealed class ExtensionTaskPersistenceStrategy : ITaskPersistenceStrategy
{
    /// <summary>
    /// Determines if this strategy should handle the task persistence.
    /// Returns true only for Extension TaskTrigger type.
    /// </summary>
    /// <param name="origin">The component that initiated task execution.</param>
    /// <returns>True if the task trigger is Extension, false otherwise.</returns>
    public bool CanHandle(TaskExecutionOrigin origin)
    {
        return origin is TaskExecutionOrigin.Function or TaskExecutionOrigin.Extension;
    }

    /// <summary>
    /// Extension and function tasks keep no journal: nothing is staged.
    /// </summary>
    /// <param name="instanceTask">The InstanceTask (not persisted for Extension tasks).</param>
    /// <param name="journal">Ignored — nothing is persisted.</param>
    public void HandleCompletion(InstanceTask instanceTask, InstanceTaskJournal? journal)
    {
        // Extension tasks are not persisted to database
    }
}

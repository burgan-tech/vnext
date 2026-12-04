using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

namespace BBT.Workflow.Tasks.Coordinator;

/// <summary>
/// Extended task coordinator interface that provides detailed execution results
/// for Error Boundary integration.
/// </summary>
/// <remarks>
/// This interface extends the base ITaskCoordinator with methods that return
/// detailed execution information including task errors for Error Boundary
/// policy resolution.
/// </remarks>
public interface ITaskCoordinatorExtended : ITaskCoordinator
{
    /// <summary>
    /// Coordinates a collection of tasks and returns detailed execution results
    /// including task-level error information for Error Boundary handling.
    /// </summary>
    /// <param name="onExecuteTasks">Collection of tasks to be coordinated.</param>
    /// <param name="instanceTransitionId">The instance transition context. Can be null for extension tasks.</param>
    /// <param name="taskTrigger">The trigger type that initiated the task execution.</param>
    /// <param name="context">The script execution context containing instance data and task responses.</param>
    /// <param name="cancellationToken">Cancellation token for async operation control.</param>
    /// <returns>A Result containing detailed execution information including task errors.</returns>
    Task<Result<TasksExecutionResult>> ExecuteWithDetailsAsync(
        IEnumerable<OnExecuteTask> onExecuteTasks,
        Guid? instanceTransitionId,
        TaskTrigger taskTrigger,
        TaskExecutionOrigin origin,
        ScriptContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Coordinates a collection of tasks like the overload above, with a per-task options override.
    /// </summary>
    /// <param name="onExecuteTasks">Collection of tasks to be coordinated.</param>
    /// <param name="instanceTransitionId">The instance transition context. Can be null for extension tasks.</param>
    /// <param name="taskTrigger">The trigger type that initiated the task execution.</param>
    /// <param name="origin">The component that initiated task execution.</param>
    /// <param name="context">The script execution context containing instance data and task responses.</param>
    /// <param name="optionsRefiner">
    /// Optional per-task override applied AFTER the built-in duplicate-task-key
    /// <see cref="TaskEngineExecutionOptions.JournalTaskKey"/> disambiguation, so the two compose
    /// instead of competing. Lets a caller (e.g. the extension path) layer a per-task
    /// <see cref="TaskEngineExecutionOptions.ResponseVariableKey"/> — or any other option — on top
    /// of what this call would otherwise resolve, without having to duplicate the grouping/ordering
    /// logic itself. Receives the task definition and the options resolved for it so far, and
    /// returns the options to actually use for that task. Null applies no override.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for async operation control.</param>
    /// <returns>A Result containing detailed execution information including task errors.</returns>
    Task<Result<TasksExecutionResult>> ExecuteWithDetailsAsync(
        IEnumerable<OnExecuteTask> onExecuteTasks,
        Guid? instanceTransitionId,
        TaskTrigger taskTrigger,
        TaskExecutionOrigin origin,
        ScriptContext context,
        Func<OnExecuteTask, TaskEngineExecutionOptions, TaskEngineExecutionOptions>? optionsRefiner,
        CancellationToken cancellationToken = default);
}

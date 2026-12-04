using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Scripting;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.Authorization;
using BBT.Workflow.Tasks.Coordinator;
using BBT.Workflow.Tasks.Mapping;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Pipeline.Steps;

/// <summary>
/// Pipeline step that executes the target state's OnEntry tasks.
/// These tasks run when entering the new state.
/// Uses Result pattern for exception-free error handling.
/// Integrates with Error Boundary for task-level error handling.
/// A retry of the faulted hop runs every task again (single-commit hop, decision D3).
/// </summary>
public sealed class RunOnEntryTasksStep(
    ITaskCoordinatorExtended taskCoordinator,
    IScriptContextFactory scriptContextFactory,
    IInstanceRepository instanceRepository,
    IRuntimeInfoProvider runtimeInfoProvider,
    ILogger<RunOnEntryTasksStep> logger,
    ICallerAccessorFactory? callerAccessorFactory = null) : ITransitionStep
{
    /// <summary>
    /// Context key for storing failed OnExecuteTask for Error Boundary.
    /// </summary>
    public const string FailedOnExecuteTaskKey = "FailedOnExecuteTask";

    /// <summary>
    /// Context key for storing TaskExecutionError for Error Boundary.
    /// </summary>
    public const string TaskExecutionErrorKey = "TaskExecutionError";

    /// <inheritdoc />
    public int Order => LifecycleOrder.OnEntry;
    
    public async Task<Result<StepOutcome>> ExecuteAsync(TransitionExecutionContext context, CancellationToken cancellationToken)
    {
        // Skip if no OnEntry tasks
        if (!HasOnEntryTasks(context))
        {
            return Result<StepOutcome>.Ok(StepOutcome.ContinueNoWork());
        }

        // Railway chain: Build context -> Execute every task -> Apply changes (the hop flush persists)
        var scriptContext = await BuildScriptContextAsync(context, cancellationToken);

        var executeResult = await ExecuteTasksWithDetailsAsync(context, scriptContext, cancellationToken);
        if (!executeResult.IsSuccess)
        {
            return Result<StepOutcome>.Fail(executeResult.Error);
        }

        var tasksResult = executeResult.Value!;

        // Check for boundary action - handled errors
        if (tasksResult.BoundaryAction != null)
        {
            // Store error context for logging/debugging
            if (tasksResult.FailedTask != null)
                context.Items[FailedOnExecuteTaskKey] = tasksResult.FailedTask;
            if (tasksResult.TaskError != null)
                context.Items[TaskExecutionErrorKey] = tasksResult.TaskError;

            // Task outputs are in the hop's in-memory data already; only the aggregate's non-data
            // changes (mutations, sync of the latest snapshot) remain.
            context.ApplyScriptContextChanges(scriptContext);

            // Only recorded on the aggregate: a continue-style or rerouting outcome commits the incident with the
            // hop's flush; an abort fails the hop, which is discarded, and the fault writes the incident.
            return BoundaryOutcomeHandler.Handle(context, tasksResult, logger);
        }

        // Unhandled failure - this will cause fault
        if (tasksResult is { IsSuccess: false, TaskError: not null })
        {
            context.Items[FailedOnExecuteTaskKey] = tasksResult.FailedTask;
            context.Items[TaskExecutionErrorKey] = tasksResult.TaskError;

            BoundaryOutcomeHandler.RecordUnhandledIncident(context, tasksResult.TaskError, logger);

            // The hop fails and is discarded; the fault writes this incident (one failure, one incident).
            // ApplyScriptContextChanges is deliberately NOT called: nothing of a failed hop is kept.
            return Result<StepOutcome>.Fail(tasksResult.TaskError.ToError());
        }

        // The hop's flush writes the script's changes with the rest of the hop.
        context.ApplyScriptContextChanges(scriptContext);
        
        return Result<StepOutcome>.Ok(StepOutcome.Continue());
    }

    /// <summary>
    /// Checks if context has OnEntry tasks.
    /// </summary>
    private static bool HasOnEntryTasks(TransitionExecutionContext context)
        => context.Target?.OnEntries != null && context.Target.OnEntries.Any();

    /// <summary>
    /// Builds or retrieves script context.
    /// </summary>
    private async Task<ScriptContext> BuildScriptContextAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        return await context.GetOrBuildScriptContextAsync(
            ct => CreateScriptContextAsync(context, ct),
            cancellationToken);
    }

    /// <summary>
    /// Executes the OnEntry tasks with detailed results for Error Boundary.
    /// </summary>
    private async Task<Result<TasksExecutionResult>> ExecuteTasksWithDetailsAsync(
        TransitionExecutionContext context,
        ScriptContext scriptContext,
        CancellationToken cancellationToken)
    {
        var instanceTransitionId = GetTransitionRecordId(context);

        return await taskCoordinator.ExecuteWithDetailsAsync(
            context.Target!.OnEntries,
            instanceTransitionId,
            TaskTrigger.OnEntry,
            TaskExecutionOrigin.Flow,
            scriptContext,
            // The hop's caller reaches the declarative mappings' `user` variable (script mappings never see it).
            optionsRefiner: TaskMappingCaller.Refiner(callerAccessorFactory, context, context.Target!.OnEntries, cancellationToken),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Gets transition record ID from context items.
    /// </summary>
    private static Guid? GetTransitionRecordId(TransitionExecutionContext context)
        => context.Items.TryGetValue("TransitionRecordId", out var record) ? record as Guid? : null;

    /// <summary>
    /// Creates a script context for task execution.
    /// </summary>
    private async Task<ScriptContext> CreateScriptContextAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        var instanceTransition = context.Items.TryGetValue("InstanceTransition", out var it) && it is InstanceTransition inst
            ? inst
            : null;

        var builder = scriptContextFactory.NewBuilder(instanceRepository)
            .WithWorkflow(context.Workflow)
            .WithInstance(context.Instance)
            .WithBody(context.Data)
            .WithRuntime(runtimeInfoProvider)
            .WithHeaders(context.Headers.ToDictionary(kvp => kvp.Key, kvp => kvp.Value))
            .WithCurrentTransition(instanceTransition);

        if (context.Transition != null)
            builder = builder.WithTransition(context.Transition);

        return await builder.BuildAsync(cancellationToken);
    }
}

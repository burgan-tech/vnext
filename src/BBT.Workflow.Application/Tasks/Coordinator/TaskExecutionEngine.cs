using System.Diagnostics;
using System.Text.Json;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Scripting;
using BBT.Workflow.Tasks.Executors;
using BBT.Workflow.Tasks.Factory;
using BBT.Workflow.Tasks.Persistence;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Tasks.Coordinator;

/// <summary>
/// Executes single tasks with full lifecycle management.
/// Handles factory creation, execution, error boundary resolution, persistence, and metrics.
/// </summary>
/// <remarks>
/// Extracted from TaskCoordinator following SRP.
/// Integrates with consolidated ErrorBoundary services from Execution/ErrorHandling.
/// </remarks>
public sealed class TaskExecutionEngine : ITaskExecutionEngine
{
    // The task type an error is attributed to when the failure happened before, or outside, a typed run.
    private const string UnknownTaskType = "Unknown";

    private readonly ITaskExecutorRegistry _executorRegistry;
    private readonly ITaskFactory _taskFactory;
    private readonly ITaskPersistenceStrategyFactory _persistenceStrategyFactory;
    private readonly IGuidGenerator _guidGenerator;
    private readonly IErrorBoundaryResolver _boundaryResolver;
    private readonly IErrorActionExecutor _actionExecutor;
    private readonly IExecutionErrorFactory _errorFactory;
    private readonly IInstanceDataWriteService _instanceDataWriteService;
    private readonly ILogger<TaskExecutionEngine> _logger;

    /// <summary>
    /// Initializes a new instance of TaskExecutionEngine.
    /// </summary>
    public TaskExecutionEngine(
        ITaskExecutorRegistry executorRegistry,
        ITaskFactory taskFactory,
        ITaskPersistenceStrategyFactory persistenceStrategyFactory,
        IGuidGenerator guidGenerator,
        IErrorBoundaryResolver boundaryResolver,
        IErrorActionExecutor actionExecutor,
        IExecutionErrorFactory errorFactory,
        IInstanceDataWriteService instanceDataWriteService,
        ILogger<TaskExecutionEngine> logger)
    {
        _executorRegistry = executorRegistry;
        _taskFactory = taskFactory;
        _persistenceStrategyFactory = persistenceStrategyFactory;
        _guidGenerator = guidGenerator;
        _boundaryResolver = boundaryResolver;
        _actionExecutor = actionExecutor;
        _errorFactory = errorFactory;
        _instanceDataWriteService = instanceDataWriteService;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<Result<TasksExecutionResult>> ExecuteAsync(
        OnExecuteTask onExecuteTask,
        Guid? instanceTransitionId,
        TaskTrigger taskTrigger,
        TaskExecutionOrigin origin,
        ScriptContext context,
        CancellationToken cancellationToken)
        => ExecuteAsync(
            onExecuteTask, instanceTransitionId, taskTrigger, origin, context,
            TaskEngineExecutionOptions.Default, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Owns the <c>Task.Execute.{key}</c> span explicitly instead of through Aether's
    /// <c>[Trace]</c> aspect: the aspect stamps <c>Ok</c> on every normal return, and this method
    /// reports failure through its <see cref="Result{T}"/>, so every <c>SetError</c> below was
    /// overwritten and a failed task's span always read as successful.
    /// </remarks>
    public async Task<Result<TasksExecutionResult>> ExecuteAsync(
        OnExecuteTask onExecuteTask,
        Guid? instanceTransitionId,
        TaskTrigger taskTrigger,
        TaskExecutionOrigin origin,
        ScriptContext context,
        TaskEngineExecutionOptions options,
        CancellationToken cancellationToken)
    {
        using var activity = TaskExecutionActivityHelper.StartExecuteActivity(
            onExecuteTask.Task.Key, taskTrigger, context);

        if (origin == TaskExecutionOrigin.Flow && instanceTransitionId is null)
        {
            return Result<TasksExecutionResult>.Fail(Error.Validation(
                WorkflowErrorCodes.TaskExecution,
                $"Flow task '{onExecuteTask.Task.Key}' requires a persisted instance transition id."));
        }

        // 1. Build boundary chain upfront (Task -> State -> Global)
        var boundaryChain = CompiledBoundaryChain.Compile(
            onExecuteTask.ErrorBoundary,
            GetStateBoundary(context),
            context.Workflow?.ErrorBoundary);

        _logger.TaskExecutionStarting(onExecuteTask.Task.Key);

        // 2. Execute with error-aware retry (retry policy resolved per failure from matching rule)
        return await ExecuteWithErrorAwareRetryAsync(
            onExecuteTask, instanceTransitionId, taskTrigger, origin, context,
            boundaryChain, options, cancellationToken);
    }

    /// <summary>
    /// Executes a task with error-aware retry. Resolves retry policy per failure from the rule
    /// that matches the current error (Task -> State -> Global). Only retries when the matching rule has Action = Retry.
    /// After retries are exhausted or no retry applies, resolves boundary for fallback actions.
    /// </summary>
    /// <param name="onExecuteTask">The task definition to execute.</param>
    /// <param name="instanceTransitionId">Optional transition ID for tracking.</param>
    /// <param name="taskTrigger">The trigger type for persistence strategy selection.</param>
    /// <param name="origin">Where the task runs from (flow, function, extension); decides journaling and data writes.</param>
    /// <param name="context">The script context containing workflow and instance data.</param>
    /// <param name="boundaryChain">The compiled boundary chain for resolution and fallback.</param>
    /// <param name="options">Per-call execution options, forwarded to each attempt.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The execution result with boundary action if applicable.</returns>
    private async Task<Result<TasksExecutionResult>> ExecuteWithErrorAwareRetryAsync(
        OnExecuteTask onExecuteTask,
        Guid? instanceTransitionId,
        TaskTrigger taskTrigger,
        TaskExecutionOrigin origin,
        ScriptContext context,
        CompiledBoundaryChain boundaryChain,
        TaskEngineExecutionOptions options,
        CancellationToken cancellationToken)
    {
        var taskKey = onExecuteTask.Task.Key;
        var totalStartTimestamp = Stopwatch.GetTimestamp();
        Result<TasksExecutionResult> result;

        try
        {
            var attempt = 0;

            while (true)
            {
                result = await ExecuteCoreAsync(onExecuteTask, instanceTransitionId, taskTrigger, origin, context, options, cancellationToken);

                // Success - return directly
                if (result is { IsSuccess: true, Value.IsSuccess: true })
                {
                    Activity.Current?.SetStatus(ActivityStatusCode.Ok);
                    var elapsedMs = (long)Stopwatch.GetElapsedTime(totalStartTimestamp).TotalMilliseconds;
                    _logger.TaskExecutionSucceeded(taskKey, elapsedMs);
                    return result;
                }

                // No boundary at any level + business failure: UNHANDLED (vnext#1257). Returned as-is —
                // TaskError set, no BoundaryAction — so the task step records an incident and faults.
                // Nothing to retry or resolve: the chain is empty.
                if (!boundaryChain.HasAnyBoundary && result is { IsSuccess: true, Value: { IsBusinessFailure: true, TaskError: { } unhandledError } })
                {
                    _logger.TaskBusinessFailureWithoutBoundary(taskKey);
                    TaskExecutionActivityHelper.SetError(
                        Activity.Current, unhandledError.ErrorMessage, unhandledError.TaskType, unhandledError.StatusCode);
                    return result;
                }

                // Failure - resolve execution error and check if we should retry
                ExecutionError? executionError = result.IsSuccess && result.Value != null ? result.Value.TaskError : null;
                if (executionError == null)
                {
                    executionError = _errorFactory.CreateFromError(
                        result.Error, taskKey, UnknownTaskType, (long)Stopwatch.GetElapsedTime(totalStartTimestamp).TotalMilliseconds);
                }

                var retryPolicy = GetRetryPolicyForError(boundaryChain, executionError.NormalizedError);
                if (retryPolicy == null || attempt >= retryPolicy.MaxRetries)
                    break;

                var delay = ApplyJitterIfNeeded(retryPolicy.CalculateDelay(attempt + 1), retryPolicy.UseJitter);
                LogErrorAwareRetry(attempt + 1, retryPolicy.MaxRetries, taskKey, delay, executionError.ErrorMessage);

                TaskExecutionActivityHelper.AddRetryEvent(
                    Activity.Current, attempt + 1, retryPolicy.MaxRetries, executionError?.ErrorMessage, delay);

                await Task.Delay(delay, cancellationToken);
                attempt++;

                // Only attempt 1 can know no journal row exists yet. From here on the probe must
                // run: it is what finds and reuses the previous attempt's row instead of inserting
                // a second one under the same ExecutionKey (UX_InstanceTasks_ExecutionKey).
                options = options with { SkipJournalProbe = false };
            }


            // Retry exhausted or matching rule is not Retry - resolve boundary for fallback actions
            return await HandlePostRetryFailureAsync(
                result,
                onExecuteTask,
                boundaryChain,
                (long)Stopwatch.GetElapsedTime(totalStartTimestamp).TotalMilliseconds,
                attempt,
                options,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Task execution failed with exception for {TaskKey}", taskKey);

            Activity.Current?.RecordExceptionWithStatus(ex, $"Task {taskKey} threw unhandled exception");

            var durationMs = (long)Stopwatch.GetElapsedTime(totalStartTimestamp).TotalMilliseconds;
            var taskError = _errorFactory.CreateFromException(ex, taskKey, UnknownTaskType, durationMs);
            return UnhandledFailure(onExecuteTask, taskError, durationMs, options);
        }
    }

    /// <summary>
    /// Reports a failure no boundary handles. By default a failed <see cref="Result{T}"/>. A caller
    /// that asked for an outcome (<see cref="TaskEngineExecutionOptions.ReportUnhandledFailureAsOutcome"/>)
    /// gets the error re-derived from <see cref="ExecutionError.ToError"/> exactly as the coordinator
    /// re-derives a failed <see cref="Result{T}"/>, so the incident's code and message stay what they
    /// were, and the stack trace — which an <see cref="Error"/> cannot carry — is kept (vnext#1268).
    /// </summary>
    private Result<TasksExecutionResult> UnhandledFailure(
        OnExecuteTask onExecuteTask, ExecutionError error, long durationMs, TaskEngineExecutionOptions options)
    {
        if (!options.ReportUnhandledFailureAsOutcome)
            return Result<TasksExecutionResult>.Fail(error.ToError());

        var rederived = _errorFactory.CreateFromError(error.ToError(), onExecuteTask.Task.Key, UnknownTaskType, durationMs)
            with { StackTrace = error.StackTrace };
        return Result<TasksExecutionResult>.Ok(
            TasksExecutionResult.Failure(onExecuteTask, rederived, totalDurationMs: durationMs));
    }

    /// <summary>
    /// Handles failure after retry is exhausted.
    /// Resolves boundary for fallback actions (Abort, Notify, Rollback, Log, Ignore).
    /// Retry action is excluded since retries are already exhausted.
    /// </summary>
    /// <param name="failedResult">The failed result from execution (after retries exhausted or no retry applies).</param>
    /// <param name="onExecuteTask">The task definition that failed.</param>
    /// <param name="boundaryChain">The compiled boundary chain for resolution.</param>
    /// <param name="totalDurationMs">Total execution duration including retries.</param>
    /// <param name="attemptsMade">Number of retry attempts actually performed (0 when no Retry rule matched).</param>
    /// <param name="options">Per-call execution options; decide how an unhandled failure is reported.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The execution result with appropriate boundary action.</returns>
    private async Task<Result<TasksExecutionResult>> HandlePostRetryFailureAsync(
        Result<TasksExecutionResult> failedResult,
        OnExecuteTask onExecuteTask,
        CompiledBoundaryChain boundaryChain,
        long totalDurationMs,
        int attemptsMade,
        TaskEngineExecutionOptions options,
        CancellationToken cancellationToken)
    {
        var taskKey = onExecuteTask.Task.Key;

        // Extract execution error from result
        var executionError = failedResult.Value?.TaskError;
        if (executionError == null)
        {
            // Infrastructure error - create from Result.Error
            executionError = _errorFactory.CreateFromError(
                failedResult.Error, taskKey, UnknownTaskType, totalDurationMs);
        }

        if (attemptsMade > 0)
        {
            _logger.LogWarning(
                "Retry exhausted for task {TaskKey} after {Attempts} attempt(s). Resolving fallback boundary action (excluding Retry). Error: {Error}",
                taskKey, attemptsMade, executionError.ErrorMessage);
        }
        else
        {
            _logger.LogWarning(
                "No matching Retry rule for task {TaskKey}. Resolving fallback boundary action. Error: {Error}",
                taskKey, executionError.ErrorMessage);
        }

        // Resolve boundary for fallback actions - EXCLUDE Retry since it's already exhausted
        var resolution = _boundaryResolver.ResolveExcluding(
            executionError.NormalizedError,
            boundaryChain,
            ErrorAction.Retry);

        // No matching boundary found (excluding Retry) - let pipeline handle as fault
        if (!resolution.IsHandled)
        {
            _logger.LogWarning(
                "No fallback boundary found for task {TaskKey}. Pipeline will mark instance as faulted.",
                taskKey);

            TaskExecutionActivityHelper.SetError(Activity.Current, executionError?.ErrorMessage, executionError?.TaskType, executionError?.StatusCode);
            TaskExecutionActivityHelper.AddFailedEvent(Activity.Current, executionError?.ErrorMessage, executionError?.TaskType, executionError?.StatusCode);

            // Return failure without boundary action - pipeline will fault
            return UnhandledFailure(onExecuteTask, executionError!, totalDurationMs, options);
        }

        // Execute matched action (Abort, Notify, Rollback, Log, Ignore)
        var actionResult = await _actionExecutor.ExecuteAsync(
            resolution,
            executionError,
            // Retry executor is not used here since retries are exhausted
            (_, _) => Task.FromResult(Result<ActionExecutionResult>.Ok(
                ActionExecutionResult.Abort(executionError.ToError(), null, executionError))),
            cancellationToken);

        return ConvertActionResult(actionResult, onExecuteTask, executionError, failedResult.Value?.Response, totalDurationMs);
    }

    /// <summary>
    /// Converts ActionExecutionResult to TasksExecutionResult.
    /// </summary>
    private static Result<TasksExecutionResult> ConvertActionResult(
        ActionExecutionResult actionResult,
        OnExecuteTask onExecuteTask,
        ExecutionError executionError,
        StandardTaskResponse? capturedResponse,
        long executionDurationMs)
    {
        if (actionResult.ShouldContinue)
        {
            // Ignore/Log or retry succeeded - pipeline continues
            var summary = TaskExecutionSummary.Failure(
                onExecuteTask.Task.Key,
                executionError.TaskType,
                executionError.ErrorMessage,
                executionError.StatusCode,
                executionDurationMs);

            // TaskError stays null — a non-null TaskError without a BoundaryAction is what the
            // pipeline faults on. The error travels in HandledError instead, and the captured
            // response (non-null only under CaptureResponse, i.e. FanOut items) is kept so a
            // handled business failure still hands its payload to the caller.
            return Result<TasksExecutionResult>.Ok(TasksExecutionResult.HandledFailure(
                summary,
                executionError,
                executionDurationMs) with
            {
                Response = capturedResponse
            });
        }

        // Create boundary result for TasksExecutionResult
        TaskExecutionActivityHelper.SetError(Activity.Current, executionError.ErrorMessage, executionError.TaskType, executionError.StatusCode);
        TaskExecutionActivityHelper.AddFailedEvent(Activity.Current, executionError.ErrorMessage, executionError.TaskType, executionError.StatusCode);

        var boundaryResult = new BoundaryActionResult
        {
            Action = actionResult.ExecutedAction,
            TransitionKey = actionResult.TransitionKey,
            ResolvedAtLevel = actionResult.ResolvedAtLevel,
            ShouldRetry = false
        };

        return Result<TasksExecutionResult>.Ok(new TasksExecutionResult
        {
            IsSuccess = false,
            HasFailedTasks = true,
            FailedTaskKeys = [onExecuteTask.Task.Key],
            FailedTask = onExecuteTask,
            TaskError = executionError,
            BoundaryAction = boundaryResult,
            ExecutedTasks = [],
            TotalExecutionDurationMs = executionDurationMs
        });
    }

    /// <summary>
    /// Gets the retry policy for the given error from the boundary chain.
    /// Uses the first matching rule (Task -> State -> Global) and returns its RetryPolicy
    /// only if that rule's action is Retry and has a valid policy with MaxRetries > 0.
    /// </summary>
    /// <param name="boundaryChain">The compiled boundary chain to search.</param>
    /// <param name="error">The normalized error to match.</param>
    /// <returns>The retry policy for the matching rule, or null if no Retry rule matches or policy is invalid.</returns>
    private static RetryPolicy? GetRetryPolicyForError(CompiledBoundaryChain boundaryChain, NormalizedError error)
    {
        var match = boundaryChain.FindMatch(error);
        if (!match.HasValue)
            return null;

        var handlerRule = match.Value.Rule.Rule;
        if (handlerRule.Action != ErrorAction.Retry || handlerRule.RetryPolicy == null || handlerRule.RetryPolicy.MaxRetries <= 0)
            return null;

        return handlerRule.RetryPolicy;
    }

    /// <summary>
    /// Applies jitter to the delay when enabled (±25%) to prevent thundering herd.
    /// </summary>
    private static TimeSpan ApplyJitterIfNeeded(TimeSpan delay, bool useJitter)
    {
        if (!useJitter)
            return delay;

        const double jitterFactor = 0.25;
        var jitter = delay.TotalMilliseconds * jitterFactor * (Random.Shared.NextDouble() * 2 - 1);
        var adjustedDelay = delay.TotalMilliseconds + jitter;
        return TimeSpan.FromMilliseconds(Math.Max(0, adjustedDelay));
    }

    /// <summary>
    /// Gets state-level error boundary from script context.
    /// Resolves the current state from Instance.CurrentState key and Workflow definition.
    /// </summary>
    private static ErrorBoundary? GetStateBoundary(ScriptContext context)
    {
        var instance = context.Instance;
        var workflow = context.Workflow;

        if (string.IsNullOrEmpty(instance?.CurrentState))
            return null;

        var state = workflow?.FindState(instance.CurrentState);
        return state?.ErrorBoundary;
    }



    /// <summary>
    /// Gets the persistence strategy for the given task trigger.
    /// </summary>
    private ITaskPersistenceStrategy? GetPersistenceStrategy(TaskExecutionOrigin origin)
    {
        var strategyResult = _persistenceStrategyFactory.GetStrategy(origin);
        if (!strategyResult.IsSuccess)
        {
            var originName = origin.ToString();
            _logger.TaskPersistenceStrategyNotFound(originName);
            return null;
        }

        return strategyResult.Value;
    }

    /// <summary>
    /// Persists task creation.
    /// </summary>
    private static async Task<InstanceTask> PersistCreationAsync(
        ITaskPersistenceStrategy? strategy,
        InstanceTask instanceTask,
        TaskTrigger taskTrigger,
        int order,
        bool skipJournalProbe,
        CancellationToken cancellationToken)
    {
        if (strategy == null)
            return instanceTask;
        return await strategy.HandleCreationAsync(instanceTask, taskTrigger, order, skipJournalProbe, cancellationToken);
    }

    /// <summary>
    /// Persists task completion.
    /// </summary>
    private static async Task PersistCompletionAsync(
        ITaskPersistenceStrategy? strategy,
        InstanceTask instanceTask,
        CancellationToken cancellationToken)
    {
        if (strategy == null)
            return;
        await strategy.HandleCompletionAsync(instanceTask, cancellationToken);
    }

    /// <summary>
    /// Records task failure metrics and persists the failure.
    /// </summary>
    /// <remarks>
    /// The completion persist is awaited (not fire-and-forget) so its SaveChanges cannot race the
    /// pipeline's next write on the shared request-scoped DbContext, which previously tripped EF Core's
    /// ConcurrencyDetector and faulted the instance even when an Ignore boundary should have handled the
    /// failure (issue #807). Persistence errors are allowed to propagate so a task failure is never
    /// reported as durably recorded when its journal update did not commit.
    /// </remarks>
    private async Task RecordFailureAsync(
        InstanceTask instanceTask,
        ITaskPersistenceStrategy? strategy,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        instanceTask.Faulted(errorMessage ?? "Unknown error");

        if (strategy != null)
            await strategy.HandleCompletionAsync(instanceTask, cancellationToken);


        _logger.LogError("Task {TaskKey} failed: {Error}", instanceTask.TaskId, errorMessage);
    }

    /// <summary>
    /// Applies the output response to the script context.
    /// </summary>
    /// <summary>
    /// Persists a task's data output IMMEDIATELY through the InstanceData write service (row
    /// identity computed under the per-instance row lock) and refreshes the ScriptContext's
    /// instance snapshot with the persisted row, so subsequent tasks and rules read the fresh
    /// merged content. Extension/Function paths never persist instance data (unchanged
    /// behavior); a dedup no-op (identical merged content) leaves the snapshot as-is.
    /// </summary>
    /// <returns>The materialized Data delta to append, or null when the task's output is not persisted.</returns>
    private static JsonData? MaterializeOutputDelta(
        StandardTaskResponse response,
        TaskTrigger taskTrigger,
        TaskExecutionOrigin origin,
        ScriptContext context)
    {
        if (taskTrigger == TaskTrigger.Extension
            || origin != TaskExecutionOrigin.Flow
            || response.Data is null
            || context.Instance is null)
        {
            return null;
        }

        // Materialize the persisted text and the parsed element together. The append pipeline reads
        // delta.JsonElement immediately, so constructing JsonData from a string would force a parse
        // of the payload we just serialized.
        return JsonData.FromMaterializedObject(response.Data, JsonSerializerConstants.JsonOptions);
    }

    /// <summary>
    /// The task to run: the caller's prepared (cloned + bound) instance when it supplied one — a FanOut item — else the
    /// factory's. A factory failure is a failed Result (not retriable), recorded on the current span.
    /// </summary>
    private async Task<Result<WorkflowTask>> ResolveTaskAsync(
        OnExecuteTask onExecuteTask,
        TaskEngineExecutionOptions options,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        if (options.PreparedTask is not null)
            return Result<WorkflowTask>.Ok(options.PreparedTask);

        var taskResult = await _taskFactory.CreateExecutionTaskAsync(onExecuteTask.Task, cancellationToken);
        if (taskResult.IsSuccess)
            return Result<WorkflowTask>.Ok(taskResult.Value!);

        var error = _errorFactory.CreateFromException(
            new InvalidOperationException(taskResult.Error.Message ?? "Failed to create task"),
            onExecuteTask.Task.Key,
            UnknownTaskType,
            (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

        TaskExecutionActivityHelper.AddFailedEvent(Activity.Current, error.ErrorMessage, "TaskFactoryError");
        return Result<WorkflowTask>.Fail(error.ToError());
    }

    /// <summary>
    /// Writes the task's data output (when it has one) and completes its journal row. A strategy that completes in the
    /// caller's transaction writes the journal row inside the append's row-lock transaction, right after the data row
    /// (one commit); otherwise the output is appended first and the completion persisted after it. The journal
    /// response is built only when it is persisted, reusing the materialized delta.
    /// </summary>
    private async Task PersistOutputAndCompletionAsync(
        JsonData? delta,
        StandardTaskResponse response,
        InstanceTask instanceTask,
        ITaskPersistenceStrategy? persistenceStrategy,
        ScriptContext context,
        WorkflowTask task,
        CancellationToken cancellationToken)
    {
        var taskTypeStr = task.GetTaskType().ToString();
        var responseJson = persistenceStrategy is not null
            ? SerializeJournalResponse(response, delta)
            : JsonData.Empty;

        if (delta is not null && persistenceStrategy is { CompletesInCallerTransaction: true })
        {
            await AppendOutputAsync(delta, context, cancellationToken, async ct =>
            {
                instanceTask.Completed(responseJson, isBusinessSuccess: response.IsSuccess);
                using (TaskExecutionActivityHelper.StartActivity(
                           TaskExecutionActivityHelper.OperationJournalComplete, task.Key, taskTypeStr))
                {
                    await persistenceStrategy.HandleCompletionInCallerTransactionAsync(instanceTask, ct);
                }
            });
            return;
        }

        if (delta is not null)
            await AppendOutputAsync(delta, context, cancellationToken);

        instanceTask.Completed(responseJson, isBusinessSuccess: response.IsSuccess);
        using (TaskExecutionActivityHelper.StartActivity(
                   TaskExecutionActivityHelper.OperationJournalComplete, task.Key, taskTypeStr))
        {
            await PersistCompletionAsync(persistenceStrategy, instanceTask, cancellationToken);
        }
    }

    /// <summary>Logs one error-aware retry attempt; nothing is formatted when Information is off.</summary>
    private void LogErrorAwareRetry(int attempt, int maxRetries, string taskKey, TimeSpan delay, string? error)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
            return;

        _logger.LogInformation(
            "Error-aware retry {Attempt}/{MaxRetries} for task {TaskKey}. Delay: {Delay}ms. Error: {Error}",
            attempt, maxRetries, taskKey, delay.TotalMilliseconds, error);
    }

    /// <summary>
    /// The delta a task may write, given that instance data stays a JSON object (InstanceDataWriteService refuses
    /// anything else). An object is written. A JSON null carries nothing to merge, and neither does a non-object body of a
    /// response that already failed: its own failure (status, category — what error boundaries key on) goes on to the
    /// business-failure step unchanged. Any other non-object output yields <paramref name="refusal"/>.
    /// </summary>
    internal static JsonData? WritableOutput(JsonData? delta, bool responseSucceeded, string taskKey, out Error? refusal)
    {
        refusal = null;
        if (delta is null || delta.JsonElement.ValueKind == JsonValueKind.Object)
            return delta;

        if (responseSucceeded && InstanceDataShape.NonObjectKind(delta.JsonElement.ValueKind) is { } kind)
            refusal = WorkflowErrors.TaskOutputNotAnObject(taskKey, kind);

        return null;
    }

    /// <summary>
    /// A business failure of <paramref name="taskKey"/>: <c>TaskError</c> set and no <c>BoundaryAction</c> yet — with a
    /// boundary the engine's retry loop resolves it; without one the loop returns it as an unhandled failure and the task
    /// step faults the instance (vnext#1257).
    /// </summary>
    private static TasksExecutionResult BusinessFailure(
        OnExecuteTask onExecuteTask,
        string taskKey,
        ExecutionError error,
        long startTimestamp,
        TaskEngineExecutionOptions options,
        StandardTaskResponse response)
        => new()
        {
            IsSuccess = false,
            HasFailedTasks = true,
            FailedTaskKeys = [taskKey],
            FailedTask = onExecuteTask,
            TaskError = error,
            BoundaryAction = null,
            IsBusinessFailure = true,
            ExecutedTasks = [],
            TotalExecutionDurationMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            Response = options.CaptureResponse ? response : null
        };

    /// <summary>
    /// Appends the materialized output delta to the instance's data line. With
    /// <paramref name="inSameTransaction"/> the caller's write (the task journal row) runs inside the
    /// append's row-lock transaction and commits with it.
    /// </summary>
    private async Task AppendOutputAsync(
        JsonData delta,
        ScriptContext context,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? inSameTransaction = null)
    {
        // A task of an updateData transition writes data that IS the instance's modification —
        // updateData has no outcome write of its own — so its row stamps Instances.ModifiedAt, like
        // updateData's request body does. Any other transition's task output rides on that
        // transition's own outcome stamp.
        var touchInstance = context.Workflow?.IsUpdateDataKey(context.Transition?.Key) == true;

        // The service refreshes the aggregate it is given (the snapshot). Nothing else to do:
        // the live aggregate in the pipeline scope is fixed up by EF when it shares the
        // DbContext, and synced from the snapshot at the step boundary otherwise — its data, not its
        // ModifiedAt. That is deliberate: the stamp is already in the database, and copying it onto the
        // tracked live aggregate would mark the column dirty and send a second UPDATE for it.
        if (inSameTransaction is null)
        {
            await _instanceDataWriteService.AppendAsync(
                context.Instance!, delta, VersionStrategy.IncreasePatch, cancellationToken, context.Workflow, touchInstance);
            return;
        }

        await _instanceDataWriteService.AppendWithAsync(
            context.Instance!, delta, VersionStrategy.IncreasePatch, inSameTransaction, cancellationToken,
            context.Workflow, touchInstance);
    }

    /// <summary>
    /// The task journal's <c>Response</c> text: <see cref="JsonSerializer.Serialize{TValue}(TValue, JsonSerializerOptions?)"/>
    /// of <paramref name="response"/> under <see cref="JsonSerializerConstants.JsonOptions"/>. When the Data
    /// delta was already materialized for the instance-data append (same object, same options), its parsed
    /// element stands in for <c>Data</c> during the write, so the payload graph is not walked a second time —
    /// writing a <see cref="JsonElement"/> copies its tokens, producing the identical text.
    /// </summary>
    internal static JsonData SerializeJournalResponse(StandardTaskResponse response, JsonData? materializedData)
    {
        object? originalData = response.Data;
        if (materializedData is null || originalData is null)
            return new JsonData(JsonSerializer.Serialize(response, JsonSerializerConstants.JsonOptions));

        try
        {
            response.Data = materializedData.JsonElement;
            return new JsonData(JsonSerializer.Serialize(response, JsonSerializerConstants.JsonOptions));
        }
        finally
        {
            response.Data = originalData;
        }
    }

    /// <summary>
    /// Executes task without boundary resolution. Used by error-aware retry loop.
    /// Returns raw execution result for retry evaluation - does NOT trigger boundary resolution.
    /// This prevents infinite loops where retry → ExecuteAsync → HandleBusinessFailureAsync → retry.
    /// </summary>
    private async Task<Result<TasksExecutionResult>> ExecuteCoreAsync(
        OnExecuteTask onExecuteTask,
        Guid? instanceTransitionId,
        TaskTrigger taskTrigger,
        TaskExecutionOrigin origin,
        ScriptContext context,
        TaskEngineExecutionOptions options,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();

        // 1. Load task from factory — skipped when the caller supplied an already prepared
        //    (cloned + bound) task instance, e.g. a FanOut item.
        var taskResult = await ResolveTaskAsync(onExecuteTask, options, startTimestamp, cancellationToken);
        if (!taskResult.IsSuccess)
            return Result<TasksExecutionResult>.Fail(taskResult.Error);

        var task = taskResult.Value!;
        var taskType = task.GetTaskType();
        var taskTypeStr = taskType.ToString();

        Activity.Current?.SetTag(TelemetryConstants.TagNames.TaskType, taskTypeStr);

        // 2. Create instance task for tracking. The journal key may be overridden so sibling
        //    executions of the same inner task (FanOut items) get distinct journal identities
        //    (e.g. "fan-out-docs#3"). ExecutionKey additionally folds in taskTrigger + Order so a
        //    non-FanOut task key that legitimately repeats within the same hook (or across hooks
        //    of the same transition) still gets a distinct key per occurrence — the two
        //    disambiguators compose rather than compete: JournalTaskKey already makes the FanOut
        //    case unique by itself, trigger+order is what fixes the plain-duplicate-entry case
        //    (the production bug — same task key twice in one transition's onExecute list).
        var instanceTask = new InstanceTask(
            _guidGenerator.Create(),
            instanceTransitionId ?? Guid.Empty,
            options.JournalTaskKey ?? task.Key,
            taskTrigger,
            onExecuteTask.Order);

        // 3. Get persistence strategy. history: none (vnext#1006) keeps no task journal: the rows
        //    would also reference a transition record that is never written.
        var persistenceStrategy = context.Workflow?.SuppressesHistory == true
            ? null
            : GetPersistenceStrategy(origin);

        // 4. Record metrics start

        _logger.TaskExecutionAttemptStarting(task.Key, taskTypeStr, context.Instance?.Id);

        // 5. Persist creation
        using (TaskExecutionActivityHelper.StartActivity(
                   TaskExecutionActivityHelper.OperationJournalCreate, task.Key, taskTypeStr))
        {
            instanceTask = await PersistCreationAsync(
                persistenceStrategy, instanceTask, taskTrigger, onExecuteTask.Order, options.SkipJournalProbe, cancellationToken);
        }

        // 6. Get executor
        var executorResult = _executorRegistry.GetExecutor(taskType);
        if (!executorResult.IsSuccess)
        {
            await RecordFailureAsync(instanceTask, persistenceStrategy,
                executorResult.Error.Message, cancellationToken);

            var infraError = _errorFactory.CreateFromError(
                executorResult.Error, task.Key, taskTypeStr, (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

            TaskExecutionActivityHelper.AddFailedEvent(Activity.Current, infraError.ErrorMessage, "ExecutorNotFound");

            // Return failure without boundary resolution - not retriable
            return Result<TasksExecutionResult>.Ok(TasksExecutionResult.Failure(
                onExecuteTask, infraError, [], (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds));
        }

        // 7. Create executor context. ResponseVariableKey threads options.ResponseVariableKey down
        // to TaskExecutorBase's two response-key derivation points (see TaskEngineExecutionOptions
        // for why); Domain's TaskExecutorContext carries it as a plain string since it cannot
        // reference this Application-layer options type.
        var capturesJournal = persistenceStrategy is not null;
        var executorContext = new TaskExecutorContext(
            task, onExecuteTask, context, instanceTransitionId, taskTrigger, origin)
        {
            ResponseVariableKey = options.ResponseVariableKey,
            CapturesJournalPayloads = capturesJournal,
            Caller = options.Caller ?? BBT.Workflow.Scripting.Caller.NullCallerAccessor.Instance
        };

        // 8. Execute task
        var (executeResult, failureTrace) = await ExecuteTakingFailureCauseAsync(
            executorResult.Value!, executorContext, task.Key, taskTypeStr, cancellationToken);

        // Journal payloads are built only when a journal row is persisted: without a persistence
        // strategy (history: none, or an origin with no journal) instanceTask never leaves this method.
        if (capturesJournal)
            CaptureJournalRequest(instanceTask, task, executorContext);


        // 9. Handle infrastructure error - return without boundary resolution (not retriable)
        if (!executeResult.IsSuccess)
        {
            await RecordFailureAsync(instanceTask, persistenceStrategy,
                executeResult.Error.Message ?? "Unknown infrastructure error", cancellationToken);

            var infraError = _errorFactory.CreateFromError(
                executeResult.Error, task.Key, taskTypeStr, (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds)
                with { StackTrace = failureTrace };

            TaskExecutionActivityHelper.AddFailedEvent(Activity.Current, infraError.ErrorMessage, taskTypeStr);

            return Result<TasksExecutionResult>.Ok(TasksExecutionResult.Failure(
                onExecuteTask, infraError, [], (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds));
        }

        // 10. Process response
        var response = executeResult.Value!;

        // Apply output to context (Flow origin: persisted immediately under the row lock).
        // Collect-only callers (FanOut items) suppress this: the batch has a single write point.
        // The task has already returned: the row-lock transaction opens only now, so the task's
        // own duration never holds a connection, a transaction or the instance row lock.
        var delta = options.SuppressDataApply ? null : MaterializeOutputDelta(response, taskTrigger, origin, context);

        // Instance data stays a JSON object (see WritableOutput): a non-object output is this task's failure, recorded
        // on its journal row and handed to its error boundary like a business failure — never a whole-document write.
        delta = WritableOutput(delta, response.IsSuccess, task.Key, out var outputRefusal);
        if (outputRefusal is { } refusal)
        {
            await RecordFailureAsync(instanceTask, persistenceStrategy,
                refusal.Message, cancellationToken);

            var outputError = _errorFactory.CreateFromError(
                refusal, task.Key, taskTypeStr, (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds)
                with { StackTrace = failureTrace };
            TaskExecutionActivityHelper.AddFailedEvent(Activity.Current, outputError.ErrorMessage, taskTypeStr);

            return Result<TasksExecutionResult>.Ok(BusinessFailure(onExecuteTask, task.Key, outputError, startTimestamp, options, response));
        }

        await PersistOutputAndCompletionAsync(delta, response, instanceTask, persistenceStrategy, context, task, cancellationToken);

        // 11. Handle business failure
        // response.IsSuccess is already overridden by AcceptedStatusCodes in TaskExecutorBase,
        // so a matching accepted code will arrive here as IsSuccess = true and fall through to step 12.
        if (!response.IsSuccess)
        {
            var executionError = _errorFactory.CreateFromResponse(
                response, task.Key, taskTypeStr, (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds)
                with { StackTrace = failureTrace };

            // One shape with or without a boundary: TaskError set, no BoundaryAction yet. With a
            // boundary the engine's retry loop resolves it; without one the loop returns it as an
            // unhandled failure and the task step faults the instance (vnext#1257).
            _logger.LogError(
                "Task {TaskKey} failed with business error (StatusCode: {StatusCode}). Error: {Error}",
                task.Key, response.StatusCode, executionError.ErrorMessage);

            // Add event per attempt so each failure is visible in the trace timeline
            TaskExecutionActivityHelper.AddFailedEvent(Activity.Current, executionError.ErrorMessage, executionError.TaskType, response.StatusCode);

            return Result<TasksExecutionResult>.Ok(BusinessFailure(onExecuteTask, task.Key, executionError, startTimestamp, options, response));
        }

        // 12. Business success
        var summary = TaskExecutionSummary.Success(
            task.Key, taskTypeStr, response.StatusCode, (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

        var executionResult = TasksExecutionResult.Success([summary], (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        if (options.CaptureResponse)
        {
            executionResult = executionResult with { Response = response };
        }

        return Result<TasksExecutionResult>.Ok(executionResult);
    }

    /// <summary>
    /// Fills the journal row's request — the task reference and the input handler's response — and
    /// the raw invocation result, when the executor captured one.
    /// </summary>
    private static void CaptureJournalRequest(InstanceTask instanceTask, WorkflowTask task, TaskExecutorContext executorContext)
    {
        // B8: task TANIMI (mapping ScriptCode dahil) transition record'a kopyalanmaz — tanım zaten
        // component store'dadır; referans yeterli. Monitor tarafı Request'i JsonElement passthrough
        // gösterir (alan-parse etmez — keşifle doğrulandı), "Task" anahtarı korunur.
        var requestPayload = new
        {
            Task = new { task.Key, task.Version, task.Domain, task.Flow, Type = task.GetTaskType().ToString() },
            executorContext.InputResponse
        };
        var requestJson = new JsonData(JsonSerializer.Serialize(
            requestPayload,
            JsonSerializerConstants.JsonOptions));
        instanceTask.SetRequest(requestJson);

        if (executorContext.RawInvocationResult is { } rawInvocationResult)
        {
            instanceTask.SetInvocationResult(rawInvocationResult);
        }
    }

    /// <summary>
    /// Runs the executor and takes the exception a failing script left on the script context
    /// (vnext#1268): it is logged here and returned rendered, for the task error's stack trace.
    /// </summary>
    private async Task<(Result<StandardTaskResponse> Result, string? FailureTrace)> ExecuteTakingFailureCauseAsync(
        ITaskExecutor executor,
        TaskExecutorContext executorContext,
        string taskKey,
        string taskType,
        CancellationToken cancellationToken)
    {
        var scriptContext = executorContext.ScriptContext;
        try
        {
            var result = await executor.ExecuteAsync(executorContext, cancellationToken);
            var cause = scriptContext.TakeFailureCause();
            if (cause is null)
                return (result, null);

            _logger.TaskScriptFailed(taskKey, taskType, scriptContext.Instance?.Id ?? Guid.Empty, cause);
            return (result, cause.ToString());
        }
        finally
        {
            // Also when the executor threw (the catch-all records that exception): a cause belongs to
            // this run alone and must never reach the next task on a shared context.
            scriptContext.FailureCause = null;
        }
    }
}

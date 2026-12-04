using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Logging;

/// <summary>
/// Source-generated high-performance logging methods for workflow operations.
/// Uses LoggerMessage source generator for zero-allocation logging.
/// </summary>
public static partial class WorkflowLogs
{
    #region Transition Execution

    /// <summary>
    /// Logs when a state change occurs.
    /// </summary>
    [LoggerMessage(
        EventId = 10003,
        Level = LogLevel.Information,
        Message = "State changed from {FromState} to {ToState} for instance {InstanceId}")]
    public static partial void StateChanged(
        this ILogger logger,
        string fromState,
        string toState,
        Guid instanceId);

    /// <summary>
    /// Logs when a transition is successfully enqueued.
    /// </summary>
    [LoggerMessage(
        EventId = 10004,
        Level = LogLevel.Information,
        Message = "Successfully enqueued transition {TransitionKey} for instance {InstanceId} with job {JobName}")]
    public static partial void TransitionEnqueued(
        this ILogger logger,
        string transitionKey,
        string instanceId,
        string jobName);

    /// <summary>
    /// Logs when an instance is set to Busy before an async transition job is enqueued.
    /// </summary>
    [LoggerMessage(
        EventId = 10094,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} set to Busy before async transition {TransitionKey} is processed")]
    public static partial void InstanceSetBusyForAsyncTransition(
        this ILogger logger,
        Guid instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when recursive SubFlow busy propagation fails during async transition enqueue.
    /// </summary>
    [LoggerMessage(
        EventId = 10096,
        Level = LogLevel.Warning,
        Message =
            "SubFlow busy propagation failed for parent instance {ParentInstanceId} targeting subflow {SubFlowInstanceId}: {Reason}")]
    public static partial void SubFlowBusyPropagationFailedForAsyncTransition(
        this ILogger logger,
        Guid parentInstanceId,
        Guid subFlowInstanceId,
        string reason);

    /// <summary>
    /// Logs when a transition continuation event is received by the Inbox handler.
    /// </summary>
    [LoggerMessage(
        EventId = 10120,
        Level = LogLevel.Information,
        Message = "Transition continuation received for instance {InstanceId} transition {TransitionKey} (job {JobName})")]
    public static partial void TransitionContinuationReceived(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string jobName);

    /// <summary>
    /// Logs when a transition continuation event is ignored due to a domain mismatch.
    /// </summary>
    [LoggerMessage(
        EventId = 10121,
        Level = LogLevel.Debug,
        Message = "Transition continuation ignored: event domain {EventDomain} does not match runtime domain {RuntimeDomain} (instance {InstanceId})")]
    public static partial void TransitionContinuationIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid instanceId);

    /// <summary>
    /// Logs when a transition continuation has been enqueued as a Dapr job by the Inbox handler.
    /// </summary>
    [LoggerMessage(
        EventId = 10122,
        Level = LogLevel.Information,
        Message = "Transition continuation enqueued for instance {InstanceId} transition {TransitionKey} (job {JobName})")]
    public static partial void TransitionContinuationEnqueued(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string jobName);

    /// <summary>
    /// Logs when enqueuing a transition continuation job fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10123,
        Level = LogLevel.Error,
        Message = "Transition continuation enqueue failed for instance {InstanceId} transition {TransitionKey} (job {JobName}): {Reason}")]
    public static partial void TransitionContinuationEnqueueFailed(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string jobName,
        string reason);

    /// <summary>
    /// Logs when the direct Dapr enqueue of a chained continuation fails and the strategy
    /// falls back to publishing the continuation through the transactional outbox.
    /// </summary>
    /// <summary>
    /// Logs that a persisted transition job was armed in the scheduler after the instance status lock
    /// was released. Debug: one line per accepted async transition, useful when verifying that the
    /// scheduler call really left the critical section.
    /// </summary>
    [LoggerMessage(
        EventId = 10160,
        Level = LogLevel.Debug,
        Message = "Transition job {JobId} armed after lock release")]
    public static partial void TransitionJobArmedAfterLock(
        this ILogger logger,
        Guid jobId);

    [LoggerMessage(
        EventId = 10127,
        Level = LogLevel.Warning,
        Message = "Direct Dapr enqueue failed for instance {InstanceId} transition {TransitionKey} (job {JobName}); falling back to outbox: {Reason}")]
    public static partial void TransitionContinuationFellBackToOutbox(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string jobName,
        string reason);

    /// <summary>
    /// Logs when an instance cannot be found during busy marking — operation is skipped silently.
    /// </summary>
    [LoggerMessage(
        EventId = 10128,
        Level = LogLevel.Warning,
        Message = "Instance {InstanceId} not found for busy marker — skipping")]
    public static partial void InstanceNotFoundForBusyMarker(this ILogger logger, Guid instanceId);

    /// <summary>
    /// Logs when an instance is successfully marked Busy in an isolated RequiresNew UoW.
    /// </summary>
    [LoggerMessage(
        EventId = 10129,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} marked Busy via isolated UoW")]
    public static partial void InstanceMarkedBusy(this ILogger logger, Guid instanceId);

    /// <summary>
    /// Logs when transition admission rejects a request because the instance is Busy
    /// (Busy-as-mutex model; surfaces as 409 Instance:100031).
    /// </summary>
    [LoggerMessage(
        EventId = 10135,
        Level = LogLevel.Information,
        Message = "Transition {TransitionKey} rejected: instance {InstanceId} is Busy")]
    public static partial void TransitionRejectedInstanceBusy(
        this ILogger logger,
        Guid instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when an instance is reserved (Active→Busy) under the short status lock. The Busy
    /// flag carries mutual exclusion for the pipeline body and its auto-chain.
    /// </summary>
    [LoggerMessage(
        EventId = 10136,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} reserved Busy for transition {TransitionKey}")]
    public static partial void InstanceBusyReserved(
        this ILogger logger,
        Guid instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when an instance status settlement (Busy→Active/Completed/Faulted) commits under
    /// the short status lock.
    /// </summary>
    [LoggerMessage(
        EventId = 10138,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} status settled to {Status} under status lock")]
    public static partial void InstanceStatusSettled(
        this ILogger logger,
        Guid instanceId,
        string status);

    /// <summary>
    /// Logs when the short status lock could not be acquired. <c>InstanceStatusLock</c> makes a
    /// single attempt by design — a held lock means a concurrent hop is mid-flip and the caller's
    /// retry is the back-pressure — so the message must not suggest an in-process retry budget.
    /// </summary>
    [LoggerMessage(
        EventId = 10139,
        Level = LogLevel.Warning,
        Message = "Status lock acquisition failed for {LockKey} (single attempt; held by a concurrent hop — the caller retries)")]
    public static partial void StatusLockAcquireFailed(
        this ILogger logger,
        string lockKey);

    /// <summary>
    /// Logs when the compensation that releases an accept-time reservation failed. The
    /// instance stays Busy until job-timeout recovery faults it.
    /// </summary>
    [LoggerMessage(
        EventId = 10140,
        Level = LogLevel.Warning,
        Message = "Failed to release reservation for instance {InstanceId}")]
    public static partial void ReservationReleaseFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    /// <summary>
    /// Logs when an accept-time subflow chain reserve is compensated because post-commit work
    /// failed and the failure policy declined to fault the instance. That path runs neither
    /// settlement nor fault, so without this compensation every level the reserve marked stays
    /// Busy permanently — Busy has no recovery API.
    /// </summary>
    [LoggerMessage(
        EventId = 10149,
        Level = LogLevel.Warning,
        Message = "Releasing subflow chain reserve for instance {InstanceId} after post-commit failure on transition {TransitionKey}: {ErrorCode}")]
    public static partial void SubflowChainReserveReleasing(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string errorCode);

    /// <summary>
    /// A post-commit subflow START failed after the parent had already changed state, so the parent
    /// is faulted rather than released: it has a Busy nobody owns and no child to show for it.
    /// </summary>
    [LoggerMessage(
        EventId = 10175,
        Level = LogLevel.Warning,
        Message = "Subflow start coordination failed for instance {InstanceId} on transition {TransitionKey} ({ErrorCode}); faulting the parent")]
    public static partial void SubflowStartCoordinationFaulted(
        this ILogger logger, Guid instanceId, string transitionKey, string errorCode);

    /// <summary>
    /// A CacheAside task's cache read or write failed and <c>bypassOnCacheError</c> let it continue
    /// without the cache (read: the source runs; write: the source result is returned uncached).
    /// The error is the state store's message as reported through the <c>statestore</c> gateway.
    /// </summary>
    [LoggerMessage(
        EventId = 10176,
        Level = LogLevel.Warning,
        Message = "CacheAside {TaskKey}: cache {Stage} failed; continuing without the cache (bypassOnCacheError=true): {Error}")]
    public static partial void CacheAsideBypassedCacheError(
        this ILogger logger, string? taskKey, string stage, string? error);

    /// <summary>
    /// A CacheAside task's <c>sourceTask</c> resolved to another CacheAside task, which is rejected
    /// (nested read-through would cache a cache).
    /// </summary>
    [LoggerMessage(
        EventId = 10177,
        Level = LogLevel.Warning,
        Message = "CacheAside {TaskKey}: source task {SourceTaskKey} is itself a CacheAside task and was rejected")]
    public static partial void CacheAsideSourceTypeRejected(this ILogger logger, string taskKey, string sourceTaskKey);

    /// <summary>
    /// Logs at startup when a declared ActivitySource is missing from this host's MERGED
    /// configuration.
    /// <para>
    /// The unit test that checks the same rule reads the repository's <c>appsettings.json</c>; this
    /// reads what the process actually resolved, which is the only place a deployment-time override
    /// is visible. .NET merges configuration arrays by INDEX, so a single
    /// <c>…AdditionalSources__0</c> entry in a chart's free-form env block replaces the first entry
    /// — today <c>BBT.Workflow.Pipeline</c> — with no code change and no error anywhere. Every
    /// pipeline span and the activation metric would simply stop existing.
    /// </para>
    /// </summary>
    [LoggerMessage(
        EventId = 10157,
        Level = LogLevel.Warning,
        Message = "Tracing sources missing from this host's effective configuration: {MissingSources}. Spans from them are created but never exported.")]
    public static partial void ActivitySourcesMissingFromConfiguration(
        this ILogger logger,
        string missingSources);

    /// <summary>
    /// Logs when a retry re-entry reuses the ORIGINAL transition record so the task journal
    /// lines up and already-completed tasks are bypassed instead of re-running side effects.
    /// </summary>
    [LoggerMessage(
        EventId = 10147,
        Level = LogLevel.Information,
        Message = "Retry of transition {TransitionKey} on instance {InstanceId} reuses transition record {TransitionRecordId}; completed tasks will be bypassed")]
    public static partial void TransitionRecordReusedForRetry(
        this ILogger logger,
        Guid instanceId,
        Guid transitionRecordId,
        string transitionKey);

    /// <summary>
    /// Logs when an updateData execution hands its satisfied auto transition to a real owner:
    /// the continuation boundary reserved the instance (Active→Busy) and the chained transition
    /// proceeds with full normal behavior.
    /// </summary>
    [LoggerMessage(
        EventId = 10145,
        Level = LogLevel.Information,
        Message = "UpdateData {TransitionKey} on instance {InstanceId} reserved the instance for its auto-transition continuation {NextTransitionKey}")]
    public static partial void UpdateDataContinuationReserved(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string nextTransitionKey);

    /// <summary>
    /// Logs when an updateData execution drops its satisfied auto transition because the
    /// instance could not be reserved (a competing chain owns it). The competing owner is
    /// already advancing; a later updateData re-evaluates the same conditions.
    /// </summary>
    [LoggerMessage(
        EventId = 10146,
        Level = LogLevel.Warning,
        Message = "UpdateData {TransitionKey} on instance {InstanceId} dropped its auto-transition continuation {NextTransitionKey}: {ErrorCode}")]
    public static partial void UpdateDataContinuationDropped(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string nextTransitionKey,
        string? errorCode);

    /// <summary>
    /// Logs when an updateData execution found the instance parked Busy with no live owner but lost
    /// the continuation claim to a concurrent updateData that satisfied the same auto gate. The
    /// winner is already running the chain from the same state; running it a second time would
    /// repeat every side effect of that chain.
    /// </summary>
    [LoggerMessage(
        EventId = 10182,
        Level = LogLevel.Information,
        Message = "UpdateData {TransitionKey} on instance {InstanceId} lost the continuation claim for {NextTransitionKey} in state {StateKey}; a concurrent continuation owns it")]
    public static partial void UpdateDataContinuationClaimLost(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string nextTransitionKey,
        string? stateKey);

    /// <summary>
    /// Logs when clearing an updateData continuation claim failed. Harmless for correctness: the
    /// claim expires after its TTL; until then a later continuation from the same state drops.
    /// </summary>
    [LoggerMessage(
        EventId = 10183,
        Level = LogLevel.Warning,
        Message = "Failed to release the continuation claim on instance {InstanceId}; it expires after its TTL")]
    public static partial void UpdateDataContinuationClaimReleaseFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    /// <summary>
    /// Logs when the InstanceData write funnel could not acquire the per-instance FOR UPDATE
    /// row lock within lock_timeout — a concurrent writer held it for the whole wait budget.
    /// </summary>
    [LoggerMessage(
        EventId = 10141,
        Level = LogLevel.Warning,
        Message = "Instance data write lock timed out for instance {InstanceId} after {LockTimeoutMs}ms")]
    public static partial void InstanceDataLockWaitTimeout(
        this ILogger logger,
        Guid instanceId,
        int lockTimeoutMs);

    /// <summary>
    /// Logs when the InstanceData write service could not load the workflow's master schema for
    /// pre-persist validation — the append proceeds unvalidated rather than failing the write.
    /// </summary>
    [LoggerMessage(
        EventId = 10148,
        Level = LogLevel.Warning,
        Message = "Failed to load schema {SchemaKey} for instance data validation: {Error}")]
    public static partial void InstanceDataSchemaLoadFailed(
        this ILogger logger,
        string schemaKey,
        string? error);

    /// <summary>
    /// Logs when the master-schema preview at transition intake (vnext#1255) could not evaluate a
    /// request and accepted it, leaving the verdict to the write funnel.
    /// </summary>
    [LoggerMessage(
        EventId = 10276,
        Level = LogLevel.Warning,
        Message = "Master-schema intake preview skipped for instance {InstanceId} (schema {SchemaKey}); the write funnel validates instead")]
    public static partial void IntakeMasterSchemaPreviewSkipped(
        this ILogger logger,
        Exception exception,
        Guid instanceId,
        string? schemaKey);

    /// <summary>
    /// Logs when the write funnel demoted a stale latest row (written by a concurrent
    /// transaction) under the FOR UPDATE lock before inserting the new head.
    /// </summary>
    [LoggerMessage(
        EventId = 10143,
        Level = LogLevel.Debug,
        Message = "Stale latest InstanceData row demoted for instance {InstanceId} before inserting VersionNo {VersionNo}")]
    public static partial void InstanceDataStaleLatestDemoted(
        this ILogger logger,
        Guid instanceId,
        long versionNo);

    /// <summary>
    /// Logs when an InstanceData write statement was cancelled by statement_timeout.
    /// </summary>
    [LoggerMessage(
        EventId = 10144,
        Level = LogLevel.Warning,
        Message = "Instance data write statement timed out for instance {InstanceId} after {StatementTimeoutMs}ms")]
    public static partial void InstanceDataWriteStatementTimeout(
        this ILogger logger,
        Guid instanceId,
        int statementTimeoutMs);

    /// <summary>
    /// Logs when an active job already exists for the same instance and transition key,
    /// causing the request to be rejected with 409 Conflict.
    /// </summary>
    [LoggerMessage(
        EventId = 10095,
        Level = LogLevel.Warning,
        Message = "Transition job {JobName} already active for instance {InstanceId} transition {TransitionKey}, returning 409 conflict")]
    public static partial void TransitionJobAlreadyQueued(
        this ILogger logger,
        string jobName,
        Guid instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when a cancel transition is detected.
    /// </summary>
    [LoggerMessage(
        EventId = 10005,
        Level = LogLevel.Information,
        Message = "Cancel transition detected for instance {InstanceId}")]
    public static partial void CancelTransitionDetected(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when skipping to finish step for cancel transition.
    /// </summary>
    [LoggerMessage(
        EventId = 10006,
        Level = LogLevel.Information,
        Message = "Skipping normal pipeline steps for cancel transition, jumping to Finish step for instance {InstanceId}")]
    public static partial void CancelSkipToFinish(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when an instance is being canceled.
    /// </summary>
    [LoggerMessage(
        EventId = 10007,
        Level = LogLevel.Information,
        Message = "Canceling instance {InstanceId}")]
    public static partial void InstanceCanceling(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when an instance is being completed.
    /// </summary>
    [LoggerMessage(
        EventId = 10008,
        Level = LogLevel.Information,
        Message = "Completing instance {InstanceId}")]
    public static partial void InstanceCompleting(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when an automatic transition is selected for execution.
    /// </summary>
    [LoggerMessage(
        EventId = 10009,
        Level = LogLevel.Information,
        Message = "Automatic transition selected for execution. TransitionKey={TransitionKey}, StateKey={StateKey}, InstanceId={InstanceId}")]
    public static partial void AutoTransitionSelected(
        this ILogger logger,
        string transitionKey,
        string stateKey,
        Guid instanceId);

    /// <summary>
    /// Logs when a transition timer is skipped due to missing configuration.
    /// </summary>
    [LoggerMessage(
        EventId = 10010,
        Level = LogLevel.Warning,
        Message = "Transition {TransitionKey} has no timer defined, skipping scheduling")]
    public static partial void TransitionTimerSkipped(
        this ILogger logger,
        string transitionKey);

    /// <summary>
    /// Logs when an exit transition is detected.
    /// </summary>
    [LoggerMessage(
        EventId = 10013,
        Level = LogLevel.Information,
        Message = "Exit transition detected for instance {InstanceId}")]
    public static partial void ExitTransitionDetected(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when skipping to finish step for exit transition.
    /// </summary>
    [LoggerMessage(
        EventId = 10014,
        Level = LogLevel.Information,
        Message = "Skipping normal pipeline steps for exit transition, jumping to Finish step for instance {InstanceId}")]
    public static partial void ExitSkipToFinish(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when a transition rule validation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10040,
        Level = LogLevel.Warning,
        Message = "Transition rule failed for {TransitionKey} on instance {InstanceId}: {Reason}")]
    public static partial void TransitionRuleFailed(
        this ILogger logger,
        string transitionKey,
        Guid instanceId,
        string reason);

    /// <summary>
    /// Logs when automatic transition has no rule defined.
    /// </summary>
    [LoggerMessage(
        EventId = 10044,
        Level = LogLevel.Warning,
        Message = "Auto-transition {TransitionKey} has no rule defined")]
    public static partial void AutoTransitionNoRule(
        this ILogger logger,
        string transitionKey);

    /// <summary>
    /// Logs when maximum automatic transition hops are exceeded.
    /// </summary>
    [LoggerMessage(
        EventId = 10045,
        Level = LogLevel.Warning,
        Message = "Maximum auto transition hops ({MaxHops}) exceeded for instance {InstanceId}, chain {ExecutionChainId}")]
    public static partial void MaxAutoHopsExceeded(
        this ILogger logger,
        int maxHops,
        Guid instanceId,
        string? executionChainId);

    /// <summary>
    /// Logs when transition chain depth limit is exceeded in the pipeline.
    /// This indicates a potential infinite loop in automatic transition chains.
    /// </summary>
    [LoggerMessage(
        EventId = 10053,
        Level = LogLevel.Warning,
        Message = "Transition chain depth limit exceeded ({CurrentDepth}/{MaxDepth}) for transition '{TransitionKey}'")]
    public static partial void TransitionChainDepthExceeded(
        this ILogger logger,
        int currentDepth,
        int maxDepth,
        string? transitionKey);

    /// <summary>
    /// Logs when asynchronous transition enqueue fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10046,
        Level = LogLevel.Error,
        Message = "Asynchronous transition execution failed for {TransitionKey} on instance {InstanceId}")]
    public static partial void TransitionEnqueueFailed(
        this ILogger logger,
        string transitionKey,
        string instanceId);

    /// <summary>
    /// Logs when attempting to cancel an already completed instance.
    /// </summary>
    [LoggerMessage(
        EventId = 10047,
        Level = LogLevel.Warning,
        Message = "Cannot cancel instance {InstanceId}: already in {Status} state")]
    public static partial void CancelInstanceAlreadyCompleted(
        this ILogger logger,
        Guid instanceId,
        string status);

    /// <summary>
    /// Logs when target state is null during finish processing.
    /// </summary>
    [LoggerMessage(
        EventId = 10048,
        Level = LogLevel.Warning,
        Message = "Target state is null for instance {InstanceId}")]
    public static partial void TargetStateNull(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when no automatic transition condition is satisfied.
    /// </summary>
    [LoggerMessage(
        EventId = 10049,
        Level = LogLevel.Warning,
        Message = "No automatic transition condition is satisfied for current state. StateKey={StateKey}, InstanceId={InstanceId}, EvaluatedTransitions={TransitionKeys}")]
    public static partial void AutoTransitionConditionNotSatisfied(
        this ILogger logger,
        string stateKey,
        Guid instanceId,
        string transitionKeys);

    /// <summary>
    /// Logs when a Dynamic Expresso condition script cannot be decoded.
    /// </summary>
    [LoggerMessage(
        EventId = 10158,
        Level = LogLevel.Warning,
        Message = "Dynamic Expresso condition script has invalid encoding: {Reason}")]
    public static partial void DynamicExpressoConditionInvalidEncoding(
        this ILogger logger,
        string reason);

    /// <summary>
    /// Logs when Dynamic Expresso condition evaluation throws.
    /// </summary>
    [LoggerMessage(
        EventId = 10159,
        Level = LogLevel.Error,
        Message = "Dynamic Expresso condition evaluation failed: {Reason}")]
    public static partial void DynamicExpressoConditionEvaluationFailed(
        this ILogger logger,
        string reason);

    /// <summary>
    /// Logs when attempting to exit an already completed instance.
    /// </summary>
    [LoggerMessage(
        EventId = 10055,
        Level = LogLevel.Warning,
        Message = "Cannot exit instance {InstanceId}: already in {Status} state")]
    public static partial void ExitInstanceAlreadyCompleted(
        this ILogger logger,
        Guid instanceId,
        string status);

    /// <summary>
    /// Logs when inline transition execution fails during re-entry.
    /// </summary>
    [LoggerMessage(
        EventId = 10050,
        Level = LogLevel.Error,
        Message = "Inline execution failed for instance {InstanceId}, chain {ExecutionChainId}, workflow {WorkflowKey}, transition {TransitionKey}, trigger {TriggerType}: {ErrorMessage}")]
    public static partial void InlineExecutionFailed(
        this ILogger logger,
        string errorMessage,
        Guid instanceId,
        string? executionChainId,
        string workflowKey,
        string transitionKey,
        string triggerType);

    /// <summary>
    /// Logs when inline execution throws an exception during post-commit auto chain processing.
    /// </summary>
    [LoggerMessage(
        EventId = 10051,
        Level = LogLevel.Error,
        Message = "Inline execution exception for instance {InstanceId}, chain {ExecutionChainId}, transition {TransitionKey}")]
    public static partial void InlineExecutionException(
        this ILogger logger,
        Exception exception,
        Guid instanceId,
        string? executionChainId,
        string transitionKey);

    /// <summary>
    /// Logs when auto chain processing fails without any successful transitions.
    /// </summary>
    [LoggerMessage(
        EventId = 10052,
        Level = LogLevel.Warning,
        Message = "Auto chain processing failed: attempted {AttemptedCount} transitions with {Hops} hops, none succeeded")]
    public static partial void AutoChainProcessingFailed(
        this ILogger logger,
        int attemptedCount,
        int hops);

    /// <summary>
    /// Logs when scheduled jobs are being canceled for a state's transitions.
    /// </summary>
    [LoggerMessage(
        EventId = 10056,
        Level = LogLevel.Debug,
        Message = "Canceling scheduled jobs for instance {InstanceId}, state {StateKey}, transitions: {TransitionKeys}")]
    public static partial void ScheduledJobsCanceling(
        this ILogger logger,
        Guid instanceId,
        string stateKey,
        string transitionKeys);

    /// <summary>
    /// Logs when scheduled jobs cancellation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10057,
        Level = LogLevel.Warning,
        Message = "Failed to cancel scheduled jobs for instance {InstanceId}, transitions: {TransitionKeys}")]
    public static partial void ScheduledJobsCancellationFailed(
        this ILogger logger,
        Guid instanceId,
        string transitionKeys);

    /// <summary>
    /// Logs when state-specific scheduled jobs are successfully processed.
    /// </summary>
    [LoggerMessage(
        EventId = 10058,
        Level = LogLevel.Information,
        Message = "Processed {Count} scheduled jobs for instance {InstanceId}, transitions: {TransitionKeys}")]
    public static partial void StateTransitionsJobsCanceled(
        this ILogger logger,
        int count,
        Guid instanceId,
        string transitionKeys);

    /// <summary>
    /// Logs when error boundary Abort action is executed; instance will be marked Faulted.
    /// </summary>
    [LoggerMessage(
        EventId = 10059,
        Level = LogLevel.Information,
        Message = "Abort for task {TaskKey}. Instance will be marked Faulted.")]
    public static partial void ErrorBoundaryAbortInstanceFaulted(
        this ILogger logger,
        string taskKey);

    /// <summary>
    /// Logs when the transition pipeline begins execution with an execution profile applied.
    /// </summary>
    [LoggerMessage(
        EventId = 10060,
        Level = LogLevel.Debug,
        Message = "Pipeline executing with profile '{ProfileName}', {StepCount} steps, chain depth {ChainDepth}")]
    public static partial void PipelineExecutingWithProfile(
        this ILogger logger,
        string profileName,
        int stepCount,
        int chainDepth);

    /// <summary>
    /// Logs how many lifecycle steps were excluded for a transition according to the active profile.
    /// </summary>
    [LoggerMessage(
        EventId = 10061,
        Level = LogLevel.Debug,
        Message = "Profile '{ProfileName}' excluded {ExcludedCount} steps for transition {TransitionKey}")]
    public static partial void ProfileExcludedSteps(
        this ILogger logger,
        string profileName,
        int excludedCount,
        string transitionKey);

    /// <summary>
    /// Logs when an instance is about to be marked faulted due to an unhandled pipeline error.
    /// </summary>
    [LoggerMessage(
        EventId = 10130,
        Level = LogLevel.Warning,
        Message = "Marking instance {InstanceId} as faulted due to unhandled pipeline error: {ErrorCode} - {ErrorMessage}")]
    public static partial void InstanceFaultedDueToPipelineError(
        this ILogger logger,
        Guid instanceId,
        string? errorCode,
        string? errorMessage,
        Exception? cause);

    /// <summary>
    /// Logs when an instance has been successfully persisted as faulted.
    /// </summary>
    [LoggerMessage(
        EventId = 10131,
        Level = LogLevel.Information,
        Message = "Instance {InstanceId} marked as faulted successfully. Client will receive Status = 'F'")]
    public static partial void InstanceFaultedSuccessfully(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when the workflow-level output script fails during sync response enrichment.
    /// Execution continues and falls back to raw instance attributes.
    /// </summary>
    [LoggerMessage(
        EventId = 10132,
        Level = LogLevel.Error,
        Message = "Workflow '{WorkflowKey}' output script failed. Falling back to raw instance attributes.")]
    public static partial void WorkflowOutputScriptFailed(
        this ILogger logger,
        string workflowKey,
        Exception exception);

    /// <summary>
    /// Logs when ScheduleTransitionsStep skips arming a state's scheduled transitions because the
    /// Auto step (which runs just before it) already selected a winning next transition — the
    /// instance is leaving the state immediately, so arming would be pure churn.
    /// </summary>
    [LoggerMessage(
        EventId = 10156,
        Level = LogLevel.Debug,
        Message = "Scheduled transitions for state {StateKey} not armed on instance {InstanceId}: auto step already selected next transition {NextTransitionKey}")]
    public static partial void ScheduledTransitionsSkippedForChainedNext(
        this ILogger logger, string stateKey, Guid instanceId, string nextTransitionKey);

    #endregion

    #region Task Execution

    /// <summary>
    /// Logs when a task execution fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10071,
        Level = LogLevel.Error,
        Message = "Task {TaskKey} ({TaskType}) failed for instance {InstanceId}")]
    public static partial void TaskExecutionFailed(
        this ILogger logger,
        Exception exception,
        string taskKey,
        string taskType,
        Guid instanceId);

    /// <summary>
    /// Logs the exception of a task script that threw — an input/output mapping, a script task, a
    /// cache key — with its stack trace, the same detail the incident keeps (vnext#1268).
    /// </summary>
    [LoggerMessage(
        EventId = 10273,
        Level = LogLevel.Error,
        Message = "Task script failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}")]
    public static partial void TaskScriptFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        Exception exception);

    /// <summary>
    /// Logs the exception of a transition mapping that threw while an instance was being started:
    /// the start answers with the error and records no incident, so the log is where its stack trace
    /// goes (vnext#1268).
    /// </summary>
    [LoggerMessage(
        EventId = 10269,
        Level = LogLevel.Error,
        Message = "Start transition mapping failed. Workflow={WorkflowKey}, TransitionKey={TransitionKey}, InstanceId={InstanceId}")]
    public static partial void StartTransitionMappingFailed(
        this ILogger logger,
        string workflowKey,
        string transitionKey,
        Guid instanceId,
        Exception exception);

    /// <summary>
    /// Logs the exception of a condition script that threw. An automatic-transition rule that fails
    /// counts as not satisfied and records no incident, so the log is where its stack trace goes
    /// (vnext#1268).
    /// </summary>
    [LoggerMessage(
        EventId = 10270,
        Level = LogLevel.Error,
        Message = "Condition script failed. InstanceId={InstanceId}, TransitionKey={TransitionKey}")]
    public static partial void ConditionScriptFailed(
        this ILogger logger,
        Guid instanceId,
        string? transitionKey,
        Exception exception);

    /// <summary>
    /// Logs that a hop failed inside <c>CreateTransitionRecordStep</c> — its mapping, its data write or the
    /// master-schema check — before its transition record was saved, and that the record was saved
    /// unfinished so retry can re-run the hop (vnext#1252).
    /// </summary>
    [LoggerMessage(
        EventId = 10271,
        Level = LogLevel.Information,
        Message = "Transition {TransitionKey} failed before its record was saved; record {TransitionRecordId} kept open for retry. InstanceId={InstanceId}")]
    public static partial void FailedTransitionRecorded(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        Guid transitionRecordId);

    /// <summary>
    /// Logs that the open record of a hop that failed inside <c>CreateTransitionRecordStep</c> could not be
    /// saved. The hop still faults the instance; retry then finds no open record (<c>Instance:100028</c>) and
    /// the reserved cancel is the way out (vnext#1252).
    /// </summary>
    [LoggerMessage(
        EventId = 10272,
        Level = LogLevel.Warning,
        Message = "The record of failed transition {TransitionKey} could not be saved; retry will not find it. InstanceId={InstanceId}")]
    public static partial void FailedTransitionRecordNotSaved(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        Exception exception);

    /// <summary>
    /// Logs when task input mapping/handler fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10072,
        Level = LogLevel.Error,
        Message = "Task input handler failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskInputHandlerFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when task output mapping/handler fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10073,
        Level = LogLevel.Error,
        Message = "Task output handler failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskOutputHandlerFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when a declarative task mapping (the binding's <c>input</c> or <c>output</c> block) fails: a path that
    /// cannot be written, an expression that throws, an unsupported input surface, or caller roles that could not be
    /// resolved for <c>user</c>. The task fails through the same error-boundary path as a failed script mapping.
    /// </summary>
    [LoggerMessage(
        EventId = 10281,
        Level = LogLevel.Error,
        Message = "Task declarative mapping failed. TaskKey={TaskKey}, TaskType={TaskType}, Phase={Phase}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskDeclarativeMappingFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        string phase,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when a transition's declarative <c>output</c> block fails (an expression that throws, a path that cannot be
    /// written, a block that does not build, caller roles that could not be resolved for <c>user</c>). The transition
    /// fails with the same error a failing <c>transitions[].mapping</c> script returns; a block has no exception, so
    /// this line is its counterpart of the script's stack trace (incident <c>FailureCause</c> /
    /// <c>StartTransitionMappingFailed</c>).
    /// </summary>
    [LoggerMessage(
        EventId = 10277,
        Level = LogLevel.Error,
        Message = "Transition declarative output mapping failed. Workflow={WorkflowKey}, TransitionKey={TransitionKey}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TransitionDeclarativeOutputFailed(
        this ILogger logger,
        string workflowKey,
        string transitionKey,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when a SubFlow state's declarative <c>input</c> block fails (an expression that throws, a path that cannot be
    /// written, a block that does not build, <c>tags</c> that is not an array of strings, caller roles that could not be
    /// resolved for <c>user</c>). The SubFlow start fails before any child is created, with the same error a failing
    /// <c>subFlow.mapping</c> InputHandler returns; a block has no exception, so this line is its counterpart of the
    /// script's stack trace.
    /// </summary>
    [LoggerMessage(
        EventId = 10278,
        Level = LogLevel.Error,
        Message = "SubFlow declarative input mapping failed. Workflow={WorkflowKey}, StateKey={StateKey}, SubFlowKey={SubFlowKey}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void SubFlowDeclarativeInputFailed(
        this ILogger logger,
        string workflowKey,
        string stateKey,
        string subFlowKey,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when a SubFlow state's declarative <c>output</c> block fails (an expression that throws, a path that cannot
    /// be written, a block that does not build, a select without <c>into</c> that is not an object, <c>user</c> roles
    /// read with no child settler). The result is the error a failing <c>subFlow.mapping</c> OutputHandler returns
    /// (<c>SubFlowOutputMappingFailed</c>): the completion path faults the parent, the fault path logs and settles. A
    /// block has no exception, so this line is its counterpart of the script's stack trace. A caller-role provider
    /// failure is not logged here: it is transient (redelivered on completion).
    /// </summary>
    [LoggerMessage(
        EventId = 10279,
        Level = LogLevel.Error,
        Message = "SubFlow declarative output mapping failed. Workflow={WorkflowKey}, StateKey={StateKey}, SubFlowKey={SubFlowKey}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void SubFlowDeclarativeOutputFailed(
        this ILogger logger,
        string workflowKey,
        string stateKey,
        string subFlowKey,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when a function's <c>output</c> — the <c>IOutputHandler</c> script or the declarative block — fails while
    /// the response is built. The call answers <c>ExtensionExecutionFailed</c>. <paramref name="exception"/> is the
    /// script's exception (or the block's thrown one); null for a block failure reported as a result.
    /// </summary>
    [LoggerMessage(
        EventId = 10280,
        Level = LogLevel.Error,
        Message = "Function '{FunctionKey}' output mapping failed. Domain={Domain}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void FunctionOutputMappingFailed(
        this ILogger logger,
        string functionKey,
        string domain,
        Guid? instanceId,
        string errorMessage,
        Exception? exception);

    /// <summary>
    /// Logs when a declarative task mapping skips an entry because its source is missing (RF-1): a <c>select</c> path
    /// that reads nothing, or a <c>set</c> expression that reads through a missing intermediate. Carries the path or
    /// <c>set</c> key, never the value. The mapping continues; nothing is written for that entry.
    /// </summary>
    [LoggerMessage(
        EventId = 10282,
        Level = LogLevel.Debug,
        Message = "Task declarative mapping entry skipped: missing source. TaskKey={TaskKey}, Phase={Phase}, Path={Path}, Reason={Reason}")]
    public static partial void TaskDeclarativeMappingEntrySkipped(
        this ILogger logger,
        string taskKey,
        string phase,
        string path,
        string reason);

    /// <summary>
    /// Logs when a resource-lock key labelled <c>dynamicExpresso</c> did not evaluate as an expression but ran as a
    /// C# script — the meaning such a key had before the label was honoured. Kept for compatibility; relabel the
    /// script with a file location, or rewrite it as an expression.
    /// </summary>
    [LoggerMessage(
        EventId = 10283,
        Level = LogLevel.Warning,
        Message = "Resource lock key labelled dynamicExpresso ran as a C# script. TransitionKey={TransitionKey}, ExpressionError={ExpressionError}")]
    public static partial void ResourceLockKeyExpressionRanAsScript(
        this ILogger logger,
        string transitionKey,
        string expressionError);

    /// <summary>
    /// Logs when a value slot (transition timer, workflow timeout, SubFlow timeout override, agent prompt, agent
    /// decision) labelled <c>dynamicExpresso</c> did not evaluate as an expression but ran as a C# script — the meaning
    /// such a script had before the label was honoured. Kept for compatibility; relabel the script with a file
    /// location, or rewrite it as an expression.
    /// </summary>
    [LoggerMessage(
        EventId = 10274,
        Level = LogLevel.Warning,
        Message = "Script labelled dynamicExpresso ran as a C# script. Slot={Slot}, ExpressionError={ExpressionError}")]
    public static partial void ScriptLabelledDynamicExpressoRanAsScript(
        this ILogger logger,
        string slot,
        string expressionError);

    /// <summary>
    /// Logs when a Dynamic Expresso key expression (CacheAside <c>key</c>, function cache <c>keyExpression</c> /
    /// <c>generationKeyExpression</c>, resource-lock <c>keyExpression</c>) fails to compile or evaluate, or cannot read the
    /// caller's roles. The key's site decides what the failure means.
    /// </summary>
    [LoggerMessage(
        EventId = 10275,
        Level = LogLevel.Warning,
        Message = "Dynamic Expresso value evaluation failed: {Reason}")]
    public static partial void DynamicExpressoValueEvaluationFailed(
        this ILogger logger,
        string reason);

    /// <summary>
    /// Logs when task envelope creation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10075,
        Level = LogLevel.Error,
        Message = "Task envelope creation failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskEnvelopeCreationFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when task invocation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10076,
        Level = LogLevel.Error,
        Message = "Task invocation failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskInvocationFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when an external (orchestrator-executed) HTTP task request fails at the transport level.
    /// The exception details travel inside the invocation result's metadata (ExceptionType,
    /// StackTrace) — the shared send core never throws.
    /// </summary>
    [LoggerMessage(
        EventId = 10098,
        Level = LogLevel.Error,
        Message = "External HTTP task request failed. TaskKey={TaskKey}, Url={Url}, Error={ErrorMessage}")]
    public static partial void ExternalHttpTaskRequestFailed(
        this ILogger logger,
        string? taskKey,
        string url,
        string errorMessage);

    /// <summary>
    /// Logs when an external (orchestrator-executed) HTTP task request is cancelled.
    /// </summary>
    [LoggerMessage(
        EventId = 10099,
        Level = LogLevel.Warning,
        Message = "External HTTP task request was cancelled. TaskKey={TaskKey}, Url={Url}")]
    public static partial void ExternalHttpTaskRequestCancelled(
        this ILogger logger,
        string? taskKey,
        string url);

    /// <summary>
    /// Logs when an external (orchestrator-executed) HTTP task disables SSL certificate validation.
    /// </summary>
    [LoggerMessage(
        EventId = 10108,
        Level = LogLevel.Debug,
        Message = "SSL certificate validation is disabled for external HTTP task {TaskKey} - URL: {Url}")]
    public static partial void ExternalHttpTaskSslValidationDisabled(
        this ILogger logger,
        string? taskKey,
        string url);

    /// <summary>
    /// Logs when a task's prepared binding is invoked in-process by the orchestrator instead of
    /// being shipped to the Execution service (issue #1007).
    /// </summary>
    [LoggerMessage(
        EventId = 10169,
        Level = LogLevel.Debug,
        Message = "Task {TaskKey} ({TaskType}) invoked in-process by the orchestrator [reason={Reason}]")]
    public static partial void TaskInvokedLocally(
        this ILogger logger, string taskKey, string taskType, string reason);

    /// <summary>
    /// Logs when an in-process (orchestrator-local) task invocation fails. Generic across local
    /// task types deliberately: for the HTTP-shaped invokers (HTTP, SOAP, Dapr service invocation)
    /// this is a connection/DNS/timeout failure with no status code; for a type with no wire status
    /// code at all (state store) it covers any non-cancelled failure. The message stays agnostic to
    /// which so it does not mislabel a non-transport failure as one.
    /// <para>
    /// <b>There is deliberately no <see cref="Exception"/> parameter, and none is available to
    /// pass.</b> The shared invocation cores catch their own exceptions by contract — they return a
    /// failed result and never throw — so by the time a local invoker decides to log, the exception
    /// object is gone and only what the core preserved remains. What it preserves is the message
    /// and <c>Metadata["ExceptionType"]</c>, so the type is carried here explicitly rather than
    /// being dropped: every call site already computes it to decide Error-versus-metered, and
    /// discarding it left this log strictly poorer than the journal row for the same failure.
    /// Callers pass <c>null</c> when the core stamped no type, which is itself the signal that the
    /// failure was a returned validation error rather than a thrown one.
    /// </para>
    /// </summary>
    [LoggerMessage(
        EventId = 10170,
        Level = LogLevel.Error,
        Message = "In-process invocation of task {TaskKey} ({TaskType}) failed: {Error} [exceptionType={ExceptionType}]")]
    public static partial void LocalTaskInvocationFailed(
        this ILogger logger, string? taskKey, string taskType, string error, string? exceptionType);

    /// <summary>
    /// Logs when an in-process (orchestrator-local) task invocation is cancelled — ordinary
    /// traffic (a caller timing out, an instance cancelled mid-call), carved out of
    /// <see cref="LocalTaskInvocationFailed"/> so cancellation does not trip anything alerting on
    /// this invoker's Error rate.
    /// </summary>
    [LoggerMessage(
        EventId = 10171,
        Level = LogLevel.Warning,
        Message = "In-process invocation of task {TaskKey} ({TaskType}) was cancelled")]
    public static partial void LocalTaskInvocationCancelled(
        this ILogger logger, string? taskKey, string taskType);

    /// <summary>
    /// Logs when an in-process (orchestrator-local) task invocation bypasses SSL certificate
    /// validation — a security-relevant signal every other invocation path already announces
    /// (the Execution host's HTTP and SOAP invokers, and the local HTTP path's
    /// <c>ExternalHttpTaskSslValidationDisabled</c>). Generic across local task types deliberately:
    /// unlike that HTTP-specific event, this one is meant to be shared by every local invoker that
    /// has an SSL-validation flag, starting with SOAP.
    /// </summary>
    [LoggerMessage(
        EventId = 10172,
        Level = LogLevel.Debug,
        Message = "SSL certificate validation is disabled for in-process task {TaskKey} ({TaskType}) - Url: {Url}")]
    public static partial void LocalTaskInvocationSslValidationDisabled(
        this ILogger logger, string? taskKey, string taskType, string url);

    /// <summary>
    /// Logs when an in-process (orchestrator-local) task invocation is aborted by
    /// <see cref="BBT.Workflow.Tasks.Invocation.TaskInvocationOptions.LocalInvocationTimeoutSeconds"/> —
    /// the local-path counterpart of the remote path's own-timer log line
    /// (<c>RemoteInvokerService</c>, <c>[timeout.layer=remote]</c>). Distinct from
    /// <see cref="LocalTaskInvocationCancelled"/>: this fires only when OUR linked timer expired,
    /// never when the caller's own token did.
    /// </summary>
    [LoggerMessage(
        EventId = 10174,
        Level = LogLevel.Error,
        Message = "In-process invocation of task {TaskKey} ({TaskType}) timed out after {TimeoutSeconds}s [timeout.layer=local]")]
    public static partial void LocalTaskInvocationTimedOut(
        this ILogger logger, string? taskKey, string taskType, int timeoutSeconds);

    /// <summary>
    /// Logs when a DEFERRED arm of an accepted async transition failed AFTER the status flip and
    /// the durable job row had committed, and the accept fell back to the transactional outbox: the
    /// Inbox relay re-arms the same job (idempotent by job name), the instance stays Busy until it
    /// does, and the request still returns 202. Chosen over releasing the flip because an arm
    /// failure is ambiguous — the scheduler may have registered the job before the client saw the
    /// error — and releasing while it is live would break single-owner-Busy. Before this fallback
    /// the arm exception was rethrown bare and the instance stayed durably Busy (finding AB-17).
    /// </summary>
    [LoggerMessage(
        EventId = 10178,
        Level = LogLevel.Warning,
        Message = "Arming transition job {JobName} failed after accept; fell back to the outbox for durable re-arm (instance {InstanceId}, transition {TransitionKey})")]
    public static partial void TransitionJobArmFailedFellBackToOutbox(
        this ILogger logger, Exception exception, string jobName, Guid instanceId, string transitionKey);

    /// <summary>
    /// Logs when even the outbox fallback for a failed deferred arm could not be published. The
    /// durable job row is committed but nothing is armed and no outbox row was staged, so the
    /// instance stays Busy until manual recovery — the operator's signal for the residual
    /// double-failure window (scheduler AND database both unavailable).
    /// </summary>
    [LoggerMessage(
        EventId = 10180,
        Level = LogLevel.Error,
        Message = "Arm-failure outbox fallback failed for job {JobName} (instance {InstanceId}, transition {TransitionKey}); the instance stays Busy until manual recovery")]
    public static partial void TransitionJobArmOutboxFallbackFailed(
        this ILogger logger, Exception exception, string jobName, Guid instanceId, string transitionKey);

    /// <summary>
    /// Logs when a timer firing in an interaction wait (a Busy-subtype state declaring an
    /// <c>interaction</c>) takes over the instance's ownerless Busy instead of being refused as busy.
    /// </summary>
    [LoggerMessage(
        EventId = 10181,
        Level = LogLevel.Information,
        Message = "Scheduled transition {TransitionKey} took over the parked Busy of instance {InstanceId} in interaction wait {StateKey}")]
    public static partial void ScheduledTransitionTookOverInteractionWait(
        this ILogger logger, Guid instanceId, string stateKey, string transitionKey);

    // ---- Task execution / per-hop step hot-path logs (10240–10262, one contiguous block) ----

    /// <summary>
    /// Per-task start of the error-aware execution loop (TaskExecutionEngine). Was Information; demoted to Debug — it fires on every task.
    /// </summary>
    [LoggerMessage(
        EventId = 10240,
        Level = LogLevel.Debug,
        Message = "Executing task {TaskKey} with error-aware retry.")]
    public static partial void TaskExecutionStarting(
        this ILogger logger, string taskKey);

    /// <summary>
    /// Per-task success of the error-aware execution loop. Was Information; demoted to Debug — it fires on every task.
    /// </summary>
    [LoggerMessage(
        EventId = 10241,
        Level = LogLevel.Debug,
        Message = "Task {TaskKey} completed successfully. Total duration: {Duration}ms")]
    public static partial void TaskExecutionSucceeded(
        this ILogger logger, string taskKey, long duration);

    /// <summary>
    /// Business failure with no ErrorBoundary at any level; unhandled, so the transition faults
    /// with an incident (vnext#1257).
    /// </summary>
    [LoggerMessage(
        EventId = 10242,
        Level = LogLevel.Debug,
        Message = "Task {TaskKey} failed with business error and no ErrorBoundary is defined. The failure is unhandled; the transition will fault.")]
    public static partial void TaskBusinessFailureWithoutBoundary(
        this ILogger logger, string taskKey);

    /// <summary>
    /// No task-journal persistence strategy exists for the execution origin.
    /// </summary>
    [LoggerMessage(
        EventId = 10243,
        Level = LogLevel.Debug,
        Message = "No persistence strategy found for origin {TaskExecutionOrigin}, skipping persistence")]
    public static partial void TaskPersistenceStrategyNotFound(
        this ILogger logger, string taskExecutionOrigin);

    /// <summary>
    /// One execution attempt of a task (TaskExecutionEngine.ExecuteCoreAsync).
    /// </summary>
    [LoggerMessage(
        EventId = 10244,
        Level = LogLevel.Debug,
        Message = "Executing task {TaskKey} of type {TaskType} for instance {InstanceId} (retry attempt)")]
    public static partial void TaskExecutionAttemptStarting(
        this ILogger logger, string taskKey, string taskType, Guid? instanceId);

    /// <summary>
    /// A task executor starts its template-method lifecycle (TaskExecutorBase).
    /// </summary>
    [LoggerMessage(
        EventId = 10245,
        Level = LogLevel.Debug,
        Message = "Executing task {TaskKey} with executor {Executor}")]
    public static partial void TaskExecutorStarting(
        this ILogger logger, string taskKey, string executor);

    /// <summary>
    /// SetBusyStep skipped: the instance is already Busy.
    /// </summary>
    [LoggerMessage(
        EventId = 10246,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} is already Busy, skipping SetBusyStep")]
    public static partial void SetBusySkippedAlreadyBusy(
        this ILogger logger, Guid instanceId);

    /// <summary>
    /// SetBusyStep skipped: the instance is already completed.
    /// </summary>
    [LoggerMessage(
        EventId = 10247,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} is already completed, skipping SetBusyStep")]
    public static partial void SetBusySkippedCompleted(
        this ILogger logger, Guid instanceId);

    /// <summary>
    /// SetBusyStep aligned the in-memory aggregate to the Busy row admission already wrote.
    /// </summary>
    [LoggerMessage(
        EventId = 10248,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} aggregate aligned to admission's Busy for transition {TransitionKey}")]
    public static partial void SetBusyAlignedToAdmission(
        this ILogger logger, Guid instanceId, string transitionKey);

    /// <summary>
    /// SetBusyStep's CAS flipped the row to Busy.
    /// </summary>
    [LoggerMessage(
        EventId = 10249,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} set to Busy for transition {TransitionKey}")]
    public static partial void SetBusyFlipped(
        this ILogger logger, Guid instanceId, string transitionKey);

    /// <summary>
    /// SetBusyStep's CAS found the row no longer Active.
    /// </summary>
    [LoggerMessage(
        EventId = 10250,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} was no longer Active at SetBusy for transition {TransitionKey}; continuing without the flip")]
    public static partial void SetBusyFlipLost(
        this ILogger logger, Guid instanceId, string transitionKey);

    /// <summary>
    /// ResolveAvailableStep deferred the Active status to after post-commit.
    /// </summary>
    [LoggerMessage(
        EventId = 10251,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} deferred Available status after transition to state {TargetState}")]
    public static partial void ResolveAvailableDeferred(
        this ILogger logger, Guid instanceId, string targetState);

    /// <summary>
    /// ResolveAvailableStep skipped: this execution does not own the status.
    /// </summary>
    [LoggerMessage(
        EventId = 10252,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} status not owned by this execution, skipping ResolveAvailableStep")]
    public static partial void ResolveAvailableSkippedNotOwner(
        this ILogger logger, Guid instanceId);

    /// <summary>
    /// ResolveAvailableStep skipped: not Busy or already completed.
    /// </summary>
    [LoggerMessage(
        EventId = 10253,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} is not Busy or already completed, skipping ResolveAvailableStep")]
    public static partial void ResolveAvailableSkippedNotBusy(
        this ILogger logger, Guid instanceId);

    /// <summary>
    /// ResolveAvailableStep keeps Busy: an automatic transition continues the chain.
    /// </summary>
    [LoggerMessage(
        EventId = 10254,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} has NextTransition ({NextTransition}), staying Busy")]
    public static partial void ResolveAvailableStayBusyNextTransition(
        this ILogger logger, Guid instanceId, string nextTransition);

    /// <summary>
    /// ResolveAvailableStep keeps Busy: terminal reached.
    /// </summary>
    [LoggerMessage(
        EventId = 10255,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} reached terminal state {TargetState}, staying Busy")]
    public static partial void ResolveAvailableStayBusyTerminal(
        this ILogger logger, Guid instanceId, string targetState);

    /// <summary>
    /// ResolveAvailableStep found no target state (defensive).
    /// </summary>
    [LoggerMessage(
        EventId = 10256,
        Level = LogLevel.Warning,
        Message = "Instance {InstanceId} has null target state, skipping ResolveAvailableStep")]
    public static partial void ResolveAvailableNullTarget(
        this ILogger logger, Guid instanceId);

    /// <summary>
    /// ResolveAvailableStep keeps Busy: the target state has the Busy subtype.
    /// </summary>
    [LoggerMessage(
        EventId = 10257,
        Level = LogLevel.Warning,
        Message = "Instance {InstanceId} has Busy subtype in state {TargetState}, skipping ResolveAvailableStep")]
    public static partial void ResolveAvailableBusySubtype(
        this ILogger logger, Guid instanceId, string targetState);

    /// <summary>
    /// ResolveAvailableStep leaves a Finish state to HandleFinishStep.
    /// </summary>
    [LoggerMessage(
        EventId = 10258,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} is in Finish state, status will be Completed")]
    public static partial void ResolveAvailableFinishState(
        this ILogger logger, Guid instanceId);

    /// <summary>
    /// ResolveAvailableStep keeps Busy: the target state has automatic transitions.
    /// </summary>
    [LoggerMessage(
        EventId = 10259,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} target state {TargetState} has auto transitions, staying Busy")]
    public static partial void ResolveAvailableStayBusyAutoTransitions(
        this ILogger logger, Guid instanceId, string targetState);

    /// <summary>
    /// ResolveAvailableStep: all conditions for Available are met.
    /// </summary>
    [LoggerMessage(
        EventId = 10260,
        Level = LogLevel.Debug,
        Message = "Instance {InstanceId} meets all conditions for Available status in state {TargetState}")]
    public static partial void ResolveAvailableConditionsMet(
        this ILogger logger, Guid instanceId, string targetState);

    /// <summary>
    /// Logs when a rule on a transition schema entry could not be evaluated. The entry is skipped.
    /// </summary>
    [LoggerMessage(
        EventId = 10261,
        Level = LogLevel.Warning,
        Message = "Transition {TransitionKey} schema rule evaluation failed for entry {SchemaKey}: {ErrorMessage}. Skipping entry.")]
    public static partial void TransitionSchemaRuleEvaluationFailed(
        this ILogger logger, string transitionKey, string schemaKey, string errorMessage);

    /// <summary>
    /// Logs when a transition declares rule-based schemas and no entry matched.
    /// </summary>
    [LoggerMessage(
        EventId = 10262,
        Level = LogLevel.Warning,
        Message = "Transition {TransitionKey} has no schema entry matching the instance")]
    public static partial void TransitionSchemaNotMatched(
        this ILogger logger, string transitionKey);

    /// <summary>
    /// Logs when task instance resolution fails (for DirectTrigger, GetInstanceData).
    /// </summary>
    [LoggerMessage(
        EventId = 10077,
        Level = LogLevel.Error,
        Message = "Task instance resolution failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskInstanceResolutionFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when local task execution fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10078,
        Level = LogLevel.Error,
        Message = "Local task execution failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskLocalExecutionFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        string instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when remote task execution fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10079,
        Level = LogLevel.Error,
        Message = "Remote task execution failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskRemoteExecutionFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when task script compilation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10080,
        Level = LogLevel.Error,
        Message = "Task script compilation failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskScriptCompilationFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when task correlation creation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10081,
        Level = LogLevel.Error,
        Message = "Task correlation creation failed. TaskKey={TaskKey}, TaskType={TaskType}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void TaskCorrelationFailed(
        this ILogger logger,
        string taskKey,
        string taskType,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when notification default script retrieval fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10082,
        Level = LogLevel.Warning,
        Message = "Notification default script retrieval failed. TaskKey={TaskKey}, InstanceId={InstanceId}")]
    public static partial void NotificationScriptRetrievalFailed(
        this ILogger logger,
        string taskKey,
        Guid instanceId);

    #endregion

    #region Fan-Out Execution

    /// <summary>
    /// Logs when a fan-out batch begins dispatching its items. Paired with
    /// <see cref="FanOutBatchCompleted"/>: the two together bracket the batch and give the
    /// operator its size and bounds before anything runs.
    /// </summary>
    /// <remarks>
    /// <paramref name="itemAlias"/> is the task's readability label for one item, or a neutral
    /// substitute when it declares none — it is a separate structured field rather than being
    /// folded into the count so a log backend can still facet on it.
    /// </remarks>
    [LoggerMessage(
        EventId = 10150,
        Level = LogLevel.Information,
        Message = "FanOut batch started. TaskKey={TaskKey}, Items={ItemCount} '{ItemAlias}', MaxDop={MaxDegreeOfParallelism}, JoinPolicy={JoinPolicy}, InstanceId={InstanceId}")]
    public static partial void FanOutBatchStarted(
        this ILogger logger,
        string taskKey,
        int itemCount,
        string itemAlias,
        int maxDegreeOfParallelism,
        string joinPolicy,
        Guid instanceId);

    /// <summary>
    /// Logs a single failed fan-out item. Warning, not Error: one failed item is a recoverable
    /// outcome the join policy decides on — only the batch's verdict can fault the transition.
    /// This is the log line that names WHICH item among N went wrong.
    /// It carries the error MESSAGE as well as the code: the message is otherwise only attached to
    /// the item span, and item spans are emitted at Verbose tracing detail only — so at the default
    /// level the reason a fan-out item failed would be unrecoverable from logs.
    /// </summary>
    [LoggerMessage(
        EventId = 10151,
        Level = LogLevel.Warning,
        Message = "FanOut item failed. TaskKey={TaskKey}, ItemKey={ItemKey}, Index={ItemIndex}, ErrorCode={ErrorCode}, ErrorMessage={ErrorMessage}, InstanceId={InstanceId}")]
    public static partial void FanOutItemFailed(
        this ILogger logger,
        string taskKey,
        string itemKey,
        int itemIndex,
        string errorCode,
        string? errorMessage,
        Guid instanceId);

    /// <summary>
    /// Logs the settled counters of a fan-out batch, including the wall-clock duration of the
    /// whole batch (queueing included).
    /// </summary>
    [LoggerMessage(
        EventId = 10152,
        Level = LogLevel.Information,
        Message = "FanOut batch completed. TaskKey={TaskKey}, Total={Total}, Succeeded={Succeeded}, Failed={Failed}, DurationMs={DurationMs}, InstanceId={InstanceId}")]
    public static partial void FanOutBatchCompleted(
        this ILogger logger,
        string taskKey,
        int total,
        int succeeded,
        int failed,
        long durationMs,
        Guid instanceId);

    /// <summary>
    /// Logs when a fan-out batch hit its <c>batchTimeoutSeconds</c> deadline, reporting how many
    /// items had settled on their own before the deadline cut the rest short.
    /// </summary>
    [LoggerMessage(
        EventId = 10153,
        Level = LogLevel.Warning,
        Message = "FanOut batch timed out. TaskKey={TaskKey}, Settled={SettledCount}/{Total}, BatchTimeout={BatchTimeoutSeconds}s, InstanceId={InstanceId}")]
    public static partial void FanOutBatchTimedOut(
        this ILogger logger,
        string taskKey,
        int settledCount,
        int total,
        int batchTimeoutSeconds,
        Guid instanceId);

    /// <summary>
    /// Logs when a fan-out batch had to queue behind the process-wide item bulkhead — i.e. the
    /// configured ceiling, not the batch's own <c>maxDegreeOfParallelism</c>, is what is now
    /// limiting throughput. Emitted at most ONCE per batch: every queued item observing the same
    /// saturation would be noise, not signal.
    /// </summary>
    [LoggerMessage(
        EventId = 10154,
        Level = LogLevel.Warning,
        Message = "FanOut global item bulkhead saturated. TaskKey={TaskKey}, Active={ActiveItems}/{MaxConcurrentItems}")]
    public static partial void FanOutBulkheadSaturated(
        this ILogger logger,
        string taskKey,
        int activeItems,
        int maxConcurrentItems);

    #endregion

    #region Task Coordinator

    /// <summary>
    /// Logs when a hook's onExecute/onEntry/onExit task list carries the same task key more than
    /// once at the SAME order. <see cref="TaskCoordinator"/> now gives each occurrence a distinct
    /// journal identity (a positional <c>#index</c> suffix), so this no longer faults the instance —
    /// but two entries sharing both key and order is still almost certainly an authoring mistake
    /// (duplicated line, copy-paste) rather than an intentional design, so it is surfaced as a
    /// Warning for the author to fix, not rejected. <see cref="WorkflowValidationResult"/> only
    /// carries hard errors (see <c>ValidationErrors</c>/<c>AddError</c>) with no warning severity,
    /// so this is logged here at execution time instead of being folded into
    /// <c>WorkflowValidator</c> — do not downgrade this to a validation error.
    /// <c>TaskCoordinator.LogDuplicateTaskKeysIfAny</c> gates this off of
    /// <see cref="TaskExecutionOrigin"/>, NOT <see cref="TaskTrigger"/>: it never calls this for
    /// <see cref="TaskExecutionOrigin.Extension"/> (two extensions sharing one task Reference is a
    /// supported pattern — each carries its own <c>Mapping</c> and files its output under its own
    /// key, not the task's; this warning's remedy of "give the entries distinct orders" targets a
    /// journal-key collision that cannot happen there, since
    /// <c>ExtensionTaskPersistenceStrategy</c> never persists an <c>InstanceTask</c> row for
    /// Extension-origin executions at all). Custom functions execute through
    /// <c>TaskTrigger.Extension</c> too (<c>FunctionAppService.cs</c>) but with
    /// <see cref="TaskExecutionOrigin.Function"/> — a multi-task function
    /// (<c>FunctionAppService.GetSingleTaskVariableKey</c>) listing the same task twice at the same
    /// order without distinct <c>variableKey</c> values still shares one response slot (an authoring
    /// mistake the entries' own <c>variableKey</c> would resolve), so this warning MUST still fire
    /// for that shape. Gating on the trigger instead of the origin
    /// would silently swallow it.
    /// </summary>
    [LoggerMessage(
        EventId = 10155,
        Level = LogLevel.Warning,
        Message = "Duplicate task key at the same order in transition {TransitionKey}, hook {Hook}: task '{TaskKey}' shares one response slot across {OccurrenceCount} entries at order {Order}. This is usually an authoring mistake — give the entries distinct orders or distinct variableKey values if they are meant to run as separate steps. InstanceId={InstanceId}")]
    public static partial void DuplicateTaskKeyAtSameOrder(
        this ILogger logger,
        string transitionKey,
        string hook,
        string taskKey,
        int occurrenceCount,
        int order,
        Guid? instanceId);

    #endregion

    #region SubFlow

    /// <summary>
    /// Logs when SubFlow configuration is missing or invalid.
    /// </summary>
    [LoggerMessage(
        EventId = 10074,
        Level = LogLevel.Error,
        Message = "SubFlow configuration invalid for state {StateName} on instance {InstanceId}")]
    public static partial void SubFlowConfigInvalid(
        this ILogger logger,
        string stateName,
        Guid instanceId);

    /// <summary>
    /// Logs when a SubFlow completion event is received.
    /// </summary>
    [LoggerMessage(
        EventId = 40011,
        Level = LogLevel.Information,
        Message = "SubFlow completion event received for SubInstance {SubInstanceId}, Parent {ParentInstanceId} in {Domain}/{Flow}")]
    public static partial void SubFlowEventReceived(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string domain,
        string flow);

    /// <summary>
    /// Logs when an event is silently ignored because it belongs to a different domain.
    /// </summary>
    [LoggerMessage(
        EventId = 40012,
        Level = LogLevel.Debug,
        Message = "Event silently ignored: event domain {EventDomain} does not match current runtime domain {RuntimeDomain}. SubInstance {SubInstanceId}, Parent {ParentInstanceId}")]
    public static partial void SubFlowEventIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a correlation is not found for a completed SubFlow.
    /// </summary>
    [LoggerMessage(
        EventId = 40043,
        Level = LogLevel.Warning,
        Message = "Correlation not found for SubFlow instance {SubInstanceId}")]
    public static partial void SubFlowCorrelationNotFound(
        this ILogger logger,
        Guid subInstanceId);

    [LoggerMessage(
        EventId = 40031,
        Level = LogLevel.Debug,
        Message = "Duplicate {Outcome} SubItem terminal outcome for parent {ParentInstanceId}, child {SubInstanceId}")]
    public static partial void SubItemTerminalDuplicate(
        this ILogger logger,
        string outcome,
        Guid parentInstanceId,
        Guid subInstanceId);

    [LoggerMessage(
        EventId = 40053,
        Level = LogLevel.Warning,
        Message = "SubItem terminal outcome conflict for parent {ParentInstanceId}, child {SubInstanceId}: existing {ExistingOutcome}, incoming {IncomingOutcome}")]
    public static partial void SubItemTerminalConflict(
        this ILogger logger,
        Guid parentInstanceId,
        Guid subInstanceId,
        string existingOutcome,
        string incomingOutcome);

    [LoggerMessage(
        EventId = 40054,
        Level = LogLevel.Warning,
        Message = "Failed to revert terminal SubItem correlation for parent {ParentInstanceId}, child {SubInstanceId}")]
    public static partial void SubItemCorrelationRevertFailed(
        this ILogger logger,
        Exception exception,
        Guid parentInstanceId,
        Guid subInstanceId);

    [LoggerMessage(
        EventId = 40055,
        Level = LogLevel.Warning,
        Message = "Parent terminal lock {LockKey} could not be acquired for {Outcome} outcome")]
    public static partial void SubItemTerminalLockNotAcquired(
        this ILogger logger,
        string lockKey,
        string outcome);

    /// <summary>
    /// Logs when a duplicate terminal delivery is short-circuited before the distributed lock is
    /// taken, because the identical outcome is already persisted on the correlation.
    /// </summary>
    [LoggerMessage(
        EventId = 40056,
        Level = LogLevel.Debug,
        Message = "Duplicate {Outcome} SubItem terminal delivery skipped pre-lock for parent {ParentInstanceId}, child {SubInstanceId}")]
    public static partial void SubItemTerminalDuplicateSkippedPreLock(
        this ILogger logger,
        string outcome,
        Guid parentInstanceId,
        Guid subInstanceId);

    /// <summary>
    /// Logs when the pre-lock fast path is declined because settlement cannot be proven from the
    /// snapshot — a blocking SubFlow settles only after its second-phase parent resume succeeds.
    /// </summary>
    [LoggerMessage(
        EventId = 40059,
        Level = LogLevel.Debug,
        Message = "SubItem terminal settlement not provable for {SubItemType} (parent {ParentInstanceId}, child {SubInstanceId}); using locked path")]
    public static partial void SubItemTerminalSettlementNotProvable(
        this ILogger logger,
        string subItemType,
        Guid parentInstanceId,
        Guid subInstanceId);

    /// <summary>
    /// Logs when the lock-free terminal probe could not read the correlation snapshot. The caller
    /// falls back to the authoritative locked path, so this is not a failure of the delivery.
    /// </summary>
    [LoggerMessage(
        EventId = 40057,
        Level = LogLevel.Debug,
        Message = "SubItem terminal pre-lock probe failed for parent {ParentInstanceId}, child {SubInstanceId}; falling back to locked path")]
    public static partial void SubItemTerminalProbeFailed(
        this ILogger logger,
        Exception exception,
        Guid parentInstanceId,
        Guid subInstanceId);

    /// <summary>
    /// Logs when the best-effort durable settlement marker write failed after a terminal outcome
    /// ({Outcome}) was fully handled. The terminal work itself is committed — losing the marker
    /// only forfeits the lock-free duplicate fast path for this correlation.
    /// </summary>
    [LoggerMessage(
        EventId = 40060,
        Level = LogLevel.Warning,
        Message = "Could not persist {Outcome} settlement marker for sub-instance {SubInstanceId}; duplicates will take the locked path")]
    public static partial void SubItemSettlementMarkerWriteFailed(
        this ILogger logger,
        Exception exception,
        string outcome,
        Guid subInstanceId);

    /// <summary>
    /// Logs when a contended transition lock acquisition is retried after a jittered backoff.
    /// </summary>
    [LoggerMessage(
        EventId = 40058,
        Level = LogLevel.Debug,
        Message = "Transition lock {LockKey} busy (attempt {Attempt}/{MaxAttempts}); retrying in {DelayMs}ms")]
    public static partial void TransitionLockRetryScheduled(
        this ILogger logger,
        string lockKey,
        int attempt,
        int maxAttempts,
        int delayMs);

    /// <summary>
    /// Logs when a bounded transition lock wait is abandoned because the caller's
    /// <c>LockAcquireWait.KeepWaiting</c> check reported the work as no longer needed.
    /// </summary>
    [LoggerMessage(
        EventId = 40141,
        Level = LogLevel.Debug,
        Message = "Transition lock {LockKey} wait abandoned after attempt {Attempt}/{MaxAttempts}: the holder has settled the work")]
    public static partial void TransitionLockWaitAbandoned(
        this ILogger logger,
        string lockKey,
        int attempt,
        int maxAttempts);

    /// <summary>
    /// Logs when a correlation is marked as completed.
    /// </summary>
    [LoggerMessage(
        EventId = 40022,
        Level = LogLevel.Information,
        Message = "SubFlow correlation completed for SubInstance {SubInstanceId}, Parent {ParentInstanceId}")]
    public static partial void SubFlowCorrelationCompleted(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a SubFlow correlation is reverted due to pipeline failure.
    /// </summary>
    [LoggerMessage(
        EventId = 40023,
        Level = LogLevel.Warning,
        Message = "SubFlow correlation reverted for SubInstance {SubInstanceId}, Parent {ParentInstanceId}")]
    public static partial void SubFlowCorrelationReverted(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a correlation revert finds no matching completed correlation —
    /// the parent may be permanently stuck Busy and requires manual intervention.
    /// </summary>
    [LoggerMessage(
        EventId = 40119,
        Level = LogLevel.Error,
        Message = "SubFlow correlation revert found no completed correlation for SubInstance {SubInstanceId}, Parent {ParentInstanceId} — parent may be stuck Busy")]
    public static partial void SubFlowCorrelationRevertTargetMissing(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a SubFlow state change event is received.
    /// </summary>
    [LoggerMessage(
        EventId = 40027,
        Level = LogLevel.Information,
        Message = "SubFlow state change received for SubInstance {SubInstanceId}, Parent {ParentInstanceId}, NewState: {NewState}")]
    public static partial void SubFlowStateChangeReceived(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string newState);

    /// <summary>
    /// Logs when a SubFlow state change is successfully applied to parent.
    /// </summary>
    [LoggerMessage(
        EventId = 40028,
        Level = LogLevel.Information,
        Message = "SubFlow state change applied for SubInstance {SubInstanceId}, Parent {ParentInstanceId}, NewState: {NewState}")]
    public static partial void SubFlowStateChangeApplied(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string newState);

    /// <summary>
    /// Logs when the parent instance named by a SubFlow state change cannot be found.
    /// </summary>
    [LoggerMessage(
        EventId = 40129,
        Level = LogLevel.Warning,
        Message = "Parent instance {ParentInstanceId} not found for SubFlow state change from {SubInstanceId}")]
    public static partial void SubFlowStateChangeParentNotFound(
        this ILogger logger,
        Guid parentInstanceId,
        Guid subInstanceId);

    /// <summary>
    /// Logs when the parent carries no OPEN correlation for the sub-instance. Expected when the
    /// correlation closed between publish and delivery: the terminal path owns the parent's
    /// effective state from that point on.
    /// </summary>
    [LoggerMessage(
        EventId = 40130,
        Level = LogLevel.Warning,
        Message = "Correlation not found for SubInstance {SubInstanceId} in parent {ParentInstanceId}")]
    public static partial void SubFlowStateChangeCorrelationNotFound(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a SubFlow state change is rejected because the correlation already carries a
    /// newer state stamp. Both delivery paths (post-commit relay and Inbox backup) land here for
    /// the loser of a duplicate delivery; it is the ordering guard doing its job, not a fault.
    /// </summary>
    [LoggerMessage(
        EventId = 40131,
        Level = LogLevel.Warning,
        Message = "Rejecting out-of-order SubFlow state event for {SubInstanceId}. Event timestamp {EventTime} is older than correlation's last update {CorrelationTime}. Correlation state: '{CorrelationState}', Event state: '{EventState}'")]
    public static partial void SubFlowStateChangeOutOfOrder(
        this ILogger logger,
        Guid subInstanceId,
        DateTime eventTime,
        DateTime correlationTime,
        string? correlationState,
        string eventState);

    /// <summary>
    /// Logs when the per-sub-item lock guarding a SubFlow state change could not be acquired within
    /// the bounded wait. The caller throws so the Inbox redelivers.
    /// </summary>
    [LoggerMessage(
        EventId = 40132,
        Level = LogLevel.Warning,
        Message = "SubFlow state-change lock {LockKey} could not be acquired for SubInstance {SubInstanceId}")]
    public static partial void SubFlowStateChangeLockNotAcquired(
        this ILogger logger,
        string lockKey,
        Guid subInstanceId);

    /// <summary>
    /// Logs when a backup (Inbox) delivery of a SubFlow state change is dropped before the lock
    /// because the committed rows already reflect it — the post-commit relay applied the same
    /// notification, or a newer one. No lock, no transaction, no write.
    /// </summary>
    [LoggerMessage(
        EventId = 40137,
        Level = LogLevel.Debug,
        Message = "Backup SubFlow state event for {SubInstanceId} already applied to parent {ParentInstanceId} ({Reason}); skipped without taking the lock")]
    public static partial void SubFlowStateChangeBackupAlreadyApplied(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string reason);

    /// <summary>
    /// Logs when a SubFlow state change reporting the child's terminal <c>Completed</c> status is
    /// dropped before the lock: the terminal event (<c>sub:completed</c> / <c>sub:canceled</c>) owns
    /// that transition, writes the child's final state onto the correlation and re-derives the
    /// parent's projection itself.
    /// </summary>
    [LoggerMessage(
        EventId = 40139,
        Level = LogLevel.Debug,
        Message = "SubFlow state event for {SubInstanceId} reports terminal status {NewStatus} to parent {ParentInstanceId}; superseded by the terminal event, skipped without taking the lock")]
    public static partial void SubFlowStateChangeTerminalSuperseded(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string newStatus);

    /// <summary>
    /// Logs when a SubFlow state changed event is received by the hook.
    /// </summary>
    [LoggerMessage(
        EventId = 40029,
        Level = LogLevel.Information,
        Message = "SubFlow state changed event received for SubInstance {SubInstanceId}, Parent {ParentInstanceId}, NewState: {NewState}")]
    public static partial void SubFlowStateChangedEventReceived(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string newState);

    /// <summary>
    /// Logs when SubFlow state update fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40079,
        Level = LogLevel.Error,
        Message = "SubFlow state update failed for SubInstance {SubInstanceId}, Parent {ParentInstanceId}")]
    public static partial void SubFlowStateUpdateFailed(
        this ILogger logger,
        Exception exception,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when SubFlow state update fails with error details.
    /// </summary>
    [LoggerMessage(
        EventId = 40102,
        Level = LogLevel.Warning,
        Message = "SubFlow state update failed for SubInstance {SubInstanceId}, Parent {ParentInstanceId}. Error: [{ErrorCode}] {ErrorMessage}")]
    public static partial void SubFlowStateUpdateFailedWithError(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string errorCode,
        string errorMessage);

    /// <summary>
    /// Logs when parent workflow continuation starts after SubFlow completion.
    /// </summary>
    [LoggerMessage(
        EventId = 40013,
        Level = LogLevel.Information,
        Message = "Parent workflow continuation started for instance {ParentInstanceId} in state {CurrentState}")]
    public static partial void SubFlowParentContinuationStarted(
        this ILogger logger,
        Guid parentInstanceId,
        string currentState);

    /// <summary>
    /// Logs when SubFlow output mapping starts.
    /// </summary>
    [LoggerMessage(
        EventId = 40014,
        Level = LogLevel.Information,
        Message = "SubFlow output mapping started for parent instance {ParentInstanceId}")]
    public static partial void SubFlowOutputMappingStarted(
        this ILogger logger,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when SubFlow output mapping script execution fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40080,
        Level = LogLevel.Error,
        Message = "SubFlow output mapping failed for parent instance {ParentInstanceId}")]
    public static partial void SubFlowOutputMappingFailed(
        this ILogger logger,
        Exception exception,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when pipeline is resumed after SubFlow completion.
    /// </summary>
    [LoggerMessage(
        EventId = 40015,
        Level = LogLevel.Information,
        Message = "Resuming pipeline for parent instance {ParentInstanceId} after SubFlow completion")]
    public static partial void SubFlowPipelineResumed(
        this ILogger logger,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when SubFlow completion processing fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40073,
        Level = LogLevel.Error,
        Message = "SubFlow completion failed for SubInstance {SubInstanceId}, Parent {ParentInstanceId}")]
    public static partial void SubFlowCompletionFailed(
        this ILogger logger,
        Exception exception,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when persisting the child's resolved flow version on the correlation failed or updated no
    /// row; the child start itself succeeded and the authored version stays.
    /// </summary>
    [LoggerMessage(
        EventId = 40995,
        Level = LogLevel.Warning,
        Message = "SubFlow version pin to {ResolvedVersion} skipped for correlation {CorrelationId}, parent {ParentInstanceId}: {Reason}")]
    public static partial void SubFlowVersionPinFailed(
        this ILogger logger,
        Guid correlationId,
        Guid parentInstanceId,
        string resolvedVersion,
        string reason);

    /// <summary>
    /// Logs when the creation state a cross-domain SubFlow child reported on its start response could not
    /// be applied to the parent. The child start itself succeeded; the parent keeps projecting its own
    /// SubFlow state until the child next publishes.
    /// </summary>
    [LoggerMessage(
        EventId = 40999,
        Level = LogLevel.Warning,
        Message = "SubFlow {SubInstanceId} creation state from the start response not applied to parent {ParentInstanceId}: {Reason}")]
    public static partial void SubFlowCreationStateFromResponseFailed(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string reason);

    /// <summary>
    /// Logs when a SubFlow start operation completes successfully.
    /// </summary>
    [LoggerMessage(
        EventId = 40030,
        Level = LogLevel.Information,
        Message = "SubFlow {SubFlowKey} started successfully for parent instance {ParentInstanceId}")]
    public static partial void SubFlowStarted(
        this ILogger logger,
        string subFlowKey,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a SubFlow start operation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40135,
        Level = LogLevel.Error,
        Message = "SubFlow {SubFlowKey} start failed for parent instance {ParentInstanceId}: {ErrorCode} - {ErrorMessage}")]
    public static partial void SubFlowStartFailed(
        this ILogger logger,
        string subFlowKey,
        Guid parentInstanceId,
        string errorCode,
        string errorMessage);

    /// <summary>
    /// Logs the outcome of filtering carried headers (counts only, never values).
    /// </summary>
    [LoggerMessage(
        EventId = 40140,
        Level = LogLevel.Debug,
        Message = "SubFlow carried headers filtered: kept {Kept}, denied {Denied}, overflow {Overflow}")]
    public static partial void SubFlowCarriedHeadersFiltered(
        this ILogger logger,
        int kept,
        int denied,
        int overflow);

    /// <summary>
    /// Logs when instance is not found during subflow start.
    /// </summary>
    [LoggerMessage(
        EventId = 40081,
        Level = LogLevel.Error,
        Message = "Instance {InstanceId} not found while starting subflow for correlation {CorrelationId}")]
    public static partial void SubFlowInstanceNotFound(
        this ILogger logger,
        Guid instanceId,
        Guid correlationId);

    /// <summary>
    /// Logs when correlation is not found during subflow start.
    /// </summary>
    [LoggerMessage(
        EventId = 40082,
        Level = LogLevel.Error,
        Message = "Correlation {CorrelationId} not found for instance {InstanceId}")]
    public static partial void SubFlowCorrelationNotFoundForStart(
        this ILogger logger,
        Guid correlationId,
        Guid instanceId);

    /// <summary>
    /// Logs when target state is not found or has no SubFlow configuration.
    /// </summary>
    [LoggerMessage(
        EventId = 40083,
        Level = LogLevel.Error,
        Message = "Target state {TargetStateKey} not found or has no SubFlow configuration for instance {InstanceId}")]
    public static partial void SubFlowTargetStateNotFound(
        this ILogger logger,
        string targetStateKey,
        Guid instanceId);

    /// <summary>
    /// Logs when SubFlow forward fails with a client error (validation, not found, etc.).
    /// Client errors are returned to the user without faulting the instance.
    /// </summary>
    [LoggerMessage(
        EventId = 40084,
        Level = LogLevel.Warning,
        Message = "SubFlow forward failed with client error for instance {InstanceId}: {ErrorCode} - {ErrorMessage}")]
    public static partial void SubFlowForwardClientError(
        this ILogger logger,
        Guid instanceId,
        string errorCode,
        string errorMessage);

    /// <summary>
    /// Logs when SubFlow forward fails with a system error (dependency, transient, etc.).
    /// System errors cause the instance to be marked as faulted.
    /// </summary>
    [LoggerMessage(
        EventId = 40085,
        Level = LogLevel.Error,
        Message = "SubFlow forward failed with system error for instance {InstanceId}: {ErrorCode} - {ErrorMessage}")]
    public static partial void SubFlowForwardSystemError(
        this ILogger logger,
        Guid instanceId,
        string errorCode,
        string errorMessage);

    /// <summary>
    /// Logs when forwarding a transition to a subflow instance is started.
    /// </summary>
    [LoggerMessage(
        EventId = 40086,
        Level = LogLevel.Debug,
        Message = "Forwarding transition {TransitionKey} to subflow instance {SubflowInstanceId} for parent instance {ParentInstanceId}")]
    public static partial void SubFlowForwardStarted(
        this ILogger logger,
        string transitionKey,
        Guid subflowInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a transition was successfully forwarded to a subflow instance.
    /// </summary>
    [LoggerMessage(
        EventId = 40087,
        Level = LogLevel.Information,
        Message = "Successfully forwarded transition {TransitionKey} to subflow instance {SubflowInstanceId} for parent instance {ParentInstanceId}")]
    public static partial void SubFlowForwardSucceeded(
        this ILogger logger,
        string transitionKey,
        Guid subflowInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when forwarding a transition to a subflow instance failed.
    /// </summary>
    [LoggerMessage(
        EventId = 40088,
        Level = LogLevel.Warning,
        Message = "Forward to subflow instance {SubflowInstanceId} failed for parent instance {ParentInstanceId}, transition {TransitionKey}: {ErrorCode} - {ErrorMessage}")]
    public static partial void SubFlowForwardFailed(
        this ILogger logger,
        Guid subflowInstanceId,
        Guid parentInstanceId,
        string transitionKey,
        string errorCode,
        string errorMessage);

    /// <summary>
    /// Logs when the SubFlow proxy could not write the parent's EffectiveStatus (the async pre-stamp
    /// to Busy, or its compare-and-set revert). The forward is not affected; the parent's projection
    /// catches up at the child's next rest-point notification.
    /// </summary>
    [LoggerMessage(
        EventId = 40109,
        Level = LogLevel.Warning,
        Message = "Proxy of transition {TransitionKey} to subflow instance {SubflowInstanceId}: writing parent instance {ParentInstanceId} EffectiveStatus={EffectiveStatus} failed")]
    public static partial void SubFlowProxyEffectiveStatusWriteFailed(
        this ILogger logger,
        Exception exception,
        string transitionKey,
        Guid subflowInstanceId,
        Guid parentInstanceId,
        string effectiveStatus);

    /// <summary>
    /// Logs when a SubFlow fault propagation event is received (upward: child faulted, notifying parent).
    /// </summary>
    [LoggerMessage(
        EventId = 40110,
        Level = LogLevel.Information,
        Message = "SubFlow fault event received for SubInstance {SubInstanceId}, Parent {ParentInstanceId} in {Domain}/{Flow}")]
    public static partial void SubFlowFaultReceived(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string domain,
        string flow);

    /// <summary>
    /// Logs when a SubFlow fault event is ignored due to domain mismatch. Not written since
    /// vnext#1256: the Inbox forwards such an event to the cross-domain fault backup instead of
    /// dropping it. The id stays reserved for saved queries.
    /// </summary>
    [LoggerMessage(
        EventId = 40111,
        Level = LogLevel.Debug,
        Message = "SubFlow fault event ignored: event domain {EventDomain} does not match runtime domain {RuntimeDomain}. SubInstance {SubInstanceId}, Parent {ParentInstanceId}")]
    public static partial void SubFlowFaultIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a SubFlow fault is successfully propagated to the parent instance.
    /// </summary>
    [LoggerMessage(
        EventId = 40112,
        Level = LogLevel.Information,
        Message = "SubFlow fault propagated to parent: SubInstance {SubInstanceId} -> Parent {ParentInstanceId}")]
    public static partial void SubFlowFaultPropagatedToParent(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when SubFlow fault propagation processing fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40113,
        Level = LogLevel.Error,
        Message = "SubFlow fault propagation failed for SubInstance {SubInstanceId}, Parent {ParentInstanceId}")]
    public static partial void SubFlowFaultProcessingFailed(
        this ILogger logger,
        Exception exception,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a downward child SubFlow fault request is received (parent faulted, notifying child).
    /// </summary>
    [LoggerMessage(
        EventId = 40114,
        Level = LogLevel.Information,
        Message = "Child subflow fault request received for instance {InstanceId} in {Domain}/{Flow}")]
    public static partial void ChildSubflowFaultRequestReceived(
        this ILogger logger,
        Guid instanceId,
        string domain,
        string flow);

    /// <summary>
    /// Logs when a child subflow fault request is ignored due to domain mismatch.
    /// </summary>
    [LoggerMessage(
        EventId = 40115,
        Level = LogLevel.Debug,
        Message = "Child subflow fault request ignored: event domain {EventDomain} does not match runtime domain {RuntimeDomain}. Instance {InstanceId}, Flow {Flow}")]
    public static partial void ChildSubflowFaultIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when a child subflow is successfully faulted by downward propagation from parent.
    /// </summary>
    [LoggerMessage(
        EventId = 40116,
        Level = LogLevel.Information,
        Message = "Child subflow fault applied: Instance {InstanceId} faulted by parent {ParentInstanceId}")]
    public static partial void ChildSubflowFaultApplied(
        this ILogger logger,
        Guid instanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a post-commit relay delivers an event to its receiver as an immediate command
    /// (Outbox + PostCommitRelay mode). EventId kept from the terminal-only predecessor so existing
    /// dashboards and alerts keep resolving.
    /// </summary>
    [LoggerMessage(
        EventId = 40124,
        Level = LogLevel.Information,
        Message = "Post-commit relay delivered {EventName} (sub {SubInstanceId} -> parent {ParentInstanceId})")]
    public static partial void PostCommitEventRelayed(
        this ILogger logger,
        string eventName,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a post-commit relay attempt throws. The originating commit already stands. On a
    /// <c>local</c> route the durable Inbox backup delivers the same command shortly after; on a
    /// <c>remote</c> route nothing does (a child domain's Inbox drops an event whose parent it does
    /// not host), and a terminal event additionally logs <see cref="PostCommitTerminalRelayLost"/>.
    /// </summary>
    [LoggerMessage(
        EventId = 40125,
        Level = LogLevel.Warning,
        Message = "Post-commit relay failed for {EventName} (sub {SubInstanceId} -> parent {ParentInstanceId}, route {Route}); the Inbox backup delivers on a local route, and for a sub fault on a remote one")]
    public static partial void PostCommitEventRelayFailed(
        this ILogger logger,
        Exception exception,
        string eventName,
        Guid subInstanceId,
        Guid parentInstanceId,
        string route);

    /// <summary>
    /// Logs when a post-commit relay's gateway call returns a failed <c>Result</c> (not an
    /// exception). Same backup rule as <see cref="PostCommitEventRelayFailed"/>.
    /// </summary>
    [LoggerMessage(
        EventId = 40126,
        Level = LogLevel.Warning,
        Message = "Post-commit relay rejected for {EventName} (sub {SubInstanceId} -> parent {ParentInstanceId}, route {Route}): {Error}; the Inbox backup delivers on a local route, and for a sub fault on a remote one")]
    public static partial void PostCommitEventRelayRejected(
        this ILogger logger,
        string eventName,
        Guid subInstanceId,
        Guid parentInstanceId,
        string route,
        string error);

    /// <summary>
    /// Logs when a post-commit relay's CROSS-DOMAIN leg exceeded the relay's own bound. The hop is
    /// released rather than held on a slow remote. Same backup rule as
    /// <see cref="PostCommitEventRelayFailed"/>.
    /// </summary>
    [LoggerMessage(
        EventId = 40133,
        Level = LogLevel.Warning,
        Message = "Post-commit relay timed out for {EventName} (sub {SubInstanceId} -> parent {ParentInstanceId}); the Inbox backup delivers on a local route, and for a sub fault on a remote one")]
    public static partial void PostCommitEventRelayTimedOut(
        this ILogger logger,
        string eventName,
        Guid subInstanceId,
        Guid parentInstanceId);

    /// <summary>
    /// Logs when a sub item's TERMINAL event could not be relayed to a parent in another domain and
    /// no durable path delivers it: the child domain's Inbox drops a completed or canceled event whose
    /// parent it does not host, so the parent stays Busy until the command is re-driven by hand from
    /// the child domain's outbox row (vnext#1256). A FAULT is not reported here while its
    /// cross-domain backup is on (<c>WorkflowExecution:CrossDomainFaultBackupEnabled</c>): its Inbox
    /// delivers it again. Error, because this is the alert signal for a stuck cross-domain parent;
    /// the preceding 40125/40126/40133 line carries the cause.
    /// </summary>
    [LoggerMessage(
        EventId = 40142,
        Level = LogLevel.Error,
        Message = "Terminal {EventName} not delivered to parent {ParentInstanceId} in domain {ParentDomain} (sub {SubInstanceId}, outcome {Outcome}); no backup delivers it across domains, re-drive it from the child domain's outbox")]
    public static partial void PostCommitTerminalRelayLost(
        this ILogger logger,
        string eventName,
        Guid parentInstanceId,
        string parentDomain,
        Guid subInstanceId,
        string outcome);

    /// <summary>
    /// Logs when one backup delivery of a cross-domain sub fault did not reach the parent's domain,
    /// or could not be verified against the sub item. The Inbox delivers the event again; after its
    /// retry budget the event is dead-lettered, and that row is what an operator alerts on
    /// (vnext#1256). <c>Cause</c> is the gateway's error code, an exception type, or
    /// <c>sub_item_not_found</c> / <c>sub_item_names_another_parent</c>.
    /// </summary>
    [LoggerMessage(
        EventId = 40143,
        Level = LogLevel.Warning,
        Message = "Cross-domain fault backup attempt failed (sub {SubInstanceId} -> parent {ParentInstanceId} in domain {ParentDomain}): {Cause}; the Inbox will deliver the event again")]
    public static partial void CrossDomainFaultBackupAttemptFailed(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string parentDomain,
        string cause);

    /// <summary>
    /// Logs when a backup delivery of a cross-domain sub fault is NOT relayed because the sub item
    /// has left that fault — a retry revived it, or it has faulted again and raised a newer event.
    /// Relaying it would fault a parent whose child is alive.
    /// </summary>
    [LoggerMessage(
        EventId = 40144,
        Level = LogLevel.Warning,
        Message = "Cross-domain fault backup skipped a stale fault (sub {SubInstanceId} -> parent {ParentInstanceId} in domain {ParentDomain}): the sub item no longer rests in the fault of {FaultedAt} (status {Status})")]
    public static partial void CrossDomainFaultBackupStale(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string parentDomain,
        DateTime faultedAt,
        string status);

    /// <summary>
    /// Logs when a backup delivery of a cross-domain sub fault is acknowledged without relaying
    /// because the backup is switched off (<c>WorkflowExecution:CrossDomainFaultBackupEnabled</c>).
    /// </summary>
    [LoggerMessage(
        EventId = 40145,
        Level = LogLevel.Warning,
        Message = "Cross-domain fault backup is disabled: the fault of sub {SubInstanceId} was not delivered again to parent {ParentInstanceId} in domain {ParentDomain}")]
    public static partial void CrossDomainFaultBackupDisabled(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string parentDomain);

    /// <summary>
    /// Logs when the parent's domain acknowledged a backup delivery of a cross-domain sub fault. It
    /// either settled the fault now or had already (the post-commit relay arrived first, the usual
    /// case); this side cannot tell the two apart, hence Debug.
    /// </summary>
    [LoggerMessage(
        EventId = 40146,
        Level = LogLevel.Debug,
        Message = "Cross-domain fault backup acknowledged by domain {ParentDomain} (sub {SubInstanceId} -> parent {ParentInstanceId})")]
    public static partial void CrossDomainFaultBackupAcknowledged(
        this ILogger logger,
        Guid subInstanceId,
        Guid parentInstanceId,
        string parentDomain);

    /// <summary>
    /// Logs an Inbox forward that got a non-transient error status on a route that is never dropped
    /// (the cross-domain fault backup). The endpoint behind that route answers 2xx for every outcome
    /// that ends a delivery, so such a status is an Orchestration that does not serve the route yet,
    /// or a rejected body; the event is delivered again and dead-lettered after the retry budget.
    /// </summary>
    [LoggerMessage(
        EventId = 40147,
        Level = LogLevel.Warning,
        Message = "Inbox forward {Method} {Route} for instance {InstanceId} answered {StatusCode}; this route is never dropped, will re-deliver")]
    public static partial void InboxForwardRedeliveredOnErrorStatus(
        this ILogger logger,
        string method,
        string route,
        Guid instanceId,
        int statusCode);

    /// <summary>
    /// Logs when the nested in-process relay chain hit its depth cap. Delivery is not lost — the
    /// remaining hops fall back to the outbox — but the fast path stops here.
    /// </summary>
    [LoggerMessage(
        EventId = 40134,
        Level = LogLevel.Warning,
        Message = "Post-commit relay depth cap reached at {Depth} for {EventName}; remaining hops fall back to the outbox")]
    public static partial void PostCommitEventRelayDepthExceeded(
        this ILogger logger,
        string eventName,
        int depth);

    /// <summary>
    /// Logs when a registered relay declined one event (<c>PostCommitRelayTarget.SkipReason</c>). The
    /// event still travels the outbox; only the immediate command is not sent.
    /// </summary>
    [LoggerMessage(
        EventId = 40138,
        Level = LogLevel.Debug,
        Message = "Post-commit relay skipped for {EventName} (sub {SubInstanceId} -> parent {ParentInstanceId}): {Reason}")]
    public static partial void PostCommitEventRelaySkipped(
        this ILogger logger,
        string eventName,
        Guid subInstanceId,
        Guid parentInstanceId,
        string reason);

    /// <summary>
    /// Logs when a terminal-revert re-publishes the subflow terminal event as a durable-delivery
    /// rearm, inside the same UoW as the revert. Closes the window where the lock-free duplicate
    /// ACK consumed the original durable delivery before a phase-2 resume failure reopened the
    /// correlation.
    /// </summary>
    [LoggerMessage(
        EventId = 40127,
        Level = LogLevel.Warning,
        Message = "Subflow terminal settlement reverted; durable delivery re-armed (attempt {Attempt}) for sub {SubInstanceId} -> parent {ParentInstanceId}")]
    public static partial void SubflowTerminalRearmed(
        this ILogger logger,
        Guid parentInstanceId,
        Guid subInstanceId,
        int attempt);

    /// <summary>
    /// Logs when a terminal-revert's rearm budget is exhausted — the correlation was reverted but
    /// no fresh durable delivery was published, so manual intervention may be required.
    /// </summary>
    [LoggerMessage(
        EventId = 40128,
        Level = LogLevel.Error,
        Message = "Subflow terminal re-arm budget exhausted ({Attempt}) for sub {SubInstanceId} -> parent {ParentInstanceId}; manual intervention required")]
    public static partial void SubflowTerminalRearmExhausted(
        this ILogger logger,
        Guid parentInstanceId,
        Guid subInstanceId,
        int attempt);

    #endregion

    #region Instance Management

    /// <summary>
    /// Logs the successful start of a workflow instance. Emitted while the start HTTP request is
    /// still live so the log-record enrichers attach the request id — this record is the join
    /// between the client's request (X-Request-Id) and the newly generated instance id.
    /// </summary>
    [LoggerMessage(
        EventId = 20008,
        Level = LogLevel.Information,
        Message = "Instance {InstanceId} (key: {InstanceKey}) started for {Domain}/{Flow} v{FlowVersion}")]
    public static partial void InstanceStarted(
        this ILogger logger,
        Guid instanceId,
        string? instanceKey,
        string domain,
        string flow,
        string? flowVersion);

    /// <summary>
    /// Logs when an instance is not found.
    /// </summary>
    [LoggerMessage(
        EventId = 20040,
        Level = LogLevel.Warning,
        Message = "Instance {InstanceId} not found for workflow {WorkflowKey}")]
    public static partial void InstanceNotFound(
        this ILogger logger,
        Guid instanceId,
        string workflowKey);

    /// <summary>
    /// Logs when failed to acquire distributed lock for instance.
    /// </summary>
    [LoggerMessage(
        EventId = 40044,
        Level = LogLevel.Warning,
        Message = "Failed to acquire lock for instance {InstanceId}")]
    public static partial void InstanceLockFailed(
        this ILogger logger,
        string instanceId);

    /// <summary>
    /// Logs when an async transition request is rejected because the instance is Busy
    /// (a transition is already queued or executing).
    /// </summary>
    [LoggerMessage(
        EventId = 40120,
        Level = LogLevel.Warning,
        Message = "Async transition {TransitionKey} rejected for instance {InstanceId}: instance is busy")]
    public static partial void AsyncTransitionRejectedInstanceBusy(
        this ILogger logger,
        string transitionKey,
        Guid instanceId);

    /// <summary>
    /// Logs a transient instance-lock conflict inside a transition job; the handler retries with backoff.
    /// </summary>
    [LoggerMessage(
        EventId = 40121,
        Level = LogLevel.Warning,
        Message = "Transition job {JobName} hit instance lock conflict for instance {InstanceId} (attempt {Attempt}/{MaxAttempts}); retrying in {DelayMs}ms")]
    public static partial void TransitionJobLockConflictRetry(
        this ILogger logger,
        string jobName,
        Guid instanceId,
        int attempt,
        int maxAttempts,
        int delayMs);

    /// <summary>
    /// Logs when a transition job exhausted all lock-conflict retries; the instance is routed to recovery (Faulted).
    /// </summary>
    [LoggerMessage(
        EventId = 40122,
        Level = LogLevel.Error,
        Message = "Transition job {JobName} exhausted {MaxAttempts} lock-conflict retries for instance {InstanceId} on transition {TransitionKey}; faulting instance")]
    public static partial void TransitionJobLockConflictRetriesExhausted(
        this ILogger logger,
        string jobName,
        int maxAttempts,
        Guid instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when a lock acquisition is satisfied reentrantly because the current execution
    /// chain already holds the same key (e.g. sync subflow completion inside the parent's
    /// post-commit phase).
    /// </summary>
    [LoggerMessage(
        EventId = 40123,
        Level = LogLevel.Debug,
        Message = "Transition lock {LockKey} already held by the current execution chain; acquired reentrantly")]
    public static partial void TransitionLockReentrantAcquired(
        this ILogger logger,
        string lockKey);

    /// <summary>
    /// Logs when the chain lock lease could not be extended between chained transitions;
    /// the chain stops instead of continuing without a held lease.
    /// </summary>
    [LoggerMessage(
        EventId = 40052,
        Level = LogLevel.Warning,
        Message = "Failed to extend chain lock lease for instance {InstanceId} before chained transition {TransitionKey}; stopping chain")]
    public static partial void TransitionLockExtendFailed(
        this ILogger logger,
        string instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when start transition validation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40045,
        Level = LogLevel.Warning,
        Message = "Start transition validation failed for instance {InstanceId}: {ErrorCode}")]
    public static partial void StartTransitionValidationFailed(
        this ILogger logger,
        Guid instanceId,
        string errorCode);

    /// <summary>
    /// Logs when a transition request fails pre-dispatch validation (schema or policy).
    /// Emitted by the AppService guard so both sync=true and sync=false callers see
    /// the same 400 Bad Request behaviour for invalid payloads.
    /// </summary>
    [LoggerMessage(
        EventId = 40051,
        Level = LogLevel.Warning,
        Message = "Transition validation failed for instance {InstanceId} on transition {TransitionKey}: {ErrorCode}")]
    public static partial void TransitionValidationFailed(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string errorCode);

    /// <summary>
    /// Logs when workflow timeout is scheduled.
    /// </summary>
    [LoggerMessage(
        EventId = 40016,
        Level = LogLevel.Information,
        Message = "Scheduled workflow timeout for instance {InstanceId} with duration {Duration}, executing at {TimeoutAt}")]
    public static partial void WorkflowTimeoutScheduled(
        this ILogger logger,
        Guid instanceId,
        string duration,
        DateTime timeoutAt);

    /// <summary>
    /// Logs when workflow timeout scheduling fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40074,
        Level = LogLevel.Error,
        Message = "Failed to schedule workflow timeout for instance {InstanceId}")]
    public static partial void WorkflowTimeoutSchedulingFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    /// <summary>
    /// Logs when timeout mapping script fails and static timer duration is used as fallback.
    /// </summary>
    [LoggerMessage(
        EventId = 40106,
        Level = LogLevel.Warning,
        Message = "Timeout mapping failed for instance {InstanceId}, falling back to static duration {Duration}. Error: {ErrorMessage}")]
    public static partial void TimeoutMappingFallback(
        this ILogger logger,
        Guid instanceId,
        string duration,
        string errorMessage);

    /// <summary>
    /// Logs when timeout mapping script executes successfully.
    /// </summary>
    [LoggerMessage(
        EventId = 40107,
        Level = LogLevel.Information,
        Message = "Timeout mapping resolved for instance {InstanceId}, schedule type: {ScheduleType}")]
    public static partial void TimeoutMappingResolved(
        this ILogger logger,
        Guid instanceId,
        string scheduleType);

    /// <summary>
    /// Logs when an instance carries a SubFlow timeout override stamp that cannot be read, so the
    /// effective timeout falls back to the workflow's own definition. Warning rather than Error:
    /// the fallback is a safe answer and neither the start nor the state read may fail on it.
    /// </summary>
    [LoggerMessage(
        EventId = 40108,
        Level = LogLevel.Warning,
        Message = "Malformed subflow timeout override on instance {InstanceId} (flow {Flow}); falling back to the workflow's own timeout")]
    public static partial void TimeoutOverrideMalformed(
        this ILogger logger,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when workflow definition is not found.
    /// </summary>
    [LoggerMessage(
        EventId = 40046,
        Level = LogLevel.Warning,
        Message = "Workflow {WorkflowKey} not found: {ErrorCode}")]
    public static partial void WorkflowNotFoundWarning(
        this ILogger logger,
        string workflowKey,
        string errorCode);

    /// <summary>
    /// Logs when timeout configuration is missing for workflow.
    /// </summary>
    [LoggerMessage(
        EventId = 40047,
        Level = LogLevel.Warning,
        Message = "Timeout configuration missing for workflow {WorkflowKey}")]
    public static partial void TimeoutConfigMissing(
        this ILogger logger,
        string workflowKey);

    #endregion

    #region Instance Cancellation

    /// <summary>
    /// Logs when an InstanceCanceledEvent is received.
    /// </summary>
    [LoggerMessage(
        EventId = 40018,
        Level = LogLevel.Information,
        Message = "InstanceCanceledEvent received for instance {InstanceId} in {Flow}")]
    public static partial void InstanceCanceledEventReceived(
        this ILogger logger,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when an InstanceCanceledEvent is silently ignored because it belongs to a different domain.
    /// </summary>
    [LoggerMessage(
        EventId = 40105,
        Level = LogLevel.Debug,
        Message = "InstanceCanceledEvent silently ignored: event domain {EventDomain} does not match current runtime domain {RuntimeDomain}. Instance {InstanceId}, Flow {Flow}")]
    public static partial void InstanceCanceledEventIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when instance jobs are processed during cancellation.
    /// </summary>
    [LoggerMessage(
        EventId = 40019,
        Level = LogLevel.Information,
        Message = "Processed {JobCount} instance cancellation jobs for instance {InstanceId}")]
    public static partial void InstanceCanceledJobsProcessed(
        this ILogger logger,
        Guid instanceId,
        int jobCount);

    /// <summary>
    /// Logs when instance cancellation processing fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40077,
        Level = LogLevel.Error,
        Message = "Instance cancellation processing failed for instance {InstanceId}")]
    public static partial void InstanceCanceledProcessingFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    /// <summary>
    /// Logs when a single job deletion fails during instance cancellation.
    /// </summary>
    [LoggerMessage(
        EventId = 40103,
        Level = LogLevel.Error,
        Message = "Failed to delete job {JobId} during cancellation for instance {InstanceId}")]
    public static partial void InstanceJobDeletionFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        Guid instanceId);

    /// <summary>
    /// Logs when cleanup leaves a running background job to its dispatcher.
    /// </summary>
    [LoggerMessage(
        EventId = 40104,
        Level = LogLevel.Information,
        Message = "Background job {JobId} is already running for instance {InstanceId}; cleanup left it to the dispatcher")]
    public static partial void InstanceJobCleanupSkippedRunning(
        this ILogger logger,
        Guid jobId,
        Guid instanceId);

    #endregion

    #region Instance Completion Cleanup

    /// <summary>
    /// Logs when an InstanceCompletedCleanupEvent is received.
    /// </summary>
    [LoggerMessage(
        EventId = 40090,
        Level = LogLevel.Information,
        Message = "InstanceCompletedCleanupEvent received for instance {InstanceId} in {Flow}")]
    public static partial void InstanceCompletedCleanupEventReceived(
        this ILogger logger,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when an InstanceCompletedCleanupEvent is silently ignored because it belongs to a different domain.
    /// </summary>
    [LoggerMessage(
        EventId = 40091,
        Level = LogLevel.Debug,
        Message = "InstanceCompletedCleanupEvent silently ignored: event domain {EventDomain} does not match current runtime domain {RuntimeDomain}. Instance {InstanceId}, Flow {Flow}")]
    public static partial void InstanceCompletedCleanupEventIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when instance completion cleanup processing succeeds.
    /// </summary>
    [LoggerMessage(
        EventId = 40092,
        Level = LogLevel.Information,
        Message = "Instance completion cleanup succeeded for instance {InstanceId}")]
    public static partial void InstanceCompletedCleanupSucceeded(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when instance completion cleanup processing fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40093,
        Level = LogLevel.Error,
        Message = "Instance completion cleanup processing failed for instance {InstanceId}")]
    public static partial void InstanceCompletedCleanupProcessingFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    /// <summary>
    /// Logs when processing cleanup for completed instance (event hook).
    /// </summary>
    [LoggerMessage(
        EventId = 40098,
        Level = LogLevel.Information,
        Message = "Processing cleanup for completed instance {InstanceId}, flow: {Flow}")]
    public static partial void InstanceCompletedCleanupHookProcessing(
        this ILogger logger,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when completed instance cleanup hook fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40099,
        Level = LogLevel.Error,
        Message = "Failed to process cleanup for completed instance {InstanceId}")]
    public static partial void InstanceCompletedCleanupHookFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    #endregion

    #region Instance Fault Cleanup

    /// <summary>
    /// Logs when an InstanceFaultedCleanupEvent is received.
    /// </summary>
    [LoggerMessage(
        EventId = 40094,
        Level = LogLevel.Information,
        Message = "InstanceFaultedCleanupEvent received for instance {InstanceId} in {Flow}")]
    public static partial void InstanceFaultedCleanupEventReceived(
        this ILogger logger,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when an InstanceFaultedCleanupEvent is silently ignored because it belongs to a different domain.
    /// </summary>
    [LoggerMessage(
        EventId = 40095,
        Level = LogLevel.Debug,
        Message = "InstanceFaultedCleanupEvent silently ignored: event domain {EventDomain} does not match current runtime domain {RuntimeDomain}. Instance {InstanceId}, Flow {Flow}")]
    public static partial void InstanceFaultedCleanupEventIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when instance fault cleanup processing succeeds.
    /// </summary>
    [LoggerMessage(
        EventId = 40096,
        Level = LogLevel.Information,
        Message = "Instance fault cleanup succeeded for instance {InstanceId}")]
    public static partial void InstanceFaultedCleanupSucceeded(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when instance fault cleanup processing fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40097,
        Level = LogLevel.Error,
        Message = "Instance fault cleanup processing failed for instance {InstanceId}")]
    public static partial void InstanceFaultedCleanupProcessingFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    /// <summary>
    /// Logs when processing cleanup for faulted instance (event hook).
    /// </summary>
    [LoggerMessage(
        EventId = 40100,
        Level = LogLevel.Information,
        Message = "Processing cleanup for faulted instance {InstanceId}, flow: {Flow}")]
    public static partial void InstanceFaultedCleanupHookProcessing(
        this ILogger logger,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when faulted instance cleanup hook fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40101,
        Level = LogLevel.Error,
        Message = "Failed to process cleanup for faulted instance {InstanceId}")]
    public static partial void InstanceFaultedCleanupHookFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    #endregion

    #region Child Subflow Cancellation

    /// <summary>
    /// Logs when a ChildSubflowCancelRequestedEvent is received.
    /// </summary>
    [LoggerMessage(
        EventId = 40020,
        Level = LogLevel.Information,
        Message = "ChildSubflowCancelRequestedEvent received for instance {InstanceId} in {Domain}/{Flow}")]
    public static partial void ChildSubflowCancelRequestReceived(
        this ILogger logger,
        Guid instanceId,
        string domain,
        string flow);

    /// <summary>
    /// Logs when a ChildSubflowCancelRequestedEvent is silently ignored because it belongs to a different domain.
    /// </summary>
    [LoggerMessage(
        EventId = 40136,
        Level = LogLevel.Debug,
        Message = "ChildSubflowCancelRequestedEvent silently ignored: event domain {EventDomain} does not match current runtime domain {RuntimeDomain}. Instance {InstanceId}, Flow {Flow}")]
    public static partial void ChildSubflowCancelEventIgnoredDomainMismatch(
        this ILogger logger,
        string eventDomain,
        string runtimeDomain,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs when child subflow cancellation succeeds.
    /// </summary>
    [LoggerMessage(
        EventId = 40021,
        Level = LogLevel.Information,
        Message = "Child subflow cancellation succeeded for instance {InstanceId}")]
    public static partial void ChildSubflowCancelSucceeded(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when child subflow cancellation fails with a warning.
    /// </summary>
    [LoggerMessage(
        EventId = 40050,
        Level = LogLevel.Warning,
        Message = "Child subflow cancellation failed for instance {InstanceId}, transition was not successful")]
    public static partial void ChildSubflowCancelFailed(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when child subflow cancellation encounters an error.
    /// </summary>
    [LoggerMessage(
        EventId = 40078,
        Level = LogLevel.Error,
        Message = "Child subflow cancellation error for instance {InstanceId}")]
    public static partial void ChildSubflowCancelError(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    #endregion

    #region Background Jobs

    /// <summary>
    /// Logs when a background job completes successfully.
    /// </summary>
    [LoggerMessage(
        EventId = 40017,
        Level = LogLevel.Information,
        Message = "Job {JobName} completed: {TransitionKey} for instance {InstanceId}")]
    public static partial void JobCompleted(
        this ILogger logger,
        string jobName,
        string transitionKey,
        Guid instanceId);

    /// <summary>
    /// Logs when a background job fails with an exception.
    /// </summary>
    [LoggerMessage(
        EventId = 40075,
        Level = LogLevel.Error,
        Message = "Job {JobName} failed for instance {InstanceId}")]
    public static partial void JobFailed(
        this ILogger logger,
        Exception exception,
        string jobName,
        Guid instanceId);

    /// <summary>
    /// Logs when a background job fails with an error message (used for Result pattern failures).
    /// </summary>
    [LoggerMessage(
        EventId = 40075,
        Level = LogLevel.Error,
        Message = "Job {JobName} failed for instance {InstanceId}: {ErrorMessage}")]
    public static partial void JobFailed(
        this ILogger logger,
        string jobName,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs when a job is cancelled.
    /// </summary>
    [LoggerMessage(
        EventId = 40048,
        Level = LogLevel.Warning,
        Message = "Job {JobName} cancelled: {TransitionKey} for instance {InstanceId}")]
    public static partial void JobCancelled(
        this ILogger logger,
        string jobName,
        string transitionKey,
        Guid instanceId);

    /// <summary>
    /// Logs when a job's execution budget is exceeded (timeout.layer=job).
    /// </summary>
    [LoggerMessage(
        EventId = 40117,
        Level = LogLevel.Error,
        Message = "Job {JobName} timed out after {TimeoutSeconds}s: {TransitionKey} for instance {InstanceId} [timeout.layer=job]")]
    public static partial void JobTimedOut(
        this ILogger logger,
        string jobName,
        int timeoutSeconds,
        string transitionKey,
        Guid instanceId);

    /// <summary>
    /// Logs when a job handler is cancelled by Dapr or an external signal (not host shutdown).
    /// </summary>
    [LoggerMessage(
        EventId = 40118,
        Level = LogLevel.Error,
        Message = "Job {JobName} cancelled by Dapr/external signal: {TransitionKey} for instance {InstanceId} [timeout.layer=dapr-cancel]")]
    public static partial void JobCancelledByExternal(
        this ILogger logger,
        string jobName,
        string transitionKey,
        Guid instanceId);

    #endregion

    #region Runtime

    /// <summary>
    /// Logs when workflow instance deserialization fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40076,
        Level = LogLevel.Error,
        Message = "Failed to deserialize workflow instance data for schema {Schema}, instance {InstanceKey}, version {Version}")]
    public static partial void InstanceDeserializationFailed(
        this ILogger logger,
        Exception exception,
        string schema,
        string? instanceKey,
        string version);

    #endregion

    #region Query Operations

    /// <summary>
    /// Logs when SubFlow transitions query fails.
    /// </summary>
    [LoggerMessage(
        EventId = 40049,
        Level = LogLevel.Warning,
        Message = "Failed to get transitions from SubFlow {SubFlowDomain}/{SubFlowName} for instance {InstanceId}")]
    public static partial void SubFlowTransitionsQueryFailed(
        this ILogger logger,
        Exception exception,
        string subFlowDomain,
        string subFlowName,
        Guid instanceId);

    #endregion

    #region Post-Commit Execution

    /// <summary>
    /// Logs when post-commit executor starts processing jobs.
    /// </summary>
    [LoggerMessage(
        EventId = 10090,
        Level = LogLevel.Debug,
        Message = "Post-commit executor starting for instance {InstanceId}, processing {JobCount} job(s)")]
    public static partial void PostCommitExecutorStarting(
        this ILogger logger,
        Guid instanceId,
        int jobCount);

    /// <summary>
    /// Logs when a post-commit job completes successfully.
    /// </summary>
    [LoggerMessage(
        EventId = 10091,
        Level = LogLevel.Debug,
        Message = "Post-commit job {JobType} completed for instance {InstanceId}")]
    public static partial void PostCommitJobCompleted(
        this ILogger logger,
        Guid instanceId,
        string jobType);

    /// <summary>
    /// Logs when a post-commit job fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10092,
        Level = LogLevel.Error,
        Message = "Post-commit job {JobType} failed for instance {InstanceId}: {ErrorMessage}")]
    public static partial void PostCommitJobFailed(
        this ILogger logger,
        Guid instanceId,
        string jobType,
        string errorMessage);

    /// <summary>
    /// Logs when post-commit executor completes all jobs.
    /// </summary>
    [LoggerMessage(
        EventId = 10093,
        Level = LogLevel.Debug,
        Message = "Post-commit executor completed for instance {InstanceId}, processed {JobCount} job(s)")]
    public static partial void PostCommitExecutorCompleted(
        this ILogger logger,
        Guid instanceId,
        int jobCount);

    #endregion

    #region Resource Lock

    /// <summary>
    /// Logs when a distributed resource lock is successfully acquired.
    /// </summary>
    [LoggerMessage(
        EventId = 10100,
        Level = LogLevel.Information,
        Message = "Resource lock acquired: Key={ResourceKey}, Owner={Owner}, TTL={TtlSeconds}s")]
    public static partial void ResourceLockAcquired(
        this ILogger logger,
        string resourceKey,
        string owner,
        int ttlSeconds);

    /// <summary>
    /// Logs when a resource lock acquisition fails because the resource is already locked.
    /// </summary>
    [LoggerMessage(
        EventId = 10101,
        Level = LogLevel.Warning,
        Message = "Resource lock conflict: Key={ResourceKey}, Owner={Owner}. Resource is already locked")]
    public static partial void ResourceLockAcquireConflict(
        this ILogger logger,
        string resourceKey,
        string owner);

    /// <summary>
    /// Logs when a distributed resource lock is successfully released.
    /// </summary>
    [LoggerMessage(
        EventId = 10103,
        Level = LogLevel.Information,
        Message = "Resource lock released: Key={ResourceKey}, Owner={Owner}")]
    public static partial void ResourceLockReleased(
        this ILogger logger,
        string resourceKey,
        string owner);

    /// <summary>
    /// Logs when a resource lock release is a no-op because the lock no longer exists
    /// (TTL already expired or it was never acquired). Treated as an idempotent success.
    /// </summary>
    [LoggerMessage(
        EventId = 10102,
        Level = LogLevel.Debug,
        Message = "Resource lock release no-op (lock does not exist): Key={ResourceKey}, Owner={Owner}")]
    public static partial void ResourceLockReleaseNoop(
        this ILogger logger,
        string resourceKey,
        string owner);

    /// <summary>
    /// Logs when a resource lock release hits a genuine anomaly (lock held by another owner
    /// or an infrastructure error). Best-effort cleanup: surfaced for metrics, does not fault the caller.
    /// </summary>
    [LoggerMessage(
        EventId = 10104,
        Level = LogLevel.Warning,
        Message = "Resource lock release failed: Key={ResourceKey}, Owner={Owner}, Status={Status}")]
    public static partial void ResourceLockReleaseFailed(
        this ILogger logger,
        string resourceKey,
        string owner,
        string status);

    /// <summary>
    /// Logs when the automatic terminal-cleanup release of a tracked resource lock throws.
    /// Best-effort: the failure is swallowed (TTL is the safety net) and only surfaced for metrics.
    /// </summary>
    [LoggerMessage(
        EventId = 10105,
        Level = LogLevel.Warning,
        Message = "Resource lock auto-release errored: Key={ResourceKey}, InstanceId={InstanceId}")]
    public static partial void ResourceLockAutoReleaseError(
        this ILogger logger,
        Exception exception,
        string resourceKey,
        Guid instanceId);

    /// <summary>
    /// Logs when a transition is refused by a non-faulting step failure (onConflict: Reject). The
    /// instance keeps its state and its Busy reservation is handed back, so the same call can be retried.
    /// </summary>
    [LoggerMessage(
        EventId = 10263,
        Level = LogLevel.Information,
        Message = "Transition {TransitionKey} on instance {InstanceId} was rejected without faulting: {ErrorCode}")]
    public static partial void TransitionRejectedWithoutFaulting(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string? errorCode);

    /// <summary>
    /// Logs when a pipeline-step failure is rerouted by the workflow's errorBoundary instead of faulting
    /// the instance.
    /// </summary>
    [LoggerMessage(
        EventId = 10264,
        Level = LogLevel.Information,
        Message = "Transition {TransitionKey} on instance {InstanceId} failed with {ErrorCode} and was rerouted by errorBoundary to {NextTransition}")]
    public static partial void TransitionReroutedByErrorBoundary(
        this ILogger logger,
        Guid instanceId,
        string transitionKey,
        string? errorCode,
        string? nextTransition);

    /// <summary>
    /// Logs when the client of a transition request disconnected (its request token was cancelled)
    /// while the run kept going on its own run token, so the committed work was finished instead of
    /// stranding the instance Busy.
    /// </summary>
    [LoggerMessage(
        EventId = 10265,
        Level = LogLevel.Information,
        Message = "Transition {TransitionKey} on instance {InstanceId} continued after the client disconnected")]
    public static partial void TransitionContinuedAfterClientDisconnect(
        this ILogger logger,
        Guid instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when the client of a start request disconnected (its request token was cancelled) while the
    /// run kept going on its own run token, so the started instance was not stranded Busy.
    /// </summary>
    [LoggerMessage(
        EventId = 10266,
        Level = LogLevel.Information,
        Message = "Start of flow {Flow} (instance {InstanceId}) continued after the client disconnected")]
    public static partial void InstanceStartContinuedAfterClientDisconnect(
        this ILogger logger,
        string flow,
        Guid instanceId);

    /// <summary>
    /// Logs when the caller of a Busy-owning entry that is neither a plain start nor a keyed transition
    /// (event delivery, retry, long-poll acknowledge, child cancel, a SubFlow relay callback) disconnected
    /// while the run kept going on its own run token, so the instance was not stranded Busy.
    /// </summary>
    [LoggerMessage(
        EventId = 10267,
        Level = LogLevel.Information,
        Message = "{Action} on flow {Flow} (instance {Instance}) continued after the client disconnected")]
    public static partial void RunContinuedAfterClientDisconnect(
        this ILogger logger,
        string action,
        string flow,
        string? instance);

    /// <summary>
    /// Logs when a post-commit fault that compensates a failed child start is NOT applied, because the
    /// child was created, faulted and already reported that fault to this parent: its settlement closed
    /// the SubFlow correlation, and the parent's error boundary decided where the parent rests
    /// (vnext#1256). Applying the start compensation on top would fault a parent the boundary had just
    /// routed, with a second incident.
    /// </summary>
    [LoggerMessage(
        EventId = 10268,
        Level = LogLevel.Information,
        Message = "Start compensation for instance {InstanceId} skipped: SubFlow correlation {CorrelationId} is already closed with outcome Faulted and marked settled, so the child's fault settlement has decided where the parent rests ({ErrorCode})")]
    public static partial void PostCommitStartFaultSupersededByChildSettlement(
        this ILogger logger,
        Guid instanceId,
        Guid correlationId,
        string errorCode);

    /// <summary>
    /// Logs when a distributed resource lock TTL is successfully extended.
    /// </summary>
    [LoggerMessage(
        EventId = 10106,
        Level = LogLevel.Information,
        Message = "Resource lock extended: Key={ResourceKey}, Owner={Owner}, TTL={TtlSeconds}s")]
    public static partial void ResourceLockExtended(
        this ILogger logger,
        string resourceKey,
        string owner,
        int ttlSeconds);

    /// <summary>
    /// Logs when a resource lock extension fails (lock not held by this owner).
    /// </summary>
    [LoggerMessage(
        EventId = 10107,
        Level = LogLevel.Warning,
        Message = "Resource lock extend failed: Key={ResourceKey}, Owner={Owner}")]
    public static partial void ResourceLockExtendFailed(
        this ILogger logger,
        string resourceKey,
        string owner);

    #endregion

    #region Instance Retry
 
    /// <summary>
    /// Logs when an instance retry is requested.
    /// </summary>
    [LoggerMessage(
        EventId = 20050,
        Level = LogLevel.Information,
        Message = "Instance retry requested for {InstanceId} in workflow {WorkflowKey}")]
    public static partial void InstanceRetryRequested(
        this ILogger logger,
        string instanceId,
        string workflowKey);
 
    /// <summary>
    /// Logs when an instance is successfully unfaulted.
    /// </summary>
    [LoggerMessage(
        EventId = 20051,
        Level = LogLevel.Information,
        Message = "Instance {InstanceId} unfaulted, ready for retry")]
    public static partial void InstanceUnfaulted(
        this ILogger logger,
        Guid instanceId);
 
    /// <summary>
    /// Logs when an instance retry succeeds.
    /// </summary>
    [LoggerMessage(
        EventId = 20052,
        Level = LogLevel.Information,
        Message = "Instance {InstanceId} retry succeeded")]
    public static partial void InstanceRetrySucceeded(
        this ILogger logger,
        Guid instanceId);
 
    /// <summary>
    /// Logs when an instance retry fails.
    /// </summary>
    [LoggerMessage(
        EventId = 20053,
        Level = LogLevel.Warning,
        Message = "Instance {InstanceId} retry failed: {Reason}")]
    public static partial void InstanceRetryFailed(
        this ILogger logger,
        Guid instanceId,
        string reason);

    /// <summary>
    /// Logs when a retry on a Faulted instance finds an open SubFlow correlation whose child was
    /// never created (the post-commit <c>StartSubflowJob</c> that would have created it failed
    /// before ever running). The retry restarts the subflow start for this same correlation instead
    /// of delegating to a child that does not exist.
    /// </summary>
    [LoggerMessage(
        EventId = 20054,
        Level = LogLevel.Information,
        Message = "Retry for instance {InstanceId} found correlation {CorrelationId} pointing at never-created child {SubFlowInstanceId}; restarting the subflow start")]
    public static partial void SubFlowChildMissingOnRetry(
        this ILogger logger,
        Guid instanceId,
        Guid correlationId,
        Guid subFlowInstanceId);

    /// <summary>
    /// Logs when a retry-driven subflow restart (see <see cref="SubFlowChildMissingOnRetry"/>)
    /// succeeds: the child now exists and the parent resumed waiting on it.
    /// </summary>
    [LoggerMessage(
        EventId = 20055,
        Level = LogLevel.Information,
        Message = "Subflow restart succeeded for instance {InstanceId}, correlation {CorrelationId}, child {SubFlowInstanceId}")]
    public static partial void SubFlowRestartSucceeded(
        this ILogger logger,
        Guid instanceId,
        Guid correlationId,
        Guid subFlowInstanceId);

    /// <summary>
    /// Logs when a retry-driven subflow restart fails. The parent is re-faulted with this error so
    /// it remains visible and retryable rather than left Active with an open correlation and no
    /// child.
    /// </summary>
    [LoggerMessage(
        EventId = 20056,
        Level = LogLevel.Warning,
        Message = "Subflow restart failed for instance {InstanceId}, correlation {CorrelationId}: {Reason}")]
    public static partial void SubFlowRestartFailed(
        this ILogger logger,
        Guid instanceId,
        Guid correlationId,
        string reason);

    /// <summary>
    /// Logs when the retry-driven subflow restart cannot find the transition that originally moved
    /// the instance into the SubFlow state (needed to rebuild a valid transition context). No mutation
    /// is attempted in this case.
    /// </summary>
    [LoggerMessage(
        EventId = 20057,
        Level = LogLevel.Warning,
        Message = "Could not resolve the transition that moved instance {InstanceId} into state '{ParentState}'; cannot restart the missing subflow child")]
    public static partial void SubFlowRestartTransitionNotResolved(
        this ILogger logger,
        Guid instanceId,
        string parentState);

    /// <summary>
    /// Logs when EVERY bounded attempt to re-fault the parent after a failed subflow restart has
    /// failed. The parent is left Busy with neither an active incident nor a live child — the exact
    /// strand this retry path exists to prevent, now unavoidable without a human. Distinct EventId
    /// and Critical level on purpose: this is meant to be alerted on directly, not merely noted.
    /// </summary>
    [LoggerMessage(
        EventId = 20058,
        Level = LogLevel.Critical,
        Message = "Instance {InstanceId} left Busy with no active incident after {Attempts} failed attempts to re-fault it following correlation {CorrelationId}'s failed subflow restart: {ErrorCode}. Manual intervention required.")]
    public static partial void SubFlowRestartCompensationExhausted(
        this ILogger logger,
        Guid instanceId,
        Guid correlationId,
        int attempts,
        string errorCode);

    #endregion

    #region Service Discovery

    /// <summary>
    /// Logs when a pod has claimed the bulk-refresh window and started reading the registry.
    /// </summary>
    /// <remarks>
    /// EventIds 50001-50005 are the ones the previous bulk cache used before it was removed in
    /// <c>79da3b6f</c>; they are reused here deliberately so historical log queries keep working.
    /// </remarks>
    [LoggerMessage(
        EventId = 50001,
        Level = LogLevel.Information,
        Message = "Discovery bulk cache refresh started")]
    public static partial void BulkCacheRefreshStarted(this ILogger logger);

    /// <summary>
    /// Logs a completed bulk refresh. The count is the number of registrations actually cached.
    /// </summary>
    [LoggerMessage(
        EventId = 50002,
        Level = LogLevel.Information,
        Message = "Discovery bulk cache refreshed with {Count} domain(s)")]
    public static partial void BulkCacheRefreshed(this ILogger logger, int count);

    /// <summary>
    /// Logs a bulk refresh that could not complete. The previous cache contents are left alone.
    /// </summary>
    [LoggerMessage(
        EventId = 50003,
        Level = LogLevel.Warning,
        Message = "Discovery bulk cache refresh failed: {Reason}. Existing entries are kept and will expire on their own")]
    public static partial void BulkCacheRefreshFailed(this ILogger logger, string reason);

    /// <summary>
    /// Logs the single registry read a bulk refresh performs.
    /// </summary>
    [LoggerMessage(
        EventId = 50004,
        Level = LogLevel.Debug,
        Message = "Fetching the discovery domain list from {Url}")]
    public static partial void FetchingDomainList(this ILogger logger, string url);

    /// <summary>
    /// Logs a lookup that the cache could not serve and had to resolve from the registry.
    /// </summary>
    [LoggerMessage(
        EventId = 50005,
        Level = LogLevel.Debug,
        Message = "Domain '{Domain}' not in the discovery cache; resolving from the registry")]
    public static partial void DomainNotFoundInCache(this ILogger logger, string domain);

    /// <summary>
    /// Logs a bulk refresh skipped because another replica already served this window.
    /// </summary>
    /// <remarks>
    /// The expected outcome on all but one replica, hence Debug. A cluster where this never appears
    /// is one where the shared marker is not being seen — which means every pod is doing its own
    /// bulk read.
    /// </remarks>
    [LoggerMessage(
        EventId = 50036,
        Level = LogLevel.Debug,
        Message = "Discovery bulk cache refresh skipped: the current window has already been refreshed")]
    public static partial void BulkCacheRefreshSkippedFresh(this ILogger logger);

    /// <summary>
    /// Logs a bulk refresh skipped because another replica holds the lock right now.
    /// </summary>
    [LoggerMessage(
        EventId = 50037,
        Level = LogLevel.Debug,
        Message = "Discovery bulk cache refresh skipped: another replica holds the refresh lock")]
    public static partial void BulkCacheRefreshSkippedNotOwner(this ILogger logger);

    /// <summary>
    /// Logs that the domain list came back full, so the registry may be holding more than it served.
    /// </summary>
    /// <remarks>
    /// Warning, not Debug: the response looks perfectly normal and carries no truncation signal, and
    /// the domains beyond the ceiling are simply absent from the cache — every call for one of them
    /// silently pays full registry latency until the ceiling is raised on the registry side.
    /// </remarks>
    [LoggerMessage(
        EventId = 50038,
        Level = LogLevel.Warning,
        Message = "Discovery domain list returned {Count} domain(s), at or above the expected maximum of {ExpectedMax}; the list may be truncated")]
    public static partial void DomainListCeilingReached(this ILogger logger, int count, int expectedMax);

    /// <summary>
    /// Logs a bulk read that 404'd, which means the registry does not expose the domain-list
    /// function this runtime warms from.
    /// </summary>
    [LoggerMessage(
        EventId = 50039,
        Level = LogLevel.Warning,
        Message = "Discovery domain-list endpoint {Url} answered 404; the registry deployment may predate the domain-list function. The cache stays cold and every lookup resolves live")]
    public static partial void DomainListEndpointMissing(this ILogger logger, string url);

    /// <summary>
    /// Logs a discovery cache operation that failed. Never rethrown: a cache that cannot be read or
    /// written is a miss, not an error.
    /// </summary>
    /// <summary>
    /// The refresh loop found no <c>IDiscoveryCacheRefresher</c> and exited without ticking.
    /// </summary>
    /// <remarks>
    /// Information, not a warning: this is the expected shape under
    /// <c>ServiceDiscovery:Provider = "dapr"</c> or with the cache disabled. It is logged at all
    /// because a silently absent refresher and a running-but-idle one look identical from outside.
    /// </remarks>
    [LoggerMessage(
        EventId = 50042,
        Level = LogLevel.Information,
        Message = "Discovery cache refresh is not running: no {Service} is registered, which is the expected shape under ServiceDiscovery:Provider = \"dapr\" or with the cache disabled")]
    public static partial void DiscoveryCacheRefresherNotRegistered(
        this ILogger logger, string service);

    /// <summary>
    /// The warm-up loop reached a filled cache and stopped ticking.
    /// </summary>
    /// <remarks>
    /// Information: this line is the difference between "the loop finished its job" and "the loop
    /// died", which look identical afterwards — nothing else is logged by a service that has
    /// returned. It fires once per pod in the default, expiry-free mode and never in periodic mode.
    /// </remarks>
    [LoggerMessage(
        EventId = 50043,
        Level = LogLevel.Information,
        Message = "Discovery cache warm-up completed with outcome {Outcome}; the refresh loop has stopped. Invalidation is now event-driven (publish-completed, forced refresh, transport failure)")]
    public static partial void DiscoveryCacheWarmUpCompleted(this ILogger logger, string outcome);

    /// <summary>
    /// A cached endpoint was dropped because something could not reach it.
    /// </summary>
    /// <remarks>
    /// Warning, and it is the line to look for first when cross-domain calls start failing: it names
    /// the domain whose cached address stopped answering. With no TTL behind the cache this eviction
    /// is the automatic recovery path, so its absence during a misrouting incident is itself the
    /// finding — it means nothing observed a transport failure (a trigger task, for instance,
    /// executes in the Execution host and cannot report one).
    /// </remarks>
    [LoggerMessage(
        EventId = 50044,
        Level = LogLevel.Warning,
        Message = "Evicted the cached discovery endpoint for domain '{Domain}' after a transport failure ({Reason}); the next resolution reads the registry")]
    public static partial void DiscoveryEndpointEvicted(this ILogger logger, string domain, string reason);

    /// <summary>
    /// A transport failure did not evict because the previous eviction for that domain is still
    /// inside the cooldown.
    /// </summary>
    /// <remarks>
    /// Debug, and the expected shape while a peer domain is down: every call to it fails, and only
    /// the first one per window evicts. A steady stream of this alongside no
    /// <c>DiscoveryEndpointEvicted</c> means the domain is unreachable rather than moved.
    /// </remarks>
    [LoggerMessage(
        EventId = 50045,
        Level = LogLevel.Debug,
        Message = "Skipped evicting the cached discovery endpoint for domain '{Domain}': within the {CooldownSeconds}s eviction cooldown")]
    public static partial void DiscoveryEndpointEvictionThrottled(
        this ILogger logger, string domain, int cooldownSeconds);

    [LoggerMessage(
        EventId = 50041,
        Level = LogLevel.Warning,
        Message = "Discovery cache operation '{Operation}' failed for key '{CacheKey}'")]
    public static partial void DiscoveryCacheOperationFailed(
        this ILogger logger,
        Exception exception,
        string operation,
        string cacheKey);

    /// <summary>
    /// Logs when querying a single domain from the discovery registry.
    /// </summary>
    [LoggerMessage(
        EventId = 50006,
        Level = LogLevel.Information,
        Message = "Querying single domain '{Domain}' from discovery registry")]
    public static partial void QueryingSingleDomain(
        this ILogger logger,
        string domain);

    /// <summary>
    /// Logs when the Dapr discovery provider derived a target app-id from the naming convention
    /// without touching the registry. The common path: no network call is involved.
    /// </summary>
    [LoggerMessage(
        EventId = 50032,
        Level = LogLevel.Debug,
        Message = "Domain '{Domain}' resolved by convention to Dapr app-id '{AppId}'")]
    public static partial void DomainResolvedByConvention(
        this ILogger logger,
        string domain,
        string appId);

    /// <summary>
    /// Logs when the registry supplied an explicit <c>appId</c> that overrode the convention.
    /// Worth Information level: it means this domain deviates from <c>vnext-{domain}-app</c>.
    /// </summary>
    [LoggerMessage(
        EventId = 50033,
        Level = LogLevel.Information,
        Message = "Domain '{Domain}' uses registry-supplied Dapr app-id '{AppId}' instead of the convention '{ConventionAppId}'")]
    public static partial void DomainAppIdOverriddenByRegistry(
        this ILogger logger,
        string domain,
        string appId,
        string conventionAppId);

    /// <summary>
    /// Logs when the registry lookup was skipped entirely because
    /// <c>ServiceDiscovery:Dapr:RequireRegistryEntry</c> is false — the fastest path, and the
    /// escape hatch when the registry itself is unavailable.
    /// </summary>
    [LoggerMessage(
        EventId = 50034,
        Level = LogLevel.Debug,
        Message = "Skipped registry lookup for domain '{Domain}': RequireRegistryEntry is disabled")]
    public static partial void DomainRegistryLookupSkipped(
        this ILogger logger,
        string domain);

    /// <summary>
    /// Logs the discovery provider a domain resolved through. Emitted once per resolution at
    /// Debug so a per-domain rollout can be traced in logs as well as on the span.
    /// </summary>
    [LoggerMessage(
        EventId = 50035,
        Level = LogLevel.Debug,
        Message = "Domain '{Domain}' resolved via '{Provider}' provider as '{Endpoint}'")]
    public static partial void DomainResolvedViaProvider(
        this ILogger logger,
        string domain,
        string provider,
        string endpoint);

    /// <summary>
    /// Logs when a domain is successfully resolved from the registry.
    /// </summary>
    [LoggerMessage(
        EventId = 50007,
        Level = LogLevel.Information,
        Message = "Domain '{Domain}' resolved from registry: {BaseUrl}")]
    public static partial void DomainResolvedFromRegistry(
        this ILogger logger,
        string domain,
        string baseUrl);

    /// <summary>
    /// Logs when this pod skipped domain registration because it did not acquire the
    /// once-per-rollout registration lock. Another replica already owns (or will own) it; this
    /// pod starts normally without registering.
    /// </summary>
    [LoggerMessage(
        EventId = 50008,
        Level = LogLevel.Information,
        Message = "Domain registration skipped for '{Domain}' - lock not acquired, another replica owns this rollout's registration")]
    public static partial void DomainRegistrationSkippedNotLockOwner(
        this ILogger logger,
        string domain);

    /// <summary>
    /// Logs when this pod acquired the registration lock and will perform the registration.
    /// </summary>
    [LoggerMessage(
        EventId = 50009,
        Level = LogLevel.Information,
        Message = "Domain registration lock acquired for '{Domain}' - this pod will register")]
    public static partial void DomainRegistrationClaimed(
        this ILogger logger,
        string domain);

    /// <summary>
    /// Logs when domain registration is skipped entirely (no lock attempt, no registration call)
    /// because service discovery is disabled for this pod.
    /// </summary>
    [LoggerMessage(
        EventId = 50012,
        Level = LogLevel.Debug,
        Message = "Domain registration skipped for '{Domain}' - service discovery is disabled")]
    public static partial void DomainRegistrationSkippedDisabled(
        this ILogger logger,
        string domain);

    /// <summary>
    /// Logs when the domain discovery initialization hosted service starts running.
    /// </summary>
    [LoggerMessage(
        EventId = 50013,
        Level = LogLevel.Information,
        Message = "Starting domain discovery initialization...")]
    public static partial void DomainDiscoveryInitializationStarted(
        this ILogger logger);

    /// <summary>
    /// Logs when the domain discovery initialization hosted service completes successfully.
    /// </summary>
    [LoggerMessage(
        EventId = 50014,
        Level = LogLevel.Information,
        Message = "Domain discovery initialization completed successfully")]
    public static partial void DomainDiscoveryInitializationSucceeded(
        this ILogger logger);

    /// <summary>
    /// Logs when domain discovery initialization fails. This is always fatal to startup: the
    /// caller rethrows so the host aborts and the pod is restarted.
    /// </summary>
    [LoggerMessage(
        EventId = 50015,
        Level = LogLevel.Critical,
        Message = "Domain discovery initialization failed. Application startup will be aborted.")]
    public static partial void DomainDiscoveryInitializationFailed(
        this ILogger logger,
        Exception exception);

    #endregion

    #region Specification Validation

    /// <summary>
    /// Logs when validation is bypassed by a specification (Resume, Active SubFlow).
    /// </summary>
    [LoggerMessage(
        EventId = 50010,
        Level = LogLevel.Debug,
        Message = "Validation bypassed by {SpecificationName} for instance {InstanceId}")]
    public static partial void ValidationBypassedBySpecification(
        this ILogger logger,
        string specificationName,
        Guid instanceId);

    /// <summary>
    /// Logs when validation fails by a specification.
    /// </summary>
    [LoggerMessage(
        EventId = 50011,
        Level = LogLevel.Warning,
        Message = "Validation failed by {SpecificationName} for instance {InstanceId}: {ErrorCode} - {ErrorMessage}")]
    public static partial void ValidationFailedBySpecification(
        this ILogger logger,
        string specificationName,
        Guid instanceId,
        string errorCode,
        string errorMessage);

    #endregion

    #region Cache Invalidation

    /// <summary>
    /// Logs when a definition cache invalidation request is received via broadcast.
    /// </summary>
    [LoggerMessage(
        EventId = 50020,
        Level = LogLevel.Information,
        Message = "Definition cache invalidation received. PodInstance: {PodInstance}, Domain: {Domain}, RequestedBy: {RequestedBy}")]
    public static partial void DefinitionCacheInvalidationReceived(
        this ILogger logger,
        string podInstance,
        string domain,
        string requestedBy);

    /// <summary>
    /// Logs when a definition cache invalidation request is ignored due to domain mismatch.
    /// </summary>
    [LoggerMessage(
        EventId = 50021,
        Level = LogLevel.Debug,
        Message = "Definition cache invalidation ignored - domain mismatch. PodInstance: {PodInstance}, Domain: {Domain}")]
    public static partial void DefinitionCacheInvalidationIgnoredDomainMismatch(
        this ILogger logger,
        string podInstance,
        string domain);

    /// <summary>
    /// Logs when definition cache invalidation succeeds.
    /// </summary>
    [LoggerMessage(
        EventId = 50022,
        Level = LogLevel.Information,
        Message = "Definition cache invalidation succeeded. PodInstance: {PodInstance}")]
    public static partial void DefinitionCacheInvalidationSucceeded(
        this ILogger logger,
        string podInstance);

    /// <summary>
    /// Logs when definition cache invalidation fails.
    /// </summary>
    [LoggerMessage(
        EventId = 50023,
        Level = LogLevel.Error,
        Message = "Definition cache invalidation failed. PodInstance: {PodInstance}, Error: {Error}")]
    public static partial void DefinitionCacheInvalidationFailed(
        this ILogger logger,
        string podInstance,
        string error);

    #endregion

    #region Event-driven transitions

    /// <summary>
    /// Logs when an external event is received for a workflow.
    /// </summary>
    [LoggerMessage(
        EventId = 40990,
        Level = LogLevel.Information,
        Message = "Event received. Domain: {Domain}, Workflow: {Workflow}, Action: {Action}, TransitionKey: {TransitionKey}")]
    public static partial void EventReceived(
        this ILogger logger,
        string domain,
        string workflow,
        string action,
        string? transitionKey);

    /// <summary>
    /// Logs when an event refers to a workflow/transition that has no event definition.
    /// </summary>
    [LoggerMessage(
        EventId = 40991,
        Level = LogLevel.Warning,
        Message = "Event has no matching event definition. Domain: {Domain}, Workflow: {Workflow}, TransitionKey: {TransitionKey}")]
    public static partial void EventDefinitionMissing(
        this ILogger logger,
        string domain,
        string workflow,
        string? transitionKey);

    /// <summary>
    /// Logs when an event-transition cannot be correlated to an active instance and is therefore ignored.
    /// </summary>
    [LoggerMessage(
        EventId = 40992,
        Level = LogLevel.Information,
        Message = "Event ignored - no active instance for key. Domain: {Domain}, Workflow: {Workflow}, InstanceKey: {InstanceKey}, TransitionKey: {TransitionKey}")]
    public static partial void EventInstanceNotFoundIgnored(
        this ILogger logger,
        string domain,
        string workflow,
        string? instanceKey,
        string? transitionKey);

    /// <summary>
    /// Logs when the event mapping fails to compile or execute.
    /// </summary>
    [LoggerMessage(
        EventId = 40993,
        Level = LogLevel.Error,
        Message = "Event mapping failed. Domain: {Domain}, Workflow: {Workflow}, TransitionKey: {TransitionKey}, Error: {Error}")]
    public static partial void EventMappingFailed(
        this ILogger logger,
        string domain,
        string workflow,
        string? transitionKey,
        string error);

    /// <summary>
    /// Logs when an event delivery is discarded because it can never be processed, so the response
    /// signals Dapr to DROP the message rather than block the partition with endless redelivery.
    /// </summary>
    [LoggerMessage(
        EventId = 40994,
        Level = LogLevel.Warning,
        Message = "Event delivery dropped (Dapr DROP). Domain: {Domain}, Workflow: {Workflow}, TransitionKey: {TransitionKey}, Code: {ErrorCode}, Reason: {Reason}")]
    public static partial void EventDeliveryDropped(
        this ILogger logger,
        string? domain,
        string? workflow,
        string? transitionKey,
        string? errorCode,
        string? reason);

    /// <summary>
    /// Logs a Dapr-triggered endpoint delivery that did not come from this domain's own sidecar.
    /// Under LogOnly the request is still served, so the entry reads "would reject".
    /// </summary>
    [LoggerMessage(
        EventId = 40996,
        Level = LogLevel.Warning,
        Message = "Dapr local delivery check failed (mode {Mode}; Enforce rejects, LogOnly would reject and still serves). Verdict: {Verdict}, Path: {Path}, RemoteAddress: {RemoteAddress}, CallerAppId: {CallerAppId}")]
    public static partial void DaprLocalDeliveryRejected(
        this ILogger logger,
        string mode,
        string verdict,
        string? path,
        string? remoteAddress,
        string? callerAppId);

    /// <summary>
    /// Logs, per guarded request, that a configuration reload put the Dapr local-delivery guard into
    /// Enforce mode without an app API token file, so the request is rejected. At startup the same
    /// combination fails validation instead.
    /// </summary>
    [LoggerMessage(
        EventId = 40997,
        Level = LogLevel.Error,
        Message = "Dapr local delivery guard is in Enforce mode but no app API token is configured (Workflow:RuntimeCaller:AppApiTokenFile); every Dapr-triggered delivery will be rejected")]
    public static partial void DaprLocalDeliveryEnforcedWithoutToken(this ILogger logger);

    /// <summary>
    /// Logs once at startup that the Dapr local-delivery guard runs in LogOnly mode without an app API
    /// token, so per-request checks are not reported until a token is configured.
    /// </summary>
    [LoggerMessage(
        EventId = 40998,
        Level = LogLevel.Information,
        Message = "Dapr local delivery guard runs in LogOnly mode without a configured app API token (Workflow:RuntimeCaller:AppApiTokenFile); per-request checks are not reported until a token is set")]
    public static partial void DaprLocalDeliveryLogOnlyWithoutToken(this ILogger logger);

    #endregion

    #region Authorization (authorize / permissions)

    /// <summary>
    /// Logs when authorize system function is invoked.
    /// </summary>
    /// <remarks>
    /// Carries the instance and the target because without them the line cannot answer the only
    /// question anyone asks of it — <i>which</i> question was refused, for <i>which</i> instance. It
    /// used to record the domain, the workflow and a comma-joined role string, which is identical for
    /// every authorize call a caller makes against a flow regardless of what was being asked.
    /// <paramref name="target"/> is <c>transition:{key}</c>, <c>function:{key}</c>, <c>queryRoles</c>
    /// or <c>ack</c>.
    /// </remarks>
    [LoggerMessage(
        EventId = 50030,
        Level = LogLevel.Information,
        Message = "Authorize request. Domain: {Domain}, Workflow: {Workflow}, Instance: {InstanceId}, Target: {Target}, Role: {Role}, Allowed: {Allowed}")]
    public static partial void AuthorizeRequest(
        this ILogger logger,
        string domain,
        string workflow,
        string instanceId,
        string target,
        string role,
        bool allowed);

    /// <summary>
    /// Logs when <c>authorize?queryRoles=true</c> descended to an active SubFlow whose child instance
    /// could not be loaded yet, and the deepest existing instance decided instead (vnext#1181).
    /// </summary>
    /// <remarks>
    /// The window opens when the parent commits its SubFlow correlation and closes when the child's row
    /// is created by the post-commit start job. Without this line a refusal inside that window logged the
    /// same <c>Allowed: False</c> as a genuine grant refusal and the two could not be told apart.
    /// </remarks>
    [LoggerMessage(
        EventId = 50046,
        Level = LogLevel.Information,
        Message = "Authorize leaf missing, decided at deepest existing instance. Domain: {Domain}, Workflow: {Workflow}, Instance: {InstanceId}, MissingSubFlow: {SubFlow}, MissingSubInstance: {SubInstanceId}, Allowed: {Allowed}")]
    public static partial void AuthorizeLeafMissingFallback(
        this ILogger logger,
        string domain,
        string workflow,
        string instanceId,
        string subFlow,
        string subInstanceId,
        bool allowed);

    /// <summary>
    /// Logs when authorization matrix system function is invoked.
    /// </summary>
    [LoggerMessage(
        EventId = 50031,
        Level = LogLevel.Information,
        Message = "Authorization matrix request. Domain: {Domain}, Workflow: {Workflow}")]
    public static partial void AuthorizationMatrixRequest(
        this ILogger logger,
        string domain,
        string workflow);

    /// <summary>
    /// Logs at host start which runtime-caller key signs this host's runtime-internal calls (vnext#1265).
    /// Operators compare the key id across the Orchestration, Execution and Inbox hosts of every
    /// domain before turning the sub-endpoint gate on. Never logs key material.
    /// </summary>
    [LoggerMessage(
        EventId = 50047,
        Level = LogLevel.Information,
        Message = "Runtime-caller identity loaded. ActiveKeyId: {KeyId}, Keys: {KeyCount}")]
    public static partial void RuntimeCallerIdentityLoaded(this ILogger logger, string keyId, int keyCount);

    /// <summary>
    /// Logs at host start that no runtime-caller key ring is configured: this host sends its
    /// runtime-internal calls unsigned, and a gated peer in <c>Enforce</c> refuses them.
    /// </summary>
    [LoggerMessage(
        EventId = 50048,
        Level = LogLevel.Information,
        Message = "Runtime-caller identity not configured; runtime-internal calls are sent unsigned")]
    public static partial void RuntimeCallerIdentityNotConfigured(this ILogger logger);

    /// <summary>
    /// Logs at every start of a host that runs flow scripts and holds a runtime-caller key ring or a
    /// Dapr app API token file with the script sandbox off, under the explicit
    /// <c>AllowWithoutScriptSandbox</c> bypass: any flow script on this host can read the file (the key
    /// ring mints runtime calls for every domain sharing it).
    /// </summary>
    [LoggerMessage(
        EventId = 50049,
        Level = LogLevel.Critical,
        Message = "A runtime-caller key ring or Dapr app API token file is loaded on a host that runs flow scripts with the script sandbox disabled (Workflow:RuntimeCaller:AllowWithoutScriptSandbox=true); an unsandboxed script can read these files")]
    public static partial void RuntimeCallerKeyRingWithoutScriptSandbox(this ILogger logger);

    /// <summary>
    /// Logs a call the sub-endpoint gate refused in <c>Enforce</c> (vnext#1265). <paramref name="reason"/> is
    /// why the grants did not admit the caller (<c>grant_denied</c> or <c>roles_unavailable</c>);
    /// <paramref name="tokenReason"/> is the token verdict (<c>missing</c>, <c>malformed</c>,
    /// <c>unknown_key</c>, <c>bad_signature</c>, <c>clock_skew</c>). The caller domain and class come from
    /// the token and are <c>-</c> unless its signature verified. <paramref name="instanceId"/> is the parent
    /// instance of a <c>complete</c> call (<c>-</c> for sub-start), the one to re-drive by hand. The token, the
    /// key and the caller's roles are never logged.
    /// </summary>
    [LoggerMessage(
        EventId = 50050,
        Level = LogLevel.Warning,
        Message = "Sub-endpoint gate refused {Operation} on {Domain}/{Workflow}, instance {InstanceId}. Reason: {Reason}, CallerClass: {CallerClass}, CallerDomain: {CallerDomain}, TokenReason: {TokenReason}")]
    public static partial void SubEndpointGateRefused(
        this ILogger logger,
        string operation,
        string domain,
        string workflow,
        string instanceId,
        string reason,
        string callerClass,
        string callerDomain,
        string tokenReason);

    /// <summary>
    /// Logs a call the sub-endpoint gate would have refused but admitted because the mode is
    /// <c>Observe</c>; same fields as <see cref="SubEndpointGateRefused"/>. A runtime call here (a caller
    /// class other than <c>-</c>, or <paramref name="tokenReason"/> <c>missing</c> from a peer known to sign)
    /// blocks the move to <c>Enforce</c>.
    /// </summary>
    [LoggerMessage(
        EventId = 50051,
        Level = LogLevel.Warning,
        Message = "Sub-endpoint gate would refuse {Operation} on {Domain}/{Workflow}, instance {InstanceId} (Observe). Reason: {Reason}, CallerClass: {CallerClass}, CallerDomain: {CallerDomain}, TokenReason: {TokenReason}")]
    public static partial void SubEndpointGateWouldRefuse(
        this ILogger logger,
        string operation,
        string domain,
        string workflow,
        string instanceId,
        string reason,
        string callerClass,
        string callerDomain,
        string tokenReason);

    /// <summary>
    /// Logs an Inbox forward the Orchestration's sub-endpoint gate refused (403 <c>Authorization:110001</c>).
    /// Unlike every other 4xx it is redelivered, so a key-ring rollout gap delays a completion instead of
    /// dropping it; after the inbox's retry budget it is dead-lettered and can be replayed.
    /// </summary>
    [LoggerMessage(
        EventId = 50052,
        Level = LogLevel.Warning,
        Message = "Inbox forward {Method} {Route} for instance {InstanceId} refused by the sub-endpoint gate; will re-deliver")]
    public static partial void InboxForwardRefusedByGate(
        this ILogger logger,
        string method,
        string route,
        Guid instanceId);

    #endregion

    #region View Resolution

    /// <summary>
    /// Logs when resolving view content from a remote domain via GetInstanceAsync.
    /// </summary>
    [LoggerMessage(
        EventId = 20100,
        Level = LogLevel.Debug,
        Message = "Resolving view from remote domain. ViewDomain: {ViewDomain}, ViewFlow: {ViewFlow}, ViewKey: {ViewKey}, RequestDomain: {RequestDomain}")]
    public static partial void ResolvingViewFromRemoteDomain(
        this ILogger logger,
        string viewDomain,
        string viewFlow,
        string viewKey,
        string requestDomain);

    /// <summary>
    /// A parent-supplied state/transition view override could not be resolved; the view the child's
    /// own rules selected is served instead.
    /// </summary>
    [LoggerMessage(
        EventId = 20101,
        Level = LogLevel.Warning,
        Message = "SubFlow view override unresolved on instance {InstanceId} at state {State}: {ViewKey} -> {OverrideViewKey}; serving the child's own view. {Reason}")]
    public static partial void SubFlowViewOverrideUnresolved(
        this ILogger logger,
        Guid instanceId,
        string state,
        string viewKey,
        string overrideViewKey,
        string reason);

    #endregion

    #region Extensions

    /// <summary>
    /// Logs when the SAME extension reference is listed more than once in a workflow's
    /// <c>Extensions</c> (or in the runtime's core-extension set). Unlike two DIFFERENT extensions
    /// sharing one task Reference (a supported pattern, see <see cref="DuplicateTaskKeyAtSameOrder"/>
    /// remarks), this is the SAME <c>Extension</c> — and therefore the SAME <c>OnExecuteTask</c>
    /// instance — appearing twice. <c>InstanceExtensionService.ExecuteExtensionsInternalAsync</c>'s
    /// last-wins <c>responseKeyByTask</c> build detects this for free: the key it is about to write
    /// is already present. The task still executes once per occurrence for the one output slot and
    /// can still throw the parallel-merge conflict this whole fix exists to prevent, so unlike the
    /// task-coordinator warning above, the remedy here is NOT "give them distinct orders" — the
    /// sequential path silently overwrites at <c>ScriptContext.SetOutputResponse</c> regardless of
    /// order, so distinct orders would not fix this shape. The only correct remedy is removing the
    /// duplicate reference.
    /// </summary>
    [LoggerMessage(
        EventId = 20102,
        Level = LogLevel.Warning,
        Message = "Duplicate extension reference '{ExtensionKey}' in workflow '{WorkflowKey}': the same Extension is listed more than once, so its task executes once per occurrence for one output slot and the merge can still throw a parallel-output conflict. Remove the duplicate reference — giving the entries distinct orders does not fix this, the sequential path overwrites silently regardless of order.")]
    public static partial void DuplicateExtensionReference(
        this ILogger logger,
        string extensionKey,
        string workflowKey);

    /// <summary>
    /// Logs when <c>InstanceExtensionService</c>'s per-task <c>optionsRefiner</c> cannot find the
    /// executing task in its <c>responseKeyByTask</c> map, so <c>ResponseVariableKey</c> falls back
    /// to <c>null</c>. <c>TaskCoordinator</c> only ever hands back the SAME <c>OnExecuteTask</c>
    /// instances it was given (ToList/Where/GroupBy, never cloned), so this branch is unreachable
    /// today — but a null <c>ResponseVariableKey</c> makes the task's output file under the
    /// task-derived key instead of the extension's, and <c>ExtractExtensionResponse</c> only ever
    /// reads by the EXTENSION's key — so the extension's result is silently dropped, exactly the
    /// silent-data-loss class the extension-response-key fix exists to eliminate. Logged so this
    /// cannot pass unnoticed if the assumption it depends on is ever broken.
    /// </summary>
    [LoggerMessage(
        EventId = 20103,
        Level = LogLevel.Warning,
        Message = "Extension task '{TaskKey}' had no entry in the per-extension response-key map; falling back to the task-derived key. This extension's own read will not find it there, so its output is silently dropped. InstanceId={InstanceId}")]
    public static partial void ExtensionResponseKeyMappingMissing(
        this ILogger logger,
        string taskKey,
        Guid? instanceId);

    #endregion

    #region Incidents

    /// <summary>
    /// Logs when an incident is recorded on an instance.
    /// </summary>
    [LoggerMessage(
        EventId = 20200,
        Level = LogLevel.Warning,
        Message = "Incident recorded on instance {InstanceId}. State: {State}, Transition: {Transition}, ErrorCode: {ErrorCode}, Action: {BoundaryAction}")]
    public static partial void IncidentRecorded(
        this ILogger logger,
        Guid instanceId,
        string state,
        string transition,
        string errorCode,
        string? boundaryAction);

    /// <summary>
    /// Logs when an incident is resolved (via retry or successful error-boundary transition).
    /// </summary>
    [LoggerMessage(
        EventId = 20201,
        Level = LogLevel.Information,
        Message = "Incident resolved on instance {InstanceId}. IncidentId: {IncidentId}")]
    public static partial void IncidentResolved(
        this ILogger logger,
        Guid instanceId,
        Guid incidentId);

    /// <summary>
    /// Logs when every open incident of an instance is resolved (retry, or a completed
    /// error-boundary transition).
    /// </summary>
    [LoggerMessage(
        EventId = 20203,
        Level = LogLevel.Information,
        Message = "Resolved {Count} open incident(s) on instance {InstanceId}")]
    public static partial void IncidentsResolved(
        this ILogger logger,
        Guid instanceId,
        int count);

    /// <summary>
    /// Logs when an incident could not be persisted at the point it was recorded. The transition
    /// still faults with its ORIGINAL error; the pipeline's fault path then records its own
    /// fallback incident, so the failure is not lost — only its boundary attribution is.
    /// </summary>
    [LoggerMessage(
        EventId = 20204,
        Level = LogLevel.Error,
        Message = "Failed to persist the incident recorded for instance {InstanceId} on transition {TransitionKey}")]
    public static partial void IncidentPersistFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId,
        string transitionKey);

    /// <summary>
    /// Logs when an informational incident is recorded (Log/Ignore action - already resolved).
    /// </summary>
    /// <remarks>
    /// Currently unreachable: the task engine reports a continue-style boundary outcome as a result
    /// with no boundary action attached (<c>TasksExecutionResult.HandledFailure</c>), so the
    /// pipeline step never enters the branch that would record an informational incident. Kept for
    /// the day that changes.
    /// </remarks>
    [LoggerMessage(
        EventId = 20202,
        Level = LogLevel.Debug,
        Message = "Informational incident recorded (already resolved) on instance {InstanceId}. ErrorCode: {ErrorCode}, Action: {BoundaryAction}")]
    public static partial void IncidentRecordedInformational(
        this ILogger logger,
        Guid instanceId,
        string errorCode,
        string? boundaryAction);

    #endregion

    #region Long-Poll Termination

    /// <summary>
    /// Logs when the pipeline pauses on state entry for declarative long-poll termination.
    /// </summary>
    [LoggerMessage(
        EventId = 20300,
        Level = LogLevel.Information,
        Message = "Long-poll termination armed on instance {InstanceId} at state {State}; fallback in {FallbackSeconds}s")]
    public static partial void LongPollTerminationArmed(
        this ILogger logger,
        Guid instanceId,
        string state,
        int fallbackSeconds);

    /// <summary>
    /// Logs when a paused pipeline resumes after a long-poll acknowledge (or fallback timeout).
    /// </summary>
    [LoggerMessage(
        EventId = 20301,
        Level = LogLevel.Information,
        Message = "Long-poll acknowledge resumed pipeline for instance {InstanceId}")]
    public static partial void LongPollAckResumed(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when a long-poll acknowledge resume is skipped because the instance is no longer awaiting acknowledge.
    /// </summary>
    [LoggerMessage(
        EventId = 20302,
        Level = LogLevel.Debug,
        Message = "Long-poll acknowledge resume skipped (not awaiting) for instance {InstanceId}")]
    public static partial void LongPollAckResumeSkipped(
        this ILogger logger,
        Guid instanceId);

    /// <summary>
    /// Logs when a long-poll acknowledge resume fails.
    /// </summary>
    [LoggerMessage(
        EventId = 20303,
        Level = LogLevel.Error,
        Message = "Long-poll acknowledge resume failed for instance {InstanceId}: {Reason}")]
    public static partial void LongPollAckResumeFailed(
        this ILogger logger,
        Guid instanceId,
        string reason);

    /// <summary>
    /// Logs when an <c>interaction.longPoll.rule</c> evaluation fails. The caller is denied
    /// (fail-closed) on the surface named by {Surface}: "state" (signal not emitted) or
    /// "ack" (acknowledge rejected).
    /// </summary>
    [LoggerMessage(
        EventId = 20304,
        Level = LogLevel.Warning,
        Message = "Long-poll interaction rule evaluation failed on {Surface} for instance {InstanceId} at state {State}; caller denied: {Reason}")]
    public static partial void LongPollInteractionRuleEvaluationFailed(
        this ILogger logger,
        string surface,
        Guid instanceId,
        string state,
        string reason);

    /// <summary>
    /// A parent supplied a long-poll override for a child state that declares no long-poll. An
    /// override tunes a long-poll; it never creates one, so nothing was applied.
    /// </summary>
    [LoggerMessage(
        EventId = 20305,
        Level = LogLevel.Warning,
        Message = "Long-poll override ignored on instance {InstanceId} at state {State}: the state declares no interaction.longPoll")]
    public static partial void LongPollOverrideIgnoredNoLongPoll(
        this ILogger logger,
        Guid instanceId,
        string state);

    /// <summary>
    /// A parent supplied a long-poll roles override for a child state authorized by a rule. Rules are
    /// not overridable, so the roles override was dropped; a window override still applies.
    /// </summary>
    [LoggerMessage(
        EventId = 20306,
        Level = LogLevel.Warning,
        Message = "Long-poll roles override ignored on instance {InstanceId} at state {State}: the state authorizes the interaction with a rule")]
    public static partial void LongPollRolesOverrideIgnoredRuleArm(
        this ILogger logger,
        Guid instanceId,
        string state);

    /// <summary>
    /// The parent-supplied state override stamp on a child could not be read; the child's own
    /// configuration was used.
    /// </summary>
    [LoggerMessage(
        EventId = 20307,
        Level = LogLevel.Warning,
        Message = "SubFlow state override stamp is malformed on instance {InstanceId} (state {State}); the child's own configuration is used")]
    public static partial void SubFlowOverrideStampMalformed(
        this ILogger logger,
        Guid instanceId,
        string state);

    /// <summary>
    /// Logs when a paused pipeline resumes because the acknowledge fallback job fired — the client
    /// never posted <c>longpoll/ack</c> inside the <c>fallbackTimeoutSeconds</c> window. Distinct from
    /// <see cref="LongPollAckResumed"/> (20301, the client acknowledged) so a flow whose every resume
    /// is this event stands out in the logs.
    /// </summary>
    [LoggerMessage(
        EventId = 20308,
        Level = LogLevel.Information,
        Message = "Long-poll fallback timeout resumed pipeline for instance {InstanceId} ({Flow}); the client never acknowledged")]
    public static partial void LongPollFallbackResumed(
        this ILogger logger,
        Guid instanceId,
        string flow);

    #endregion

    #region State Function Cache

    /// <summary>
    /// Logs when a state-function response is served from cache (fingerprint validated as unchanged).
    /// </summary>
    [LoggerMessage(
        EventId = 20400,
        Level = LogLevel.Debug,
        Message = "State function cache hit for instance {Instance} (state {State}, status {Status})")]
    public static partial void StateFunctionCacheHit(
        this ILogger logger,
        string instance,
        string? state,
        string status);

    /// <summary>
    /// Logs when no cached state-function response exists for the caller scope.
    /// </summary>
    [LoggerMessage(
        EventId = 20401,
        Level = LogLevel.Debug,
        Message = "State function cache miss for instance {Instance}")]
    public static partial void StateFunctionCacheMiss(
        this ILogger logger,
        string instance);

    /// <summary>
    /// Logs when a cached state-function response is discarded because its fingerprint ETag
    /// no longer matches the ETag computed from the current projection.
    /// </summary>
    [LoggerMessage(
        EventId = 20402,
        Level = LogLevel.Debug,
        Message = "State function cache invalidated for instance {Instance}: etag {CachedEtag} -> {CurrentEtag}")]
    public static partial void StateFunctionCacheInvalidated(
        this ILogger logger,
        string instance,
        string? cachedEtag,
        string currentEtag);

    /// <summary>
    /// Logs when the cache is bypassed because the instance has an active SubFlow —
    /// the state response is built from a live subflow call and cannot be validated locally.
    /// </summary>
    [LoggerMessage(
        EventId = 20403,
        Level = LogLevel.Debug,
        Message = "State function cache bypassed for instance {Instance}: active SubFlow requires live evaluation")]
    public static partial void StateFunctionCacheBypassedForSubFlow(
        this ILogger logger,
        string instance);

    /// <summary>
    /// Logs when a state-function cache operation fails; the failure degrades to a miss.
    /// </summary>
    [LoggerMessage(
        EventId = 20404,
        Level = LogLevel.Warning,
        Message = "State function cache {Operation} failed for key {CacheKey}; treating as miss")]
    public static partial void StateFunctionCacheError(
        this ILogger logger,
        Exception exception,
        string operation,
        string cacheKey);

    /// <summary>
    /// Logs when the fingerprint ETag matched the caller's If-None-Match and 304 was returned
    /// directly from the projection query — no cache access, aggregate load or response build.
    /// </summary>
    [LoggerMessage(
        EventId = 20405,
        Level = LogLevel.Debug,
        Message = "State function ETag unchanged for instance {Instance} (state {State}, status {Status}); returning 304 from fingerprint")]
    public static partial void StateFunctionEtagNotModified(
        this ILogger logger,
        string instance,
        string? state,
        string status);

    #endregion

    #region Data Function Cache

    /// <summary>
    /// Logs when a data-function response is served from cache (fingerprint ETag validated).
    /// </summary>
    [LoggerMessage(
        EventId = 20410,
        Level = LogLevel.Debug,
        Message = "Data function cache hit for instance {Instance}")]
    public static partial void DataFunctionCacheHit(
        this ILogger logger,
        string instance);

    /// <summary>
    /// Logs when no cached data-function response exists for the caller scope.
    /// </summary>
    [LoggerMessage(
        EventId = 20411,
        Level = LogLevel.Debug,
        Message = "Data function cache miss for instance {Instance}")]
    public static partial void DataFunctionCacheMiss(
        this ILogger logger,
        string instance);

    /// <summary>
    /// Logs when a cached data-function response is discarded because its fingerprint ETag
    /// no longer matches the ETag computed from the current projection.
    /// </summary>
    [LoggerMessage(
        EventId = 20412,
        Level = LogLevel.Debug,
        Message = "Data function cache invalidated for instance {Instance}: etag {CachedEtag} -> {CurrentEtag}")]
    public static partial void DataFunctionCacheInvalidated(
        this ILogger logger,
        string instance,
        string? cachedEtag,
        string currentEtag);

    /// <summary>
    /// Logs when a data-function cache operation fails; the failure degrades to a miss.
    /// </summary>
    [LoggerMessage(
        EventId = 20413,
        Level = LogLevel.Warning,
        Message = "Data function cache {Operation} failed for key {CacheKey}; treating as miss")]
    public static partial void DataFunctionCacheError(
        this ILogger logger,
        Exception exception,
        string operation,
        string cacheKey);

    /// <summary>
    /// Logs when the data fingerprint ETag matched the caller's If-None-Match and 304 was
    /// returned from the projection query — no cache access, aggregate load, extension run
    /// or response build.
    /// </summary>
    [LoggerMessage(
        EventId = 20414,
        Level = LogLevel.Debug,
        Message = "Data function ETag unchanged for instance {Instance}; returning 304 from fingerprint")]
    public static partial void DataFunctionEtagNotModified(
        this ILogger logger,
        string instance);

    /// <summary>
    /// Logs when an instance with an active SubFlow answered 304: the parent part of the composed
    /// ETag matched and the child's data function answered 304 to the child part.
    /// </summary>
    [LoggerMessage(
        EventId = 20520,
        Level = LogLevel.Debug,
        Message = "Data function ETag unchanged for instance {Instance} and its active SubFlow {SubFlowInstanceId}; returning 304")]
    public static partial void DataFunctionSubFlowEtagNotModified(
        this ILogger logger,
        string instance,
        Guid subFlowInstanceId);

    /// <summary>
    /// Logs when the data function could not read its active SubFlow child's data; the parent's data
    /// is served with an empty extensions block and no ETag.
    /// </summary>
    [LoggerMessage(
        EventId = 20521,
        Level = LogLevel.Warning,
        Message = "Data function for instance {Instance} could not read its active SubFlow {SubFlowInstanceId}: {Error}; serving without extensions and ETag")]
    public static partial void DataFunctionSubFlowReadFailed(
        this ILogger logger,
        string instance,
        Guid subFlowInstanceId,
        string? error);

    /// <summary>
    /// Logs that the reserved cancel took over a Faulted instance: unfaulted it into Busy, resolved its open
    /// incidents and closed the failed hop's open records, in one transaction (vnext#1252).
    /// </summary>
    [LoggerMessage(
        EventId = 20522,
        Level = LogLevel.Information,
        Message = "Faulted instance {InstanceId} taken over by cancel; {ResolvedIncidents} incident(s) resolved, {ClosedTransitions} open transition record(s) closed")]
    public static partial void FaultedInstanceTakenOverForCancel(
        this ILogger logger,
        Guid instanceId,
        int resolvedIncidents,
        int closedTransitions);

    /// <summary>
    /// Logs that a fault's cleanup arrived after the instance had left that fault — a retry or the reserved
    /// cancel took it over, or it faulted again — so its jobs and resource locks were left alone (vnext#1252).
    /// </summary>
    [LoggerMessage(
        EventId = 20523,
        Level = LogLevel.Information,
        Message = "Cleanup of the fault at {FaultedAt:O} skipped for instance {InstanceId}: it is no longer in that fault (status {Status})")]
    public static partial void StaleFaultCleanupSkipped(
        this ILogger logger,
        Guid instanceId,
        DateTime faultedAt,
        string status);

    /// <summary>
    /// Logs that a terminal instance raised no cleanup event: nothing was left for <c>cancel-cleanup</c> to do
    /// (no other active job, no tracked resource lock, no job armed after the hop).
    /// </summary>
    [LoggerMessage(
        EventId = 20524,
        Level = LogLevel.Debug,
        Message = "Terminal cleanup event not raised for instance {InstanceId} ({Terminal}): nothing to clean up")]
    public static partial void TerminalCleanupEventNotNeeded(
        this ILogger logger,
        Guid instanceId,
        string terminal);

    /// <summary>
    /// Logs that the active-job probe behind the terminal cleanup decision failed; the cleanup event is
    /// raised as before, so the failure costs one outbox message and nothing else.
    /// </summary>
    [LoggerMessage(
        EventId = 20525,
        Level = LogLevel.Warning,
        Message = "Active-job probe failed for terminal instance {InstanceId}; raising the cleanup event")]
    public static partial void TerminalCleanupProbeFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    #endregion

    #region Master/Schema Function Cache

    // One shared quintet serves both the master and the schema function ({Function} parameter
    // is "master" or "schema") — they share the cache service and the response body shape.

    /// <summary>
    /// Logs when a master/schema response is served from cache (fingerprint ETag validated).
    /// </summary>
    [LoggerMessage(
        EventId = 20420,
        Level = LogLevel.Debug,
        Message = "{Function} function cache hit for instance {Instance}")]
    public static partial void InstanceSchemaFunctionCacheHit(
        this ILogger logger,
        string function,
        string instance);

    /// <summary>
    /// Logs when no cached master/schema response exists for the caller scope.
    /// </summary>
    [LoggerMessage(
        EventId = 20421,
        Level = LogLevel.Debug,
        Message = "{Function} function cache miss for instance {Instance}")]
    public static partial void InstanceSchemaFunctionCacheMiss(
        this ILogger logger,
        string function,
        string instance);

    /// <summary>
    /// Logs when a cached master/schema response is discarded because its fingerprint ETag
    /// no longer matches the ETag computed from the current projection.
    /// </summary>
    [LoggerMessage(
        EventId = 20422,
        Level = LogLevel.Debug,
        Message = "{Function} function cache invalidated for instance {Instance}: etag {CachedEtag} -> {CurrentEtag}")]
    public static partial void InstanceSchemaFunctionCacheInvalidated(
        this ILogger logger,
        string function,
        string instance,
        string? cachedEtag,
        string currentEtag);

    /// <summary>
    /// Logs when a master/schema cache operation fails; the failure degrades to a miss.
    /// </summary>
    [LoggerMessage(
        EventId = 20423,
        Level = LogLevel.Warning,
        Message = "{Function} function cache {Operation} failed for key {CacheKey}; treating as miss")]
    public static partial void InstanceSchemaFunctionCacheError(
        this ILogger logger,
        Exception exception,
        string function,
        string operation,
        string cacheKey);

    /// <summary>
    /// Logs when the fingerprint ETag matched the caller's If-None-Match and 304 was returned
    /// from the projection query — no cache access, aggregate load or response build.
    /// </summary>
    [LoggerMessage(
        EventId = 20424,
        Level = LogLevel.Debug,
        Message = "{Function} function ETag unchanged for instance {Instance}; returning 304 from fingerprint")]
    public static partial void InstanceSchemaFunctionEtagNotModified(
        this ILogger logger,
        string function,
        string instance);

    /// <summary>
    /// Logs when the fast path and cache are bypassed because the instance has an active
    /// SubFlow — the master/schema response is composed from a live subflow call.
    /// </summary>
    [LoggerMessage(
        EventId = 20425,
        Level = LogLevel.Debug,
        Message = "{Function} function cache bypassed for instance {Instance}: active SubFlow requires live evaluation")]
    public static partial void InstanceSchemaFunctionCacheBypassedForSubFlow(
        this ILogger logger,
        string function,
        string instance);

    #endregion

    #region Related Instance Access

    /// <summary>
    /// Logs when a related instance (parent or correlation) was read successfully.
    /// </summary>
    [LoggerMessage(
        EventId = 20430,
        Level = LogLevel.Debug,
        Message = "Related instance resolved. Instance: {InstanceId}, Direction: {Direction}, Target: {TargetInstanceId}, Domain: {TargetDomain}, Flow: {TargetFlow}")]
    public static partial void RelatedInstanceResolved(
        this ILogger logger,
        Guid instanceId,
        string direction,
        Guid targetInstanceId,
        string targetDomain,
        string targetFlow);

    /// <summary>
    /// Logs when no related instance could be resolved (no parent, no matching correlation,
    /// or the target instance is gone). This is a normal outcome, not an error.
    /// </summary>
    [LoggerMessage(
        EventId = 20431,
        Level = LogLevel.Debug,
        Message = "Related instance not found. Instance: {InstanceId}, Direction: {Direction}, Key: {Key}")]
    public static partial void RelatedInstanceNotFound(
        this ILogger logger,
        Guid instanceId,
        string direction,
        string? key);

    /// <summary>
    /// Logs when resolving a related instance required a cross-domain read over HTTP. Logged by
    /// <see cref="BBT.Workflow.Gateway.RoutedRelatedInstanceReader"/>, which only sees the target of the
    /// dispatch (a <c>RelatedInstanceRef</c>), not the instance whose script triggered the read — hence
    /// <paramref name="targetInstanceId"/> identifies the instance being read, not the reader.
    /// </summary>
    [LoggerMessage(
        EventId = 20432,
        Level = LogLevel.Debug,
        Message = "Related instance cross-domain read. Target: {TargetInstanceId}, TargetDomain: {TargetDomain}, TargetFlow: {TargetFlow}, Count: {Count}")]
    public static partial void RelatedInstanceCrossDomainRead(
        this ILogger logger,
        Guid targetInstanceId,
        string targetDomain,
        string targetFlow,
        int count);

    /// <summary>
    /// Logs when resolving a related instance failed due to an infrastructure problem;
    /// the accessor throws after logging this.
    /// </summary>
    [LoggerMessage(
        EventId = 20433,
        Level = LogLevel.Error,
        Message = "Related instance resolution failed. Instance: {InstanceId}, Direction: {Direction}, Target: {TargetInstanceId}, TargetDomain: {TargetDomain}, TargetFlow: {TargetFlow}, Reason: {Reason}")]
    public static partial void RelatedInstanceResolutionFailed(
        this ILogger logger,
        Guid instanceId,
        string direction,
        Guid targetInstanceId,
        string targetDomain,
        string targetFlow,
        string reason);

    /// <summary>
    /// Logs when the per-ScriptContext related-instance resolution cap was hit;
    /// the accessor throws after logging this.
    /// </summary>
    [LoggerMessage(
        EventId = 20434,
        Level = LogLevel.Warning,
        Message = "Related instance resolution limit exceeded. Instance: {InstanceId}, Limit: {Limit}")]
    public static partial void RelatedInstanceResolutionLimitExceeded(
        this ILogger logger,
        Guid instanceId,
        int limit);

    /// <summary>
    /// Logs when the Application-layer related-instance reader catches an exception at the
    /// repository boundary while reading the target instance.
    /// </summary>
    [LoggerMessage(
        EventId = 20435,
        Level = LogLevel.Error,
        Message = "Related instance read failed. Target: {TargetInstanceId}, Flow: {TargetFlow}")]
    public static partial void RelatedInstanceReadFailed(
        this ILogger logger,
        Exception exception,
        Guid targetInstanceId,
        string targetFlow);

    /// <summary>
    /// Logs when resolving a batch of related instances failed due to an infrastructure problem;
    /// the accessor throws after logging this. Unlike <see cref="RelatedInstanceResolutionFailed"/>,
    /// a batch can span several domains, so every distinct target domain is named rather than one.
    /// </summary>
    [LoggerMessage(
        EventId = 20436,
        Level = LogLevel.Error,
        Message = "Related instance batch resolution failed. Instance: {InstanceId}, Count: {Count}, TargetDomains: {TargetDomains}, Reason: {Reason}")]
    public static partial void RelatedInstanceBatchResolutionFailed(
        this ILogger logger,
        Guid instanceId,
        int count,
        string targetDomains,
        string reason);

    #endregion

    #region Caller Role Provider (2044x)

    /// <summary>
    /// Logs a successful role-set fetch from an external caller-role provider. Debug: this happens at
    /// most once per request scope, but on every authorized request.
    /// </summary>
    [LoggerMessage(
        EventId = 20440,
        Level = LogLevel.Debug,
        Message = "Caller roles resolved from provider. Provider={Provider}, RoleCount={RoleCount}, ElapsedMs={ElapsedMs}")]
    public static partial void CallerRolesResolvedFromProvider(
        this ILogger logger,
        string provider,
        int roleCount,
        double elapsedMs);

    /// <summary>
    /// Logs when the provider answered that the caller holds nothing — <c>204</c>, a blank body, or an
    /// empty roles array (<paramref name="emptyReason"/>). A valid answer, not a failure, and the
    /// request continues on an empty role set; Warning because it narrows everything the caller sees.
    /// </summary>
    [LoggerMessage(
        EventId = 20441,
        Level = LogLevel.Warning,
        Message = "Caller role provider returned no operation set; evaluating with an empty role set. Provider={Provider}, EmptyReason={EmptyReason}, Subject={Subject}, Actor={Actor}, Position={Position}")]
    public static partial void CallerRoleProviderReturnedNoContent(
        this ILogger logger,
        string provider,
        string emptyReason,
        string? subject,
        string? actor,
        string? position);

    /// <summary>
    /// Logs a failed provider call — a non-success status, a timeout or a transport error
    /// (<paramref name="failureKind"/>). The request is NOT broken: it continues on an empty role set,
    /// so allowlist grants cannot match and role-bound denies refuse. This is the only record that the
    /// narrowed answer the caller got was an outage and not their real operation set.
    /// </summary>
    [LoggerMessage(
        EventId = 20442,
        Level = LogLevel.Error,
        Message = "Caller role provider call failed; evaluating with an empty role set. Provider={Provider}, FailureKind={FailureKind}, StatusCode={StatusCode}, Reason={Reason}")]
    public static partial void CallerRoleProviderCallFailed(
        this ILogger logger,
        Exception? exception,
        string provider,
        string failureKind,
        int? statusCode,
        string reason);

    /// <summary>
    /// Logs a success-status answer whose body carried no recognizable roles array. A provider defect,
    /// kept apart from <see cref="CallerRoleProviderCallFailed"/> so it is not lost among outages; the
    /// request continues on an empty role set.
    /// </summary>
    [LoggerMessage(
        EventId = 20463,
        Level = LogLevel.Error,
        Message = "Caller role provider response could not be parsed; evaluating with an empty role set. Provider={Provider}, StatusCode={StatusCode}, Reason={Reason}")]
    public static partial void CallerRoleProviderResponseUnparseable(
        this ILogger logger,
        string provider,
        int statusCode,
        string reason);

    /// <summary>
    /// Logs that no provider call was made because the request carried a <c>role</c> header, whose
    /// roles are then the caller's set. Debug: it is the normal path for every request that carries
    /// one.
    /// </summary>
    [LoggerMessage(
        EventId = 20465,
        Level = LogLevel.Debug,
        Message = "Caller roles taken from the request role header; provider not called. Provider={Provider}, RoleCount={RoleCount}")]
    public static partial void CallerRolesTakenFromRequestHeader(
        this ILogger logger,
        string provider,
        int roleCount);

    /// <summary>
    /// A master schema declares <c>x-encryption.type: "hash"</c> but the host has no usable
    /// <c>SchemaEncryption:HashSalt</c> (missing or shorter than 16 UTF-8 bytes). The value is served FULLY
    /// MASKED instead of hashed — fail closed, never in clear. Logged once per process.
    /// </summary>
    [LoggerMessage(
        EventId = 20466,
        Level = LogLevel.Warning,
        Message = "x-encryption hash rule applied without a usable SchemaEncryption:HashSalt; values are served fully masked until a salt of at least {MinSaltBytes} bytes is configured")]
    public static partial void SchemaHashSaltUnavailable(
        this ILogger logger,
        int minSaltBytes);

    /// <summary>
    /// Logs that a stored x-encryption token could not be opened (unknown key id, malformed token or failed
    /// authentication). The engine refuses to run on the instance until the key is restored; readers see the token.
    /// </summary>
    [LoggerMessage(
        EventId = 20468,
        Level = LogLevel.Error,
        Message = "x-encryption token at {Path} of instance {InstanceId} could not be decrypted (key version {KeyId}, reason {Reason})")]
    public static partial void EncryptedValueUndecryptable(
        this ILogger logger,
        Guid instanceId,
        string path,
        string keyId,
        string reason);

    /// <summary>Logs that a request tried to introduce a value carrying the reserved token prefix (never the value).</summary>
    [LoggerMessage(
        EventId = 20469,
        Level = LogLevel.Warning,
        Message = "x-encryption reserved prefix rejected at {Path} of instance {InstanceId}")]
    public static partial void EncryptedValueRejectedOnWrite(
        this ILogger logger,
        Guid instanceId,
        string path);

    /// <summary>
    /// Logs that an instance's x-encryption secret was read synchronously because its row was opened without a preload.
    /// Debug: correct, only slower — a steady stream names an entry point that should preload.
    /// </summary>
    [LoggerMessage(
        EventId = 20471,
        Level = LogLevel.Debug,
        Message = "x-encryption secret of instance {InstanceId} in schema {Schema} loaded without a preload")]
    public static partial void InstanceSecretLoadedWithoutPreload(
        this ILogger logger,
        Guid instanceId,
        string schema);

    /// <summary>Logs that the synchronous secret lookup failed; the row keeps its tokens (never plaintext).</summary>
    [LoggerMessage(
        EventId = 20472,
        Level = LogLevel.Warning,
        Message = "x-encryption secret lookup for instance {InstanceId} in schema {Schema} failed ({ErrorType}); encrypted values stay closed")]
    public static partial void InstanceSecretLookupFailed(
        this ILogger logger,
        Guid instanceId,
        string schema,
        string errorType);

    /// <summary>
    /// Logs that a correlation-tree walk stopped at its depth bound. Warning rather than Debug: the
    /// answer the caller receives is incomplete, and on a graph that cannot legitimately nest that
    /// deep it is the first symptom of a cycle.
    /// </summary>
    [LoggerMessage(
        EventId = 20473,
        Level = LogLevel.Warning,
        Message = "Correlation walk hit its depth bound and stopped. Domain={Domain}, Flow={Flow}, Instances={InstanceCount}, MaxDepth={MaxDepth}")]
    public static partial void CorrelationWalkDepthExceeded(
        this ILogger logger,
        string domain,
        string flow,
        int instanceCount,
        int maxDepth);

    /// <summary>
    /// Logs a correlation hop that could not be expanded. The branch is returned unresolved rather
    /// than failing the whole tree, so this log is the only place the cause is recorded.
    /// </summary>
    [LoggerMessage(
        EventId = 20474,
        Level = LogLevel.Warning,
        Message = "Correlation hop failed; its branch is reported unresolved. Domain={Domain}, Flow={Flow}, Instances={InstanceCount}, Reason={Reason}")]
    public static partial void CorrelationHopFailed(
        this ILogger logger,
        string domain,
        string flow,
        int instanceCount,
        string reason);

    /// <summary>
    /// Logs that a SubFlow child refused to start: its <c>history: none</c> parent requires a
    /// <c>history: none</c> child (vnext#1006). The parent faults through post-commit coordination.
    /// </summary>
    [LoggerMessage(
        EventId = 20475,
        Level = LogLevel.Warning,
        Message = "SubFlow child refused under a history-none parent. ParentInstanceId={ParentInstanceId}, ChildFlow={ChildFlow}, ChildVersion={ChildVersion}")]
    public static partial void SubFlowChildHistoryNotSuppressed(
        this ILogger logger,
        string? parentInstanceId,
        string childFlow,
        string childVersion);

    /// <summary>
    /// Logs that retry was rejected because the instance's flow runs with <c>history: none</c> (vnext#1006).
    /// </summary>
    [LoggerMessage(
        EventId = 20476,
        Level = LogLevel.Information,
        Message = "Retry rejected for history-none instance. InstanceId={InstanceId}, Flow={Flow}")]
    public static partial void InstanceRetryRejectedHistoryNone(
        this ILogger logger,
        Guid instanceId,
        string flow);

    /// <summary>
    /// Logs a data append that was merged into the in-memory buffer of a <c>history: none</c> instance
    /// instead of being persisted (vnext#1006).
    /// </summary>
    [LoggerMessage(
        EventId = 20477,
        Level = LogLevel.Debug,
        Message = "Instance data buffered in memory. InstanceId={InstanceId}, Version={Version}")]
    public static partial void InstanceDataBuffered(
        this ILogger logger,
        Guid instanceId,
        string version);

    /// <summary>
    /// Logs the single write of a <c>history: none</c> instance's buffered data (vnext#1006).
    /// </summary>
    [LoggerMessage(
        EventId = 20478,
        Level = LogLevel.Information,
        Message = "Instance data buffer flushed. InstanceId={InstanceId}, Version={Version}, Persisted={Persisted}")]
    public static partial void InstanceDataBufferFlushed(
        this ILogger logger,
        Guid instanceId,
        string? version,
        bool persisted);

    /// <summary>
    /// Logs that the persisted data head moved since the buffer was attached (for example a SubFlow
    /// output mapping wrote in between); the buffered delta is re-based onto the persisted head.
    /// </summary>
    [LoggerMessage(
        EventId = 20479,
        Level = LogLevel.Warning,
        Message = "Instance data buffer re-based onto a moved head. InstanceId={InstanceId}, BaseVersion={BaseVersion}, HeadVersion={HeadVersion}")]
    public static partial void InstanceDataBufferDrift(
        this ILogger logger,
        Guid instanceId,
        string? baseVersion,
        string? headVersion);

    /// <summary>
    /// Logs a best-effort buffer flush that failed on the fault path. The fault still proceeds; the
    /// buffered data is lost (accepted for <c>history: none</c>, vnext#1006).
    /// </summary>
    [LoggerMessage(
        EventId = 20480,
        Level = LogLevel.Error,
        Message = "Instance data buffer flush failed on the fault path; the fault proceeds without it. InstanceId={InstanceId}")]
    public static partial void InstanceDataBufferFlushFailed(
        this ILogger logger,
        Exception exception,
        Guid instanceId);

    /// <summary>
    /// Logs that a <c>history: none</c> stage came to rest at a non-Finish state and is faulted (vnext#1006).
    /// </summary>
    [LoggerMessage(
        EventId = 20481,
        Level = LogLevel.Warning,
        Message = "History-none stage rested at a non-Finish state; faulting. InstanceId={InstanceId}, Flow={Flow}, State={State}")]
    public static partial void HistoryNoneStageFaulted(
        this ILogger logger,
        Guid instanceId,
        string flow,
        string state);
    /// Logs a scheduler tick arriving at the schedule endpoint. One line per tick per replica, so an
    /// N-replica deployment logs N of these for the same InstanceKey — that repetition is the signal
    /// that cross-replica collapsing is doing its job.
    /// </summary>
    [LoggerMessage(
        EventId = 20496,
        Level = LogLevel.Information,
        Message = "Scheduled start received. Domain={Domain}, Flow={Flow}, ScheduleId={ScheduleId}, InstanceKey={InstanceKey}")]
    public static partial void ScheduledStartReceived(
        this ILogger logger,
        string domain,
        string flow,
        string? scheduleId,
        string instanceKey);

    /// <summary>
    /// Logs a scheduled start whose tick header was absent or unparsable. The start still proceeds,
    /// but the instance key falls back to this runtime's own clock, which only collapses calls landing
    /// in the same second rather than calls belonging to the same tick.
    /// </summary>
    [LoggerMessage(
        EventId = 20497,
        Level = LogLevel.Warning,
        Message = "Scheduled start has no usable tick header; key derived from the local clock. Domain={Domain}, Flow={Flow}, ScheduleId={ScheduleId}")]
    public static partial void ScheduledStartTickHeaderMissing(
        this ILogger logger,
        string domain,
        string flow,
        string? scheduleId);

    /// <summary>
    /// Logs a scheduled start rejected because the component targets a runtime serving another domain.
    /// A permanent misconfiguration: nothing retries a cron tick, so this recurs every tick until the
    /// component is fixed.
    /// </summary>
    [LoggerMessage(
        EventId = 20498,
        Level = LogLevel.Error,
        Message = "Scheduled start rejected: domain mismatch. Domain={Domain}, Flow={Flow}, Reason={Reason}")]
    public static partial void ScheduledStartDomainMismatch(
        this ILogger logger,
        string domain,
        string flow,
        string reason);

    /// <summary>
    /// Logs a scheduled start that the command service refused (schema validation, policy, or a
    /// workflow that does not exist). The tick is lost — Dapr's cron binding discards the response and
    /// never redelivers.
    /// </summary>
    [LoggerMessage(
        EventId = 20499,
        Level = LogLevel.Error,
        Message = "Scheduled start failed. Domain={Domain}, Flow={Flow}, InstanceKey={InstanceKey}, Reason={Reason}")]
    public static partial void ScheduledStartFailed(
        this ILogger logger,
        string domain,
        string flow,
        string instanceKey,
        string reason);
    /// <summary>
    /// Logs that no provider call was made because the caller carried neither <c>act_sub</c> nor
    /// <c>client_id</c>. Debug: anonymous and device tokens are ordinary traffic, and a Warning on
    /// every one of their requests would bury the answers that matter.
    /// </summary>
    [LoggerMessage(
        EventId = 20464,
        Level = LogLevel.Debug,
        Message = "Caller role provider not called: no act_sub or client_id; evaluating with an empty role set. Provider={Provider}, Subject={Subject}")]
    public static partial void CallerRoleProviderCallSkippedNoIdentity(
        this ILogger logger,
        string provider,
        string? subject);

    /// <summary>
    /// Logs when a surface was served the memoized role set instead of triggering a second provider
    /// call. Useful to confirm the one-call-per-request guarantee holds under concurrent fan-out.
    /// </summary>
    [LoggerMessage(
        EventId = 20443,
        Level = LogLevel.Debug,
        Message = "Caller roles served from request-scope memo. Provider={Provider}, RoleCount={RoleCount}")]
    public static partial void CallerRolesServedFromRequestScopeMemo(
        this ILogger logger,
        string provider,
        int roleCount);

    /// <summary>
    /// Logs when a rule-based schema or view selection read the caller's roles and the provider could not
    /// answer; the selection fails with <c>Authorization:110006</c>. Role values are never logged.
    /// </summary>
    [LoggerMessage(
        EventId = 20519,
        Level = LogLevel.Warning,
        Message = "Caller roles could not be resolved for a rule-based selection; the selection fails. FailureKind={FailureKind}")]
    public static partial void CallerRolesUnavailableForSelection(
        this ILogger logger,
        string? failureKind);

    /// <summary>
    /// Logs when the long-poll ownership gate could not establish the caller's roles and therefore
    /// declined to arm the pause. The transition continues normally; nothing faults. Only a provider
    /// that fails reaches it — morph-idm's failures arrive as an empty set and are logged as 20442/20463.
    /// </summary>
    [LoggerMessage(
        EventId = 20444,
        Level = LogLevel.Warning,
        Message = "Long-poll ownership undetermined: caller roles unresolved. InstanceId={InstanceId}, State={StateKey}")]
    public static partial void LongPollOwnershipUndeterminedRoles(
        this ILogger logger,
        Guid instanceId,
        string stateKey);

    /// <summary>
    /// Logs when the stored <c>EffectiveStatus</c> projection disagrees with the status the live
    /// subflow descent just produced for the same instance.
    /// </summary>
    /// <remarks>
    /// The drift detector. Both values are already in hand on the full-build path, so this costs no
    /// query; it exists to measure whether the projection is trustworthy enough to be SERVED (which
    /// would remove the live descent from the read path) before anyone decides that it is. Drift is
    /// not an error today: the response carries the live value, and the projection's only job is to
    /// move the ETag.
    /// </remarks>
    [LoggerMessage(
        EventId = 20445,
        Level = LogLevel.Warning,
        Message = "Effective-status drift for instance {InstanceId}: projection={Projected}, live={Live}")]
    public static partial void EffectiveStatusDrift(
        this ILogger logger,
        Guid instanceId,
        string projected,
        string live);

    #endregion

    #region Human Task Function

    /// <summary>
    /// Logs when a whole workflow's contribution to the human-task list is discarded because its
    /// definition would not resolve. Every instance waiting in that workflow disappears from the
    /// list, so this is the widest silent drop on the path.
    /// </summary>
    [LoggerMessage(
        EventId = 20459,
        Level = LogLevel.Warning,
        Message = "Human task {InstanceId} dropped: state {State} of flow {Flow} in domain {Domain} "
                  + "declares no queryRoles, and neither does its workflow root. The task list fails "
                  + "closed rather than publishing it to every caller — author queryRoles on the state "
                  + "or the workflow to make it visible")]
    public static partial void HumanTaskQueryRolesUndeclared(
        this ILogger logger,
        Guid instanceId,
        string flow,
        string state,
        string domain);

    [LoggerMessage(
        EventId = 20458,
        Level = LogLevel.Warning,
        Message = "Human-task scan skipped flow {Flow}: its key is not a plain SQL identifier, so it "
                  + "cannot be embedded in the cross-schema scan statement")]
    public static partial void HumanTaskScanSkippedFlowKey(
        this ILogger logger,
        string flow);

    [LoggerMessage(
        EventId = 20450,
        Level = LogLevel.Warning,
        Message = "Human-task list dropped workflow {Flow} in domain {Domain}: its definition did not resolve")]
    public static partial void HumanTaskWorkflowDropped(
        this ILogger logger,
        string flow,
        string domain);

    /// <summary>
    /// Logs when an instance leaves the human-task list because its own current state is absent
    /// from the resolved workflow definition.
    /// </summary>
    [LoggerMessage(
        EventId = 20451,
        Level = LogLevel.Warning,
        Message = "Human-task list dropped instance {InstanceId}: state {StateKey} is not in workflow {Flow}")]
    public static partial void HumanTaskStateUnresolved(
        this ILogger logger,
        Guid instanceId,
        string stateKey,
        string flow);

    /// <summary>
    /// Logs when an instance leaves the human-task list because its active subflow's definition or
    /// state could not be resolved — the case a cross-domain child used to hit silently.
    /// </summary>
    [LoggerMessage(
        EventId = 20452,
        Level = LogLevel.Warning,
        Message = "Human-task list dropped instance {InstanceId}: subflow {SubFlow} (domain {SubFlowDomain}, version {SubFlowVersion}) did not resolve")]
    public static partial void HumanTaskSubflowUnresolved(
        this ILogger logger,
        Guid instanceId,
        string subFlow,
        string subFlowDomain,
        string? subFlowVersion);

    /// <summary>
    /// Logs when an instance's resolved state offers no user transition at all, so there is nothing
    /// for any caller to act on. Expected for some states — Debug, not Warning.
    /// </summary>
    [LoggerMessage(
        EventId = 20453,
        Level = LogLevel.Debug,
        Message = "Human-task list skipped instance {InstanceId}: state {StateKey} offers no user transition")]
    public static partial void HumanTaskNoUserTransitions(
        this ILogger logger,
        Guid instanceId,
        string stateKey);

    /// <summary>
    /// Logs when the human-task list was cut by a per-schema limit or by the merged result cap.
    /// The response carries a truncation header; this records which bound bit and by how much.
    /// </summary>
    [LoggerMessage(
        EventId = 20454,
        Level = LogLevel.Warning,
        Message = "Human-task list truncated in domain {Domain}: {Bound} bound hit, {Returned} of {Selected} rows returned")]
    public static partial void HumanTaskResultTruncated(
        this ILogger logger,
        string domain,
        string bound,
        int returned,
        int selected);

    /// <summary>
    /// Logs when a human-task descent hit its depth bound. The instances are reported unresolved
    /// rather than as "nothing to do", because the two are not the same answer.
    /// </summary>
    [LoggerMessage(
        EventId = 20455,
        Level = LogLevel.Warning,
        Message = "Human-task descent stopped at the depth bound in domain {Domain}, flow {Flow}: {Count} instance(s) left unresolved")]
    public static partial void HumanTaskDescentDepthExceeded(
        this ILogger logger,
        string domain,
        string flow,
        int count);

    /// <summary>
    /// Logs when one hop of a human-task descent failed — typically an unreachable partner domain.
    /// Only that hop's instances are lost; the rest of the list still answers.
    /// </summary>
    [LoggerMessage(
        EventId = 20456,
        Level = LogLevel.Warning,
        Message = "Human-task descent hop to domain {Domain}, flow {Flow} failed: {Reason}")]
    public static partial void HumanTaskDescentHopFailed(
        this ILogger logger,
        string domain,
        string flow,
        string reason);

    /// <summary>
    /// Logs a human-task response-cache failure. Always a miss, never a failed request — a broken
    /// cache must degrade to the work it was avoiding, not to an error.
    /// </summary>
    [LoggerMessage(
        EventId = 20457,
        Level = LogLevel.Warning,
        Message = "Human task function cache {Operation} failed for key {CacheKey}; treating as miss")]
    public static partial void HumanTaskFunctionCacheError(
        this ILogger logger,
        Exception exception,
        string operation,
        string cacheKey);

    #endregion

    #region Instance Query Filtering

    /// <summary>
    /// Logs when an instance-query parameter was rejected by the boundary validator and the query
    /// was never executed. One entry per validation error.
    /// </summary>
    [LoggerMessage(
        EventId = 20460,
        Level = LogLevel.Warning,
        Message = "Instance query rejected. Domain: {Domain}, Workflow: {Workflow}, Parameter: {Parameter}, Code: {ErrorCode}, Reason: {Reason}")]
    public static partial void InstanceQueryParameterRejected(
        this ILogger logger,
        string domain,
        string workflow,
        string parameter,
        string errorCode,
        string reason);

    /// <summary>
    /// Logs when a filter that passed boundary validation still failed while being compiled into
    /// SQL. This means the validator's whitelist and the SQL builder's whitelist have drifted —
    /// the caller sees an error either way, but the drift is a defect worth investigating.
    /// </summary>
    [LoggerMessage(
        EventId = 20461,
        Level = LogLevel.Error,
        Message = "Instance filter compilation failed after passing validation. Domain: {Domain}, Workflow: {Workflow}")]
    public static partial void InstanceFilterCompilationFailed(
        this ILogger logger,
        Exception exception,
        string domain,
        string workflow);

    /// <summary>
    /// Logs when a workflow task's authored filter was rejected. Unlike a client-supplied filter,
    /// this is a definition defect: the task fails so the error boundary can act on it, rather than
    /// loading every instance of the target workflow into instance data.
    /// </summary>
    [LoggerMessage(
        EventId = 20462,
        Level = LogLevel.Warning,
        Message = "Task filter rejected. TaskKey: {TaskKey}, TargetDomain: {TargetDomain}, TargetFlow: {TargetFlow}, Code: {ErrorCode}, Reason: {Reason}")]
    public static partial void InstanceTaskFilterRejected(
        this ILogger logger,
        string taskKey,
        string targetDomain,
        string targetFlow,
        string errorCode,
        string reason);

    #endregion

    #region Multi-Channel Notification

    /// <summary>
    /// Logs when a notification channel message is successfully dispatched to a Dapr binding.
    /// </summary>
    [LoggerMessage(
        EventId = 10161,
        Level = LogLevel.Information,
        Message = "Notification channel dispatched. TaskKey={TaskKey}, Channel={Channel}, BindingName={BindingName}, InstanceId={InstanceId}")]
    public static partial void NotificationChannelDispatched(
        this ILogger logger,
        string taskKey,
        string channel,
        string bindingName,
        Guid instanceId);

    /// <summary>
    /// Logs when a notification channel is skipped because the mapping returned null.
    /// </summary>
    [LoggerMessage(
        EventId = 10162,
        Level = LogLevel.Debug,
        Message = "Notification channel skipped (mapping returned null). TaskKey={TaskKey}, Channel={Channel}, InstanceId={InstanceId}")]
    public static partial void NotificationChannelSkipped(
        this ILogger logger,
        string taskKey,
        string channel,
        Guid instanceId);

    /// <summary>
    /// Logs when a notification channel dispatch fails (other channels continue).
    /// </summary>
    [LoggerMessage(
        EventId = 10163,
        Level = LogLevel.Warning,
        Message = "Notification channel failed. TaskKey={TaskKey}, Channel={Channel}, InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void NotificationChannelFailed(
        this ILogger logger,
        string taskKey,
        string channel,
        Guid instanceId,
        string errorMessage);

    /// <summary>
    /// Logs the summary when multi-channel notification dispatch completes.
    /// </summary>
    [LoggerMessage(
        EventId = 10164,
        Level = LogLevel.Information,
        Message = "Notification multi-channel completed. TaskKey={TaskKey}, InstanceId={InstanceId}, Dispatched={DispatchedCount}, Skipped={SkippedCount}, Failed={FailedCount}")]
    public static partial void NotificationMultiChannelCompleted(
        this ILogger logger,
        string taskKey,
        Guid instanceId,
        int dispatchedCount,
        int skippedCount,
        int failedCount);

    /// <summary>
    /// Logs when a state-level notification job is scheduled after the pipeline settles.
    /// </summary>
    [LoggerMessage(
        EventId = 10165,
        Level = LogLevel.Information,
        Message = "State notification scheduled. InstanceId={InstanceId}, State={StateKey}")]
    public static partial void StateNotificationScheduled(
        this ILogger logger,
        Guid instanceId,
        string stateKey);

    /// <summary>
    /// Logs when a state-level notification is successfully dispatched to the state Dapr binding.
    /// </summary>
    [LoggerMessage(
        EventId = 10166,
        Level = LogLevel.Information,
        Message = "State notification dispatched. InstanceId={InstanceId}, BindingName={BindingName}")]
    public static partial void StateNotificationDispatched(
        this ILogger logger,
        Guid instanceId,
        string bindingName);

    /// <summary>
    /// Logs when a state-notify job runs but no notification entry is dispatched
    /// (no state entries on the state, or none matched its rule).
    /// </summary>
    [LoggerMessage(
        EventId = 10167,
        Level = LogLevel.Debug,
        Message = "State notification skipped. InstanceId={InstanceId}, State={StateKey}, Reason={Reason}")]
    public static partial void StateNotificationSkipped(
        this ILogger logger,
        Guid instanceId,
        string stateKey,
        string reason);

    /// <summary>
    /// Logs when a state-level notification dispatch fails.
    /// </summary>
    [LoggerMessage(
        EventId = 10168,
        Level = LogLevel.Warning,
        Message = "State notification failed. InstanceId={InstanceId}, Error={ErrorMessage}")]
    public static partial void StateNotificationFailed(
        this ILogger logger,
        Guid instanceId,
        string errorMessage);

    #endregion
  
    #region File Offload (x-storage, 2049x)

    /// <summary>Logs that an inline file was written to its binding and replaced by a handle. Content is never logged.</summary>
    [LoggerMessage(
        EventId = 20490,
        Level = LogLevel.Information,
        Message = "File offloaded: instance {InstanceId}, path {Path}, component {Component}, file {File}, size {Size}")]
    public static partial void FileOffloaded(
        this ILogger logger,
        Guid instanceId,
        string path,
        string component,
        string file,
        long size);

    /// <summary>Logs that the file binding failed an operation.</summary>
    [LoggerMessage(
        EventId = 20491,
        Level = LogLevel.Warning,
        Message = "File store {Component} failed ({Operation}) for instance {InstanceId}")]
    public static partial void FileStoreFailed(
        this ILogger logger,
        Exception ex,
        string component,
        string operation,
        Guid instanceId);

    /// <summary>Logs that a malformed or foreign file reference was rejected on write.</summary>
    [LoggerMessage(
        EventId = 20492,
        Level = LogLevel.Warning,
        Message = "File reference rejected: instance {InstanceId}, path {Path}, reason {Reason}")]
    public static partial void FileReferenceRejected(
        this ILogger logger,
        Guid instanceId,
        string path,
        string reason);

    /// <summary>Logs a file read through the file function.</summary>
    [LoggerMessage(
        EventId = 20493,
        Level = LogLevel.Information,
        Message = "File read: domain {Domain}, flow {Flow}, instance {InstanceId}, file {File}, authorized {Authorized}")]
    public static partial void FileRead(
        this ILogger logger,
        string domain,
        string flow,
        string instanceId,
        string file,
        bool authorized);

    /// <summary>Logs that the master schema could not be loaded, so the flow's x-storage paths are unknown.</summary>
    [LoggerMessage(
        EventId = 20494,
        Level = LogLevel.Warning,
        Message = "File storage fields unavailable: master schema {SchemaKey} of flow {Flow} could not be loaded ({Reason})")]
    public static partial void FileSchemaUnavailable(
        this ILogger logger,
        string schemaKey,
        string flow,
        string reason);

    /// <summary>Logs that a stored file handle failed validation (GUID file id, allowed component) and was not served.</summary>
    [LoggerMessage(
        EventId = 20495,
        Level = LogLevel.Warning,
        Message = "Stored file handle rejected on read: instance {InstanceId}, path {Path}, component {Component}")]
    public static partial void FileHandleRejectedOnRead(
        this ILogger logger,
        Guid instanceId,
        string path,
        string component);

    /// <summary>
    /// Logs that an x-storage object was stored inside an HTTP/1.1 chunked frame (an upload a Dapr binding framed, kept
    /// as is by a store that does not decode it) and the decoded payload, which matches the handle, was served instead.
    /// The 2049x block is full; file events continue above the 205xx block.
    /// </summary>
    [LoggerMessage(
        EventId = 20512,
        Level = LogLevel.Warning,
        Message = "File {File} in {Component} of instance {InstanceId} is stored in a chunked frame ({StoredLength} bytes for {Size}); the decoded payload matches its handle and is served")]
    public static partial void FileRecoveredFromChunkedFrame(
        this ILogger logger,
        Guid instanceId,
        string component,
        string file,
        long storedLength,
        long size);

    /// <summary>Logs that the bytes read from the store do not match the handle (size or sha256); they are not served.</summary>
    [LoggerMessage(
        EventId = 20513,
        Level = LogLevel.Error,
        Message = "File {File} in {Component} of instance {InstanceId} does not match its handle: stored {StoredLength} bytes, handle {Size} bytes / eTag {ETag}; the read is refused")]
    public static partial void FileIntegrityMismatch(
        this ILogger logger,
        Guid instanceId,
        string component,
        string file,
        long storedLength,
        long size,
        string eTag);

    /// <summary>Logs a streamed upload stored and staged for a start or transition. Content is never logged.</summary>
    [LoggerMessage(
        EventId = 20515,
        Level = LogLevel.Information,
        Message = "File uploaded: flow {Flow}, path {Path}, component {Component}, file {File}, size {Size}")]
    public static partial void FileUploaded(
        this ILogger logger,
        string flow,
        string path,
        string component,
        string file,
        long size);

    /// <summary>Logs a streamed upload refused before anything was stored.</summary>
    [LoggerMessage(
        EventId = 20516,
        Level = LogLevel.Warning,
        Message = "File upload rejected: flow {Flow}, path {Path}, reason {Reason}")]
    public static partial void FileUploadRejected(
        this ILogger logger,
        string flow,
        string path,
        string reason);

    /// <summary>Logs a staged upload claimed by an instance: it became that instance's handle.</summary>
    [LoggerMessage(
        EventId = 20517,
        Level = LogLevel.Information,
        Message = "Uploaded file claimed: instance {InstanceId}, path {Path}, component {Component}, file {File}")]
    public static partial void FileUploadClaimed(
        this ILogger logger,
        Guid instanceId,
        string path,
        string component,
        string file);

    /// <summary>Logs a file a script stored with PutFileAsync. Content is never logged.</summary>
    [LoggerMessage(
        EventId = 20518,
        Level = LogLevel.Information,
        Message = "File written by script: domain {Domain}, flow {Flow}, instance {Instance}, component {Component}, file {File}, size {Size}")]
    public static partial void FileWrittenByScript(
        this ILogger logger,
        string domain,
        string flow,
        string instance,
        string component,
        string file,
        long size);

    #endregion

    #region Flow Version Policy (205xx)

    /// <summary>Logs that a flow version request was resolved through the version policy (default version / ceiling).</summary>
    [LoggerMessage(
        EventId = 20500,
        Level = LogLevel.Debug,
        Message = "Flow version resolved by policy: {Domain}/{Flow} requested {Requested}, pointer {Pointer}, resolved {Resolved} ({Source})")]
    public static partial void FlowVersionResolvedByPolicy(
        this ILogger logger,
        string domain,
        string flow,
        string requested,
        string? pointer,
        string resolved,
        string source);

    /// <summary>Logs that a flow's registered default version does not resolve to a published version.</summary>
    [LoggerMessage(
        EventId = 20501,
        Level = LogLevel.Warning,
        Message = "Flow default version is invalid: {Domain}/{Flow} pointer {Pointer}")]
    public static partial void FlowDefaultVersionInvalid(
        this ILogger logger,
        string domain,
        string flow,
        string pointer);

    /// <summary>Logs that the version registry could not be read; the resolution fails instead of falling back to latest.</summary>
    [LoggerMessage(
        EventId = 20502,
        Level = LogLevel.Warning,
        Message = "Version registry read failed: {Domain}/{Flow} ({ErrorCode})")]
    public static partial void VersionRegistryReadFailed(
        this ILogger logger,
        string domain,
        string flow,
        string errorCode,
        Exception? exception);

    /// <summary>Logs that a flow's cached version registry entry was invalidated.</summary>
    [LoggerMessage(
        EventId = 20503,
        Level = LogLevel.Information,
        Message = "Version registry invalidated: {Domain}/{Flow}")]
    public static partial void VersionRegistryInvalidated(
        this ILogger logger,
        string domain,
        string flow);

    /// <summary>Logs that the post-commit generation bump failed; the registry data is already committed, so the request is not failed.</summary>
    [LoggerMessage(
        EventId = 20504,
        Level = LogLevel.Warning,
        Message = "Version registry invalidation failed: {Domain}/{Flow} ({Reason})")]
    public static partial void VersionRegistryInvalidationFailed(
        this ILogger logger,
        string domain,
        string flow,
        string reason,
        Exception? exception);

    #endregion

    #region Row Security (205xx)

    // 20505-20509: the row-security read path (vnext#1107). Parameters are names, rule indexes, error codes
    // and coarse kinds only — never a parameter, header or identity value and never exception text.

    /// <summary>Logs the row-security decision of one read (only for a flow that declares <c>rowSecurity</c>).</summary>
    [LoggerMessage(
        EventId = 20505,
        Level = LogLevel.Information,
        Message = "Row security applied: {Domain}/{Flow}@{FlowVersion} {Surface} outcome={Outcome} matchedRules=[{MatchedRules}]")]
    public static partial void RowSecurityApplied(
        this ILogger logger,
        string domain,
        string flow,
        string? flowVersion,
        string surface,
        string outcome,
        string matchedRules);

    /// <summary>Logs that a single-instance GET found the instance outside the caller's row predicate (answered as not found).</summary>
    [LoggerMessage(
        EventId = 20506,
        Level = LogLevel.Information,
        Message = "Row security excluded instance: {Domain}/{Flow} {InstanceId}")]
    public static partial void RowSecurityInstanceExcluded(
        this ILogger logger,
        string domain,
        string flow,
        string instanceId);

    /// <summary>Logs that an applicable row-security rule contributed nothing to the read (fail-closed).</summary>
    [LoggerMessage(
        EventId = 20507,
        Level = LogLevel.Warning,
        Message = "Row security rule dropped: {Domain}/{Flow} rule={RuleIndex} reason={Reason} parameters=[{ParameterNames}]")]
    public static partial void RowSecurityRuleDropped(
        this ILogger logger,
        string domain,
        string flow,
        int ruleIndex,
        string reason,
        string parameterNames);

    /// <summary>Logs that the caller's role resolution failed, so the read returns no rows.</summary>
    [LoggerMessage(
        EventId = 20508,
        Level = LogLevel.Warning,
        Message = "Row security denied, role resolution failed: {Domain}/{Flow} kind={FailureKind}")]
    public static partial void RowSecurityDeniedRoleResolutionFailed(
        this ILogger logger,
        string domain,
        string flow,
        string failureKind);

    /// <summary>Logs that the flow definition carrying the rule set could not be loaded, so the read is denied.</summary>
    [LoggerMessage(
        EventId = 20509,
        Level = LogLevel.Warning,
        Message = "Row security rule set unavailable, read denied: {Domain}/{Flow} ({ErrorCode})")]
    public static partial void RowSecurityRuleSetUnavailable(
        this ILogger logger,
        string domain,
        string flow,
        string errorCode);

    /// <summary>
    /// Logs that a flow declaring <c>rowSecurity</c> was published while its master schema could not be
    /// resolved: the schema-aware publish checks were skipped (RS-W0) and protected-path rules are dropped
    /// at read time instead.
    /// </summary>
    [LoggerMessage(
        EventId = 20510,
        Level = LogLevel.Warning,
        Message = "Row security schema checks skipped at publish: {ComponentKey} (schema {SchemaKey} not resolvable)")]
    public static partial void RowSecurityPublishSchemaChecksSkipped(
        this ILogger logger,
        string componentKey,
        string schemaKey);

    /// <summary>
    /// Logs that a flow declaring <c>rowSecurity</c> has a SubFlow state whose child instances do not
    /// inherit the parent's row security (RS-W7).
    /// </summary>
    [LoggerMessage(
        EventId = 20511,
        Level = LogLevel.Information,
        Message = "Row security is not inherited by SubFlow children: {ComponentKey} state {StateKey}")]
    public static partial void RowSecuritySubFlowNotInherited(
        this ILogger logger,
        string componentKey,
        string stateKey);

    #endregion

    #region Server Configuration

    /// <summary>
    /// Logs the configured Kestrel request header limits at startup.
    /// </summary>
    [LoggerMessage(
        EventId = 60001,
        Level = LogLevel.Information,
        Message = "Kestrel limits configured: MaxRequestHeadersTotalSize={MaxRequestHeadersTotalSize}, MaxRequestHeaderCount={MaxRequestHeaderCount}")]
    public static partial void KestrelLimitsConfigured(
        this ILogger logger,
        int maxRequestHeadersTotalSize,
        int maxRequestHeaderCount);

    #endregion

    #region Scripting Helpers (sandbox)

    /// <summary>
    /// Logs that a referenced helper set was compiled and loaded for a mapping.
    /// </summary>
    [LoggerMessage(
        EventId = 60010,
        Level = LogLevel.Information,
        Message = "Helper set built for mapping: {HelperCount} helper(s) [{HelperKeys}], namespaces=[{Namespaces}]")]
    public static partial void ScriptHelperSetBuilt(
        this ILogger logger,
        int helperCount,
        string helperKeys,
        string namespaces);

    /// <summary>
    /// Logs that a referenced helper set was served from the registry cache (no recompile).
    /// </summary>
    [LoggerMessage(
        EventId = 60011,
        Level = LogLevel.Debug,
        Message = "Helper set served from cache: {HelperCount} helper(s) [{HelperKeys}]")]
    public static partial void ScriptHelperSetCacheHit(
        this ILogger logger,
        int helperCount,
        string helperKeys);

    /// <summary>
    /// Logs that a mapping referenced a helper component that could not be resolved from the store.
    /// </summary>
    [LoggerMessage(
        EventId = 60012,
        Level = LogLevel.Error,
        Message = "Helper component could not be resolved: domain={Domain}, flow={Flow}, key={Key}, version={Version}")]
    public static partial void ScriptHelperReferenceUnresolved(
        this ILogger logger,
        string domain,
        string flow,
        string key,
        string version);

    /// <summary>
    /// Logs that a mapping referenced helpers while the custom-script-helpers feature is disabled.
    /// </summary>
    [LoggerMessage(
        EventId = 60013,
        Level = LogLevel.Error,
        Message = "Mapping references helpers but the custom-script-helpers feature is disabled (Scripting:Helpers:Enabled=false)")]
    public static partial void ScriptHelpersDisabled(
        this ILogger logger);

    /// <summary>
    /// Logs that a script failed the sandbox / compilation gate.
    /// </summary>
    [LoggerMessage(
        EventId = 60014,
        Level = LogLevel.Error,
        Message = "Script compilation rejected by sandbox: {Reason}")]
    public static partial void ScriptSandboxViolation(
        this ILogger logger,
        string reason);

    /// <summary>
    /// Logs that the startup script-engine warmup finished: Roslyn assemblies are loaded, the
    /// compiler pipeline is JIT'd and the default reference set is materialized, so the first real
    /// mapping compile no longer pays that one-time cost.
    /// </summary>
    [LoggerMessage(
        EventId = 60015,
        Level = LogLevel.Information,
        Message = "Script engine warmup compiled the probe script in {DurationMs} ms")]
    public static partial void ScriptEngineWarmupCompleted(
        this ILogger logger,
        long durationMs);

    /// <summary>
    /// Logs that the startup script-engine warmup failed. Non-fatal by design: the first real
    /// compile simply pays the cold cost the warmup would have absorbed.
    /// </summary>
    [LoggerMessage(
        EventId = 60016,
        Level = LogLevel.Warning,
        Message = "Script engine warmup failed; the first real compile pays the cold cost")]
    public static partial void ScriptEngineWarmupFailed(
        this ILogger logger,
        Exception exception);

    // 60017–60018 are taken by BBT.Workflow.Modules.Scripting's ScriptPluginLogs (plugin load
    // failures); that module cannot reference this file. The next id in this block is 60019.

    #endregion

    #region Function Contract (800xx)

    /// <summary>
    /// Logs when a request is rejected because the function does not declare support for its HTTP verb.
    /// </summary>
    [LoggerMessage(
        EventId = 80001,
        Level = LogLevel.Warning,
        Message = "Function {FunctionKey} rejected HTTP {HttpMethod}; declared verbs: {AllowedVerbs}")]
    public static partial void FunctionVerbRejected(
        this ILogger logger,
        string functionKey,
        string httpMethod,
        string allowedVerbs);

    /// <summary>
    /// Logs when a request body fails validation against the function's declared input schema.
    /// </summary>
    [LoggerMessage(
        EventId = 80002,
        Level = LogLevel.Warning,
        Message = "Function {FunctionKey} input schema validation failed against {SchemaKey}")]
    public static partial void FunctionInputSchemaValidationFailed(
        this ILogger logger,
        string functionKey,
        string schemaKey);

    /// <summary>
    /// Logs when a function declares a rule-based input schema and no entry matched the request, so the
    /// request is rejected.
    /// </summary>
    [LoggerMessage(
        EventId = 80009,
        Level = LogLevel.Warning,
        Message = "Function {FunctionKey} input schema has no entry matching the request; request rejected")]
    public static partial void FunctionInputSchemaNotMatched(
        this ILogger logger,
        string functionKey);

    /// <summary>
    /// Logs when a rule on a function contract entry could not be evaluated. The entry is skipped and
    /// evaluation continues with the next one, mirroring state/transition view rule handling.
    /// </summary>
    [LoggerMessage(
        EventId = 80004,
        Level = LogLevel.Warning,
        Message = "Function {FunctionKey} contract rule evaluation failed for slot {Slot} entry {ReferenceKey}: {ErrorMessage}. Skipping entry.")]
    public static partial void FunctionContractRuleEvaluationFailed(
        this ILogger logger,
        string functionKey,
        string slot,
        string referenceKey,
        string errorMessage);

    /// <summary>
    /// Logs when a function reference declared on a workflow cannot be resolved while building the
    /// state response. The entry is omitted from the response's function list; polling continues.
    /// </summary>
    [LoggerMessage(
        EventId = 80005,
        Level = LogLevel.Warning,
        Message = "Workflow {WorkflowKey} declares function {FunctionKey} but its component could not be resolved: {ErrorMessage}. Omitting it from the state response.")]
    public static partial void WorkflowFunctionReferenceUnresolved(
        this ILogger logger,
        string workflowKey,
        string functionKey,
        string errorMessage);

    /// <summary>
    /// Logs when the best-effort function-execution journal write fails (vnext-client-sdk-core#60,
    /// item C1). The metrics row is dropped; the function's own response is unaffected.
    /// </summary>
    [LoggerMessage(
        EventId = 80006,
        Level = LogLevel.Error,
        Message = "Failed to journal execution of function {FunctionKey} (domain {Domain}); the metrics row was dropped.")]
    public static partial void FunctionExecutionJournalWriteFailed(
        this ILogger logger,
        Exception exception,
        string functionKey,
        string domain);

    /// <summary>
    /// Logs when the background journal writer fails to persist a batch of execution rows
    /// (vnext-client-sdk-core#60). The whole batch is dropped; the writer loop keeps running so a
    /// transient DB fault never stops journaling. Best-effort: the recorded functions are unaffected.
    /// </summary>
    [LoggerMessage(
        EventId = 80007,
        Level = LogLevel.Error,
        Message = "Failed to flush a batch of {BatchSize} function-execution rows; the batch was dropped.")]
    public static partial void FunctionExecutionJournalBatchWriteFailed(
        this ILogger logger,
        Exception exception,
        int batchSize);

    /// <summary>
    /// Logs when the bounded journal queue was full and execution records were dropped
    /// (vnext-client-sdk-core#60). Journaling is best-effort by design — under sustained load the
    /// runtime sheds telemetry rows rather than slowing the functions it records. Reported by the
    /// writer, off the hot path, as a running total so drops are visible without per-record logging.
    /// </summary>
    [LoggerMessage(
        EventId = 80008,
        Level = LogLevel.Warning,
        Message = "Function-execution journal dropped {DroppedDelta} record(s) (queue full); {DroppedTotal} dropped since start.")]
    public static partial void FunctionExecutionJournalRecordsDropped(
        this ILogger logger,
        long droppedDelta,
        long droppedTotal);

    #endregion

    #region Component Cache

    /// <summary>
    /// Logs when a component's generation token is replaced, making every prior resolution entry for
    /// that component unreachable.
    /// </summary>
    [LoggerMessage(
        EventId = 70001,
        Level = LogLevel.Debug,
        Message = "Component cache generation bumped for {ComponentType} {Domain}/{Key} (token {Token})")]
    public static partial void ComponentCacheGenerationBumped(
        this ILogger logger,
        string componentType,
        string domain,
        string key,
        string token);

    /// <summary>
    /// Logs when writing a new generation token failed but the token was successfully removed instead.
    /// An absent token forces the next reader to bootstrap a fresh one, so invalidation still holds.
    /// </summary>
    [LoggerMessage(
        EventId = 70002,
        Level = LogLevel.Warning,
        Message = "Component cache generation write failed for {ComponentType} {Domain}/{Key}; removed the token instead, invalidation still applies")]
    public static partial void ComponentCacheGenerationBumpFellBackToRemove(
        this ILogger logger,
        Exception exception,
        string componentType,
        string domain,
        string key);

    /// <summary>
    /// Logs when a generation token could be neither written nor removed. This is the only condition
    /// that leaves stale resolution entries reachable, so it is an error rather than a warning.
    /// </summary>
    [LoggerMessage(
        EventId = 70003,
        Level = LogLevel.Error,
        Message = "Component cache generation could not be bumped or removed for {ComponentType} {Domain}/{Key}; previously cached version resolutions remain reachable until the generation TTL expires")]
    public static partial void ComponentCacheGenerationBumpFailed(
        this ILogger logger,
        Exception exception,
        string componentType,
        string domain,
        string key);

    /// <summary>
    /// Logs when a component's generation token was absent and a fresh one was created.
    /// </summary>
    [LoggerMessage(
        EventId = 70004,
        Level = LogLevel.Debug,
        Message = "Component cache generation bootstrapped for {ComponentType} {Domain}/{Key} (token {Token})")]
    public static partial void ComponentCacheGenerationBootstrapped(
        this ILogger logger,
        string componentType,
        string domain,
        string key,
        string token);

    /// <summary>
    /// Logs when a version request was resolved from the backend because no cached resolution existed.
    /// </summary>
    [LoggerMessage(
        EventId = 70010,
        Level = LogLevel.Debug,
        Message = "Component cache resolved {ComponentType} {Domain}/{Key}@{Requested} to {Resolved}")]
    public static partial void ComponentCacheResolvedFromBackend(
        this ILogger logger,
        string componentType,
        string domain,
        string key,
        string requested,
        string resolved);

    /// <summary>
    /// Logs when a version request matched no published version and a short-lived negative entry
    /// was cached to stop repeated backend loads.
    /// </summary>
    [LoggerMessage(
        EventId = 70011,
        Level = LogLevel.Debug,
        Message = "Component cache stored a negative entry for {ComponentType} {Domain}/{Key}@{Requested}")]
    public static partial void ComponentCacheNegativeStored(
        this ILogger logger,
        string componentType,
        string domain,
        string key,
        string requested);

    /// <summary>
    /// Logs when more than one stored version shares an artifact and package version, differing only in
    /// build metadata. Build metadata does not participate in ordering, so such versions are
    /// indistinguishable to version resolution and one is chosen deterministically.
    /// </summary>
    [LoggerMessage(
        EventId = 70012,
        Level = LogLevel.Warning,
        Message = "Component {ComponentType} {Domain}/{Key} has {Count} versions matching {CanonicalVersion} that differ only in build metadata; resolved to {Resolved}")]
    public static partial void ComponentCacheBuildMetadataAmbiguity(
        this ILogger logger,
        string componentType,
        string domain,
        string key,
        int count,
        string canonicalVersion,
        string resolved);

    /// <summary>
    /// Logs when a component cache read or write failed. Reads degrade to a backend load and writes
    /// are dropped, so neither is fatal.
    /// </summary>
    [LoggerMessage(
        EventId = 70020,
        Level = LogLevel.Warning,
        Message = "Component cache {Operation} failed for key {CacheKey}")]
    public static partial void ComponentCacheOperationFailed(
        this ILogger logger,
        Exception exception,
        string operation,
        string cacheKey);

    /// <summary>
    /// Logs an optional attribute-index catalog failure before using JSON query expressions.
    /// </summary>
    [LoggerMessage(
        EventId = 70021,
        Level = LogLevel.Warning,
        Message = "Attribute-index catalog lookup failed for schema {Schema}; using JSON query expressions")]
    public static partial void AttributeIndexCatalogFallback(
        this ILogger logger,
        Exception exception,
        string schema);

    #endregion

    #region Deployment Lifecycle (90xxx)

    /// <summary>
    /// Logs the arrival of a deployment's single post-publish call.
    /// </summary>
    /// <remarks>
    /// Information, not Debug: this is the one line that proves a domain's CD pipeline actually made
    /// the call. Its ABSENCE after a deployment is the failure mode this whole path has — an
    /// unpublished invalidation looks exactly like a healthy one from the outside — so the line has
    /// to be visible at the level operators run.
    /// </remarks>
    [LoggerMessage(
        EventId = 90001,
        Level = LogLevel.Information,
        Message = "Publish-completed received for package '{PackageName}' version '{Version}'; running {HookCount} hook(s)")]
    public static partial void PublishCompletedReceived(
        this ILogger logger,
        string packageName,
        string version,
        int hookCount);

    /// <summary>
    /// Logs one hook's named success.
    /// </summary>
    [LoggerMessage(
        EventId = 90002,
        Level = LogLevel.Information,
        Message = "Publish-completed hook '{Hook}' finished with outcome {Outcome}")]
    public static partial void PublishCompletedHookSucceeded(
        this ILogger logger,
        string hook,
        string outcome);

    /// <summary>
    /// Logs a hook that returned a failure. The remaining hooks still run.
    /// </summary>
    [LoggerMessage(
        EventId = 90003,
        Level = LogLevel.Warning,
        Message = "Publish-completed hook '{Hook}' failed: {Reason}. The remaining hooks still ran")]
    public static partial void PublishCompletedHookFailed(
        this ILogger logger,
        string hook,
        string reason);

    /// <summary>
    /// Logs a hook that threw. Recorded as a failure; the remaining hooks still run.
    /// </summary>
    [LoggerMessage(
        EventId = 90004,
        Level = LogLevel.Error,
        Message = "Publish-completed hook '{Hook}' threw. The remaining hooks still ran")]
    public static partial void PublishCompletedHookFaulted(
        this ILogger logger,
        Exception exception,
        string hook);

    /// <summary>
    /// Logs the end of a publish-completed run.
    /// </summary>
    [LoggerMessage(
        EventId = 90005,
        Level = LogLevel.Information,
        Message = "Publish-completed finished: {HookCount} hook(s) ran, {FailedCount} failed")]
    public static partial void PublishCompletedFinished(
        this ILogger logger,
        int hookCount,
        int failedCount);

    /// <summary>
    /// A component passed validation with a non-blocking finding (e.g. an override that widens access).
    /// </summary>
    [LoggerMessage(
        EventId = 90006,
        Level = LogLevel.Warning,
        Message = "Component validation warning for {ComponentType} at {Member}: {Message}")]
    public static partial void ComponentValidationWarning(
        this ILogger logger,
        string componentType,
        string member,
        string message);

    #endregion
    #region AI Agent (30xxx, issue #1105)

    /// <summary>An agent run started on an AiAgent state entry.</summary>
    [LoggerMessage(EventId = 30001, Level = LogLevel.Information,
        Message = "Agent run {RunId} started: agent {AgentKey}@{AgentVersion}, state {State}, instance {InstanceId}, provider {Provider}")]
    public static partial void AgentRunStarted(this ILogger logger, Guid runId, string agentKey, string agentVersion, string state, Guid instanceId, string provider);

    /// <summary>An agent run finished with a final answer.</summary>
    [LoggerMessage(EventId = 30002, Level = LogLevel.Information,
        Message = "Agent run {RunId} completed for instance {InstanceId} in {DurationMs} ms: {Iterations} iteration(s), {ToolCalls} tool call(s), {TotalTokens} token(s)")]
    public static partial void AgentRunCompleted(this ILogger logger, Guid runId, Guid instanceId, long durationMs, int iterations, int toolCalls, int totalTokens);

    /// <summary>An agent run did not produce a final answer.</summary>
    [LoggerMessage(EventId = 30003, Level = LogLevel.Warning,
        Message = "Agent run {RunId} for instance {InstanceId} ended {Status}: {Reason}")]
    public static partial void AgentRunFailed(this ILogger logger, Guid runId, Guid instanceId, string status, string reason);

    /// <summary>The agent called a tool.</summary>
    [LoggerMessage(EventId = 30004, Level = LogLevel.Debug,
        Message = "Agent run {RunId} tool {ToolName} ({Kind}) finished {Status} in {DurationMs} ms")]
    public static partial void AgentToolInvoked(this ILogger logger, Guid runId, string toolName, string kind, string status, long durationMs);

    /// <summary>An agent decision was resolved.</summary>
    [LoggerMessage(EventId = 30005, Level = LogLevel.Information,
        Message = "Agent run {RunId} decision for instance {InstanceId} in state {State}: {Selected} (source {Source})")]
    public static partial void AgentDecisionResolved(this ILogger logger, Guid runId, Guid instanceId, string state, string? selected, string source);

    /// <summary>An agent run resumed an existing conversation.</summary>
    [LoggerMessage(EventId = 30006, Level = LogLevel.Debug,
        Message = "Agent session {ScopeKey} resumed with {MessageCount} message(s)")]
    public static partial void AgentSessionResumed(this ILogger logger, string scopeKey, int messageCount);

    /// <summary>An agent conversation was reset.</summary>
    [LoggerMessage(EventId = 30007, Level = LogLevel.Information,
        Message = "Agent session {ScopeKey} reset: {Reason}")]
    public static partial void AgentSessionReset(this ILogger logger, string scopeKey, string reason);

    /// <summary>A concurrent writer updated a cross-instance session first.</summary>
    [LoggerMessage(EventId = 30008, Level = LogLevel.Warning,
        Message = "Agent session {ScopeKey} was written concurrently; attempt {Attempt}")]
    public static partial void AgentSessionConflict(this ILogger logger, string scopeKey, int attempt);

    /// <summary>A session exceeded its byte budget and lost its oldest turns.</summary>
    [LoggerMessage(EventId = 30009, Level = LogLevel.Information,
        Message = "Agent session {ScopeKey} trimmed from {FromMessages} to {ToMessages} message(s) ({SizeBytes} bytes)")]
    public static partial void AgentSessionTrimmed(this ILogger logger, string scopeKey, int fromMessages, int toMessages, int sizeBytes);

    /// <summary>Two tools resolved to the same name; the later one is skipped.</summary>
    [LoggerMessage(EventId = 30010, Level = LogLevel.Warning,
        Message = "Agent {AgentKey}: tool name {ToolName} collides with an earlier tool and is skipped")]
    public static partial void AgentToolNameCollision(this ILogger logger, string agentKey, string toolName);

    /// <summary>An MCP call failed.</summary>
    [LoggerMessage(EventId = 30012, Level = LogLevel.Warning,
        Message = "MCP {Operation} on task {TaskKey} failed: {Reason}")]
    public static partial void McpCallFailed(this ILogger logger, string operation, string taskKey, string reason);

    /// <summary>A rule-mode decision was recorded by the automatic-transition step.</summary>
    [LoggerMessage(EventId = 30013, Level = LogLevel.Debug,
        Message = "Agent rules-mode decision for instance {InstanceId} in state {State}: {Selected}")]
    public static partial void AgentRulesDecisionRecorded(this ILogger logger, Guid instanceId, string state, string? selected);

    /// <summary>An agent session could not be read and starts over.</summary>
    [LoggerMessage(EventId = 30014, Level = LogLevel.Warning,
        Message = "Agent session {ScopeKey} could not be read ({Reason}); starting a new conversation")]
    public static partial void AgentSessionUnreadable(this ILogger logger, string scopeKey, string reason);

    #endregion
}

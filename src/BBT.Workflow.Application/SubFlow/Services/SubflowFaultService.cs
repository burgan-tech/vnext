using BBT.Aether.Results;
using BBT.Aether.Events;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared;
using BBT.Workflow.SubFlow.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.SubFlow;

/// <inheritdoc cref="ISubflowFaultService" />
/// <remarks>Carried headers: the optional policy re-filters the headers carried from the child's settlement for output mapping and the resume context; null disables header carry, production DI always supplies it.</remarks>
public sealed class SubflowFaultService(
    IUnitOfWorkManager uowManager,
    IComponentCacheStore componentCacheStore,
    IInstanceRepository instanceRepository,
    IWorkflowExecutionService workflowExecutionService,
    ISubflowOutputMappingService outputMappingService,
    IErrorBoundaryResolver errorBoundaryResolver,
    IErrorActionExecutor errorActionExecutor,
    ITransitionLockScopeFactory transitionLockScopeFactory,
    ISubItemTerminalGuard terminalGuard,
    IDistributedEventBus eventBus,
    IOptions<WorkflowExecutionOptions> executionOptions,
    ILogger<SubflowFaultService> logger,
    ISubProcessParentWakeService subProcessWake,
    ISubItemEventDataResolver? subItemDataResolver = null,
    ICarriedHeaderPolicy? carriedHeaderPolicy = null)
    : ISubflowFaultService
{
    /// <summary>
    /// Attempt budget for re-publishing the terminal event from inside a correlation revert. See
    /// <c>SubflowCompletionService.MaxRearmAttempts</c> for the rationale.
    /// </summary>
    private const int MaxRearmAttempts = 5;

    private LockAcquireWait TerminalLockWait => executionOptions.Value.SubItemTerminalLockRetry.ToLockAcquireWait();

    /// <inheritdoc />
    public async Task FaultAsync(
        SubFlowFaultedInput input,
        CancellationToken cancellationToken = default)
    {
        using var activity = SubFlowActivityHelper.StartActivity($"SubFlow.Fault/{input.Domain}/{input.Flow}");
        SubFlowActivityHelper.EnrichWithCompletion(
            activity,
            input.SubInstanceId,
            input.InstanceId,
            input.Domain,
            input.Flow,
            operation: "fault");
        activity?.SetTag(TelemetryConstants.TagNames.FlowVersion, input.Version ?? "N/A");
        activity?.SetTag(TelemetryConstants.TagNames.RootInstanceId, input.RootInstanceId?.ToString() ?? "N/A");
        activity?.SetTag(TelemetryConstants.TagNames.ParentInstanceId, input.InstanceId.ToString());
        activity?.SetTag(TelemetryConstants.TagNames.SubItemType, input.SubItemType.ToString());
        activity?.SetTag(TelemetryConstants.TagNames.SubItemOutcome, SubItemTerminalOutcome.Faulted.ToString());
        activity?.SetTag(TelemetryConstants.TagNames.TerminationOrigin, input.Termination?.Origin.ToString() ?? "legacy");
        activity?.SetTag(TelemetryConstants.TagNames.TerminationInitiator, input.Termination?.InitiatorInstanceId.ToString() ?? "N/A");
        activity?.SetTag(TelemetryConstants.TagNames.TerminationCascadeId, input.Termination?.CascadeId.ToString() ?? "N/A");

        var scopeProperties = new Dictionary<string, object>
        {
            [TelemetryConstants.TagNames.Domain] = input.Domain,
            [TelemetryConstants.TagNames.Flow] = input.Flow,
            [TelemetryConstants.TagNames.FlowVersion] = input.Version ?? "N/A",
            [TelemetryConstants.TagNames.InstanceId] = input.InstanceId,
            [TelemetryConstants.TagNames.RootInstanceId] = input.RootInstanceId?.ToString() ?? "N/A",
            [TelemetryConstants.TagNames.ParentInstanceId] = input.InstanceId,
            [TelemetryConstants.TagNames.SubflowInstanceId] = input.SubInstanceId,
            [TelemetryConstants.TagNames.SubItemType] = input.SubItemType.ToString(),
            [TelemetryConstants.TagNames.SubItemOutcome] = SubItemTerminalOutcome.Faulted.ToString(),
            [TelemetryConstants.TagNames.TerminationOrigin] = input.Termination?.Origin.ToString() ?? "legacy",
            [TelemetryConstants.TagNames.TerminationInitiator] = input.Termination?.InitiatorInstanceId.ToString() ?? "N/A",
            [TelemetryConstants.TagNames.TerminationCascadeId] = input.Termination?.CascadeId.ToString() ?? "N/A"
        };
        using (logger.BeginScope(scopeProperties))
        {
            try
            {
                Instance? parentInstance;
                Definitions.Workflow? parentWorkflow = null;
                InstanceCorrelation? correlation;
                ActionExecutionResult? actionResult = null;
                // A SubProcess end is finished under the lock; the parent's wake runs after it (vnext#1259).
                var closedSubProcess = false;
                var wakeParent = false;

                // Per-subInstance terminal lock, independent of the main-flow lock and reserved keys:
                // a long-held chain lease never blocks the signal, parallel SubProcess terminal-closes
                // don't contend, and only duplicate deliveries of the SAME subInstance serialize.
                // Sync/async safe: distinct from every instance-status lock key (no self-deadlock).
                var lockKey = $"vnext:{input.Domain}:{input.Flow}:{input.InstanceId}:sub:{input.SubInstanceId:N}";

                // Lock-free duplicate short-circuit — see SubflowCompletionService for the rationale.
                var probe = await terminalGuard.ProbeAsync(
                    input.InstanceId,
                    input.SubInstanceId,
                    SubItemTerminalOutcome.Faulted,
                    cancellationToken);

                // Settled, conflicting, or closed with its parent's wake still owed (vnext#1259): nothing to close.
                if (await SubProcessWakeRules.AnsweredWithoutClosingAsync(
                        probe, "prelock", activity, () => WakeParentAsync(input, cancellationToken)))
                {
                    return;
                }

                // Bounded wait rather than fail-fast: absorbs duplicates that collide with the
                // original while its transaction is still open. Re-probes between attempts and
                // stops waiting once the holder has committed — see SubflowCompletionService.
                var terminalLockWait = TerminalLockWait.WhileCorrelationOpen(
                    terminalGuard, input.InstanceId, input.SubInstanceId, SubItemTerminalOutcome.Faulted);
                await using (var lockScope = await transitionLockScopeFactory.AcquireAsync(
                                 lockKey, terminalLockWait, cancellationToken))
                {
                    if (!lockScope.IsAcquired)
                    {
                        var lateProbe = await terminalGuard.ProbeAsync(
                            input.InstanceId, input.SubInstanceId, SubItemTerminalOutcome.Faulted, cancellationToken);
                        if (await SubProcessWakeRules.AnsweredWithoutClosingAsync(
                                lateProbe, "during_wait", activity, () => WakeParentAsync(input, cancellationToken)))
                        {
                            return;
                        }

                        logger.SubItemTerminalLockNotAcquired(lockKey, SubItemTerminalOutcome.Faulted.ToString());
                        throw new SubflowTerminalLockNotAcquiredException(
                            input.Domain,
                            input.Flow,
                            input.InstanceId.ToString(),
                            SubItemTerminalOutcome.Faulted.ToString());
                    }

                    await using var uow = uowManager.Begin(
                        new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
                    // Data must be loaded here: output mapping appends a new data version via
                    // Instance.AddData, whose version/IsLatest math reads the in-memory data list.
                    parentInstance = await instanceRepository.FindWithAllCorrelationsAndDataAsync(
                        input.InstanceId, cancellationToken);

                    if (parentInstance == null)
                    {
                        logger.InstanceNotFound(input.InstanceId, input.Flow);
                        activity?.SetTag("vnext.subflow.result", "parent_not_found");
                        return;
                    }

                    // Verify the correlation exists and apply terminal idempotency semantics.
                    correlation = parentInstance.FindCorrelationBySubInstanceId(input.SubInstanceId);
                    if (correlation == null && input.SubItemType == SubItemType.SubProcess
                        && await SubProcessWakeRules.AwaitsCorrelationAsync(
                            componentCacheStore, parentInstance, input.Domain, input.Flow, input.Version, cancellationToken))
                    {
                        // The SubProcess child faulted inside the parent's own start of it, before the correlation was
                        // written, and the parent's flow waits on such ends: retry the delivery (within the Inbox budget)
                        // rather than leave the correlation open forever (vnext#1259).
                        logger.SubProcessEndCorrelationNotYetVisible(input.InstanceId, input.SubInstanceId);
                        activity?.SetTag("vnext.subflow.result", "correlation_not_yet_visible");
                        throw new SubProcessEndNotYetCorrelatedException(input.InstanceId, input.SubInstanceId);
                    }

                    if (correlation == null)
                    {
                        logger.SubFlowCorrelationNotFound(input.SubInstanceId);
                        activity?.SetTag("vnext.subflow.result", "correlation_not_found");
                        await uow.CommitAsync(cancellationToken);
                        return;
                    }

                    activity?.SetTag(TelemetryConstants.TagNames.SubItemType, correlation.SubFlowType.Code);
                    scopeProperties[TelemetryConstants.TagNames.SubItemType] = correlation.SubFlowType.Code;

                    if (correlation.IsCompleted)
                    {
                        if (correlation.TerminalOutcome == SubItemTerminalOutcome.Faulted)
                        {
                            logger.SubItemTerminalDuplicate(
                                SubItemTerminalOutcome.Faulted.ToString(),
                                input.InstanceId,
                                input.SubInstanceId);
                        }
                        else
                        {
                            logger.SubItemTerminalConflict(
                                input.InstanceId,
                                input.SubInstanceId,
                                correlation.TerminalOutcome?.ToString() ?? "legacy",
                                SubItemTerminalOutcome.Faulted.ToString());
                        }

                        activity?.SetTag("vnext.subflow.result", "correlation_already_terminal");
                        await uow.CommitAsync(cancellationToken);
                        return;
                    }
                    else if (parentInstance.IsCompleted && correlation.SubFlowType.Equals(SubFlowType.SubFlow))
                    {
                        // A terminal parent still needs an active SubProcess correlation closed, but
                        // a blocking SubFlow must not mutate or resume an already-terminal parent.
                        activity?.SetTag("vnext.subflow.result", "parent_already_terminal");
                        await uow.CommitAsync(cancellationToken);
                        return;
                    }
                    else if (correlation.SubFlowType.Equals(SubFlowType.SubProcess))
                    {
                        wakeParent = await CloseSubProcessAsync(parentInstance, correlation, input, cancellationToken);
                        await uow.CommitAsync(cancellationToken);
                        closedSubProcess = true;
                    }
                    else
                    {

                        correlation.UpdateSubFlowState(input.FaultedState, input.FaultedAt);
                        parentInstance.CompleteCorrelation(
                            input.SubInstanceId,
                            SubItemTerminalOutcome.Faulted,
                            input.FaultedAt);

                        (var proceed, actionResult, parentWorkflow) = await ApplySubFlowFaultUnderLockAsync(
                            parentInstance, correlation, input, cancellationToken);
                        await uow.CommitAsync(cancellationToken);
                        if (!proceed)
                            return;
                    }
                }

                if (closedSubProcess)
                {
                    // A sync relay leaves the wake to the Inbox backup; the end stays unsettled until a wake covers it.
                    if (wakeParent)
                        await WakeParentAsync(input, cancellationToken);

                    SubFlowActivityHelper.SetSuccess(activity);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(actionResult?.TransitionKey))
                {
                    await ExecuteErrorBoundaryTransitionAsync(
                        parentInstance,
                        parentWorkflow!,
                        actionResult.TransitionKey,
                        input,
                        lockKey,
                        cancellationToken);
                }
                else if (actionResult?.ShouldContinue == true)
                {
                    await ResumePipelineAsync(
                        parentInstance,
                        parentWorkflow!,
                        input,
                        lockKey,
                        cancellationToken);
                }

                await MarkSettlementBestEffortAsync(
                    input.SubInstanceId,
                    input.FaultedAt,
                    cancellationToken);

                logger.SubFlowFaultPropagatedToParent(input.SubInstanceId, input.InstanceId);
                SubFlowActivityHelper.SetSuccess(activity);
            }
            catch (Exception ex)
            {
                SubFlowActivityHelper.SetError(activity, ex.Message, ex);
                logger.SubFlowFaultProcessingFailed(ex, input.SubInstanceId, input.InstanceId);
                throw;
            }
        }
    }

    /// <summary>
    /// The blocking SubFlow's part of a fault, under the terminal lock: resolves and executes the parent's error boundary
    /// and applies the output mapping. A parent definition that cannot be loaded faults the parent (no follow-up). The
    /// caller commits either way.
    /// </summary>
    /// <returns>Whether to run the boundary's follow-up, the executed action, and the parent definition.</returns>
    private async Task<(bool Proceed, ActionExecutionResult? ActionResult, Definitions.Workflow? Workflow)> ApplySubFlowFaultUnderLockAsync(
        Instance parentInstance,
        InstanceCorrelation correlation,
        SubFlowFaultedInput input,
        CancellationToken cancellationToken)
    {
            // The whole effective trio, not just the state key — see
            // Instance.ResyncEffectiveStateFromCurrent. Both calls carry the same
            // !HasActiveSubFlow guard, so a surviving SubFlow correlation keeps owning
            // state and status together.
            parentInstance.ResyncEffectiveStateFromCurrent();
            parentInstance.ResyncEffectiveStatus();

            var parentWorkflowResult = await componentCacheStore.GetFlowAsync(
                input.Domain,
                input.Flow,
                input.Version,
                cancellationToken);

            if (!parentWorkflowResult.IsSuccess)
            {
                RecordIncident(parentInstance, input, ErrorAction.Abort, null);
                parentInstance.Fault(input.Domain, input.Sync,
                    subItemData: await subItemDataResolver.ResolveOrStoredAsync(parentInstance, cancellationToken),
                    carriedHeaders: carriedHeaderPolicy?.Capture(input.CarriedHeaders));
                correlation.MarkSettled(input.FaultedAt);
                await instanceRepository.UpdateAsync(parentInstance, true, cancellationToken);
                return (false, null, null);
            }

            var parentWorkflow = parentWorkflowResult.Value!;

            var executionError = BuildExecutionError(input);
            var currentState = parentWorkflow.GetState(parentInstance.GetCurrentState).Value;
            var resolution = errorBoundaryResolver.Resolve(
                executionError.NormalizedError,
                taskBoundary: null,
                stateBoundary: currentState?.ErrorBoundary,
                globalBoundary: parentWorkflow.ErrorBoundary);

            var actionResult = await errorActionExecutor.ExecuteAsync(
                resolution,
                executionError,
                retryExecutor: null,
                cancellationToken);

            // Record the incident on the parent BEFORE running output mapping so the
            // subflow fault (including stack trace) is visible to the output-mapping
            // script via ScriptContext.Incident, enabling error-driven routing.
            var incident = RecordIncident(
                parentInstance,
                input,
                actionResult.ExecutedAction,
                actionResult.ResolvedAtLevel);

            if (actionResult.ShouldContinue)
            {
                incident.Resolve();
            }
            else if (string.IsNullOrWhiteSpace(actionResult.TransitionKey))
            {
                parentInstance.Fault(input.Domain, input.Sync,
                    subItemData: await subItemDataResolver.ResolveOrStoredAsync(parentInstance, cancellationToken),
                    carriedHeaders: carriedHeaderPolicy?.Capture(input.CarriedHeaders));
            }

            // On the FAULT path a failed output mapping is logged and settlement proceeds (existing
            // behaviour). A mapping that read caller roles while the provider was down is treated the same
            // way here rather than blocking the fault's settlement on the identity provider.
            var mappingResult = await ApplyOutputMappingOnFaultAsync(
                parentInstance, parentWorkflow, correlation.ParentState, input, cancellationToken);

            // Output-mapping failures are permanent at this boundary. Recoverable
            // assembly-load contention is handled locally by CSharpEvaluator. Failure is
            // non-blocking here because the instance is already marked Faulted/transitioned
            // above; re-faulting would be wrong. Log and proceed so the fault is committed
            // and propagated upward via InstanceSubFaultedEvent.
            if (!mappingResult.IsSuccess)
            {
                logger.SubFlowOutputMappingFailed(
                    new Exception(mappingResult.Error.Message),
                    parentInstance.Id);
            }

            await instanceRepository.UpdateAsync(parentInstance, true, cancellationToken);

        return (true, actionResult, parentWorkflow);
    }

    /// <summary>
    /// Closes a faulted SubProcess's correlation under the terminal lock. It is settled at once unless a waiting state of
    /// the live parent names it (vnext#1259); then it stays unsettled and the wake is owed.
    /// </summary>
    /// <returns>True when the parent's wake is owed.</returns>
    private async Task<bool> CloseSubProcessAsync(
        Instance parentInstance,
        InstanceCorrelation correlation,
        SubFlowFaultedInput input,
        CancellationToken cancellationToken)
    {
        correlation.UpdateSubFlowState(input.FaultedState, input.FaultedAt);
        parentInstance.CompleteCorrelation(input.SubInstanceId, SubItemTerminalOutcome.Faulted, input.FaultedAt);

        var owesWake = await SubProcessWakeRules.OwesWakeAsync(
            componentCacheStore, parentInstance, correlation.SubFlowName, input.Domain, input.Flow, input.Version, cancellationToken);
        if (!owesWake)
            correlation.MarkSettled(input.FaultedAt);

        await instanceRepository.UpdateAsync(parentInstance, true, cancellationToken);
        return owesWake;
    }

    /// <summary>
    /// Runs the parent's wake for an owed SubProcess end (vnext#1259), outside the terminal lock; a sync relay leaves it to
    /// the Inbox backup.
    /// </summary>
    private Task WakeParentAsync(SubFlowFaultedInput input, CancellationToken cancellationToken) =>
        input.Sync
            ? Task.CompletedTask
            : subProcessWake.WakeAsync(
                new SubProcessWakeRequest(
                    input.Domain,
                    input.Flow,
                    input.InstanceId,
                    carriedHeaderPolicy.ResolveResumeHeaders(input.CarriedHeaders)),
                cancellationToken);

    private async Task MarkSettlementBestEffortAsync(
        Guid subInstanceId,
        DateTime settledAt,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var markerUow = uowManager.Begin(
                new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
            await terminalGuard.TryMarkSettledAsync(
                subInstanceId,
                SubItemTerminalOutcome.Faulted,
                settledAt,
                cancellationToken);
            await markerUow.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.SubItemSettlementMarkerWriteFailed(ex, nameof(SubItemTerminalOutcome.Faulted), subInstanceId);
        }
    }

    private static ExecutionError BuildExecutionError(SubFlowFaultedInput input)
    {
        var errorLayer = Enum.TryParse<ErrorLayer>(input.IncidentErrorLayer, ignoreCase: true, out var parsedLayer)
            ? parsedLayer
            : ErrorLayer.Task;

        var code = input.IncidentErrorCode ?? $"SubFlow:Faulted:{input.SubFlowName ?? input.Flow}";
        var message = input.IncidentMessage ?? "SubFlow faulted.";

        return new ExecutionError
        {
            TaskKey = input.IncidentTaskKey ?? input.SubFlowName ?? input.Flow,
            TaskType = "SubFlow",
            StatusCode = input.IncidentStatusCode,
            ErrorMessage = message,
            NormalizedError = new NormalizedError
            {
                Code = code,
                Layer = errorLayer,
                StatusCode = input.IncidentStatusCode,
                Message = message,
                Source = ErrorSource.ResultFailure,
                OriginalCode = input.IncidentErrorCode,
                IsTransient = false
            },
            ExecutionDurationMs = 0,
            Metadata = new Dictionary<string, object>
            {
                ["SubFlowName"] = input.SubFlowName ?? input.Flow,
                ["SubFlowInstanceId"] = input.SubInstanceId,
                ["FaultedState"] = input.FaultedState
            }
        };
    }

    private static InstanceIncident RecordIncident(
        Instance parentInstance,
        SubFlowFaultedInput input,
        ErrorAction boundaryAction,
        ErrorBoundaryLevel? boundaryLevel)
    {
        var incident = InstanceIncidentFactory.Create(
            state: parentInstance.GetCurrentState,
            transition: input.IncidentTransition ?? string.Empty,
            taskKey: input.IncidentTaskKey,
            message: $"SubFlow '{input.SubFlowName ?? input.Flow}' faulted: {input.IncidentMessage ?? "Unknown error"}",
            errorCode: $"SubFlow:Faulted:{input.IncidentErrorCode ?? "Unknown"}",
            errorLayer: "SubFlow",
            statusCode: input.IncidentStatusCode,
            stackTrace: input.IncidentStackTrace,
            boundaryAction: boundaryAction.ToString(),
            boundaryLevel: boundaryLevel?.ToString(),
            traceId: input.IncidentTraceId);

        parentInstance.AddIncident(incident);
        return incident;
    }

    private async Task ExecuteErrorBoundaryTransitionAsync(
        Instance parentInstance,
        Definitions.Workflow parentWorkflow,
        string transitionKey,
        SubFlowFaultedInput originalInput,
        string parentLockKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var input = CreateWorkflowExecutionContext(
                parentInstance,
                parentWorkflow,
                transitionKey,
                isErrorBoundaryTransition: true,
                originalInput.Sync,
                originalInput.CarriedHeaders);

            var result = await workflowExecutionService.ExecuteTransitionAsync(input, cancellationToken);
            if (!result.IsSuccess)
            {
                throw new SubflowCompletionException(
                    parentWorkflow.Domain,
                    parentWorkflow.Key,
                    parentInstance.Id.ToString(),
                    result.Error.Code,
                    result.Error.Message ?? "Unknown error");
            }
        }
        catch
        {
            await RevertCorrelationInNewUowAsync(
                parentLockKey,
                originalInput,
                parentInstance.Id);
            throw;
        }
    }

    private async Task ResumePipelineAsync(
        Instance parentInstance,
        Definitions.Workflow parentWorkflow,
        SubFlowFaultedInput originalInput,
        string parentLockKey,
        CancellationToken cancellationToken)
    {
        var subInstanceId = originalInput.SubInstanceId;
        try
        {
            // The resume is a PARENT-instance operation: it runs after the fault commits, in its own
            // scope and UoW. So it belongs in the parent's lane, at the same level as the parent's
            // other transition hops — not nested inside the subflow's span, which is where the old
            // nesting accumulated. Falls back to the current lane when there is no parent lane.
            using var resumeActivity = SubFlowActivityHelper.StartFlatLaneActivity(
                $"SubFlow.Resume/{parentWorkflow.Domain}/{parentWorkflow.Key}",
                WorkflowTraceLane.ParentLane ?? WorkflowTraceLane.Current);
            resumeActivity?.SetTag(TelemetryConstants.TagNames.SpanCategory, TelemetryConstants.SpanCategories.Business);
            resumeActivity?.SetTag(TelemetryConstants.TagNames.InstanceId, parentInstance.Id.ToString());
            resumeActivity?.SetTag(TelemetryConstants.TagNames.SubflowInstanceId, subInstanceId.ToString());

            var input = CreateWorkflowExecutionContext(
                parentInstance,
                parentWorkflow,
                transitionKey: string.Empty,
                isErrorBoundaryTransition: false,
                originalInput.Sync,
                originalInput.CarriedHeaders);
            SubFlowActivityHelper.SetCarriedHeaderCount(resumeActivity, input.Headers.Count);
            input.Mode = ExecMode.Resume;
            input.Execution!.ResumeFrom = LifecycleOrder.ClearBusyOnResumeStep;
            input.Execution.IsSubFlowResume = true;
            input.Execution.SubFlowResumeInstanceId = subInstanceId;

            var result = await workflowExecutionService.ExecuteTransitionAsync(input, cancellationToken);
            if (!result.IsSuccess && result.Error.Code != WorkflowErrorCodes.AutoTransitionConditionNotMet)
            {
                throw new SubflowCompletionException(
                    parentWorkflow.Domain,
                    parentWorkflow.Key,
                    parentInstance.Id.ToString(),
                    result.Error.Code,
                    result.Error.Message ?? "Unknown error");
            }
        }
        catch
        {
            await RevertCorrelationInNewUowAsync(
                parentLockKey,
                originalInput,
                parentInstance.Id);
            throw;
        }
    }

    private WorkflowExecutionContext CreateWorkflowExecutionContext(
        Instance parentInstance,
        Definitions.Workflow parentWorkflow,
        string transitionKey,
        bool isErrorBoundaryTransition,
        bool sync,
        IReadOnlyDictionary<string, string?>? carriedHeaders)
    {
        return new WorkflowExecutionContext
        {
            Domain = parentWorkflow.Domain,
            WorkflowKey = parentWorkflow.Key,
            WorkflowVersion = parentWorkflow.Version,
            InstanceId = parentInstance.Id.ToString(),
            TransitionKey = transitionKey,
            TriggerType = TriggerType.Automatic,
            Mode = ExecMode.Sync,
            // Preserve the faulting chain's caller mode so the parent's error-boundary
            // resume keeps starting/forwarding subflows synchronously when the caller was sync=true.
            CallerMode = sync ? ExecMode.Sync : ExecMode.Async,
            Headers = carriedHeaderPolicy.ResolveResumeHeaders(carriedHeaders),
            Actor = ExecutionActor.System,
            RequestedAt = DateTimeOffset.UtcNow,
            Execution = new ExecutionInfo
            {
                ExecutionChainId = Guid.NewGuid().ToString("N"),
                ChainDepth = 0
            },
            IsReentry = isErrorBoundaryTransition,
            IsErrorBoundaryTransition = isErrorBoundaryTransition
        };
    }

    private async Task RevertCorrelationInNewUowAsync(
        string parentLockKey,
        SubFlowFaultedInput originalInput,
        Guid parentInstanceId)
    {
        var subInstanceId = originalInput.SubInstanceId;
        try
        {
            var cancellationToken = CancellationToken.None;
            await using var lockScope = await transitionLockScopeFactory.AcquireAsync(parentLockKey, cancellationToken);
            if (!lockScope.IsAcquired)
            {
                throw new InvalidOperationException(
                    $"Parent instance compensation lock '{parentLockKey}' could not be acquired.");
            }

            await using var revertUow = uowManager.Begin(
                new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });

            // S9 isolation rule: reload with ALL correlations (completed included) so the
            // revert operates on a tracked entity and cannot silently no-op.
            var tracked = await instanceRepository.FindWithAllCorrelationsAsync(parentInstanceId, cancellationToken)
                          ?? throw new InvalidOperationException(
                              $"Parent instance {parentInstanceId} was not found while reverting fault.");

            if (tracked.IsCompleted)
            {
                await revertUow.CommitAsync(cancellationToken);
                return;
            }

            var correlation = tracked.RevertCorrelation(subInstanceId);
            if (correlation == null)
            {
                logger.SubFlowCorrelationRevertTargetMissing(subInstanceId, parentInstanceId);
            }
            else
            {
                logger.SubFlowCorrelationReverted(subInstanceId, parentInstanceId);
                await instanceRepository.UpdateAsync(tracked, true, cancellationToken);
            }

            // See SubflowCompletionService.RevertCorrelationInNewUowAsync for the rationale: the
            // durable backup may already be consumed by the lock-free duplicate ACK, so re-publish
            // the terminal event in THIS UoW — the outbox row commits atomically with the revert.
            var rearmAttempt = originalInput.RearmAttempt ?? 0;
            if (rearmAttempt >= MaxRearmAttempts)
            {
                logger.SubflowTerminalRearmExhausted(parentInstanceId, subInstanceId, rearmAttempt);
            }
            else
            {
                var rearmEvent = BuildTerminalEventFromInput(originalInput, rearmAttempt + 1);
                await eventBus.PublishAsync(rearmEvent, cancellationToken: cancellationToken);
                logger.SubflowTerminalRearmed(parentInstanceId, subInstanceId, rearmAttempt + 1);
            }

            await revertUow.CommitAsync(cancellationToken);
        }
        catch (Exception revertEx)
        {
            logger.SubItemCorrelationRevertFailed(revertEx, parentInstanceId, subInstanceId);
        }
    }

    /// <summary>
    /// Reconstructs the terminal event from the service's own input DTO — the exact inverse of
    /// <c>SubflowTerminalRelay.MapToSubFlowFaultedInput</c> (verbatim field copy) — so a re-arm
    /// publishes the same fact the original delivery carried.
    /// </summary>
    internal static InstanceSubFaultedEvent BuildTerminalEventFromInput(
        SubFlowFaultedInput input,
        int rearmAttempt) => new()
    {
        InstanceId = input.InstanceId,
        Domain = input.Domain,
        Flow = input.Flow,
        Version = input.Version,
        SubInstanceId = input.SubInstanceId,
        FaultedState = input.FaultedState,
        FaultedStateType = input.FaultedStateType,
        FaultedStateSubType = input.FaultedStateSubType,
        InstanceData = input.InstanceData,
        FaultedAt = input.FaultedAt,
        SubFlowName = input.SubFlowName,
        IncidentMessage = input.IncidentMessage,
        IncidentErrorCode = input.IncidentErrorCode,
        IncidentErrorLayer = input.IncidentErrorLayer,
        IncidentStackTrace = input.IncidentStackTrace,
        IncidentStatusCode = input.IncidentStatusCode,
        IncidentTraceId = input.IncidentTraceId,
        IncidentTaskKey = input.IncidentTaskKey,
        IncidentTransition = input.IncidentTransition,
        IncidentState = input.IncidentState,
        IncidentBoundaryAction = input.IncidentBoundaryAction,
        IncidentBoundaryLevel = input.IncidentBoundaryLevel,
        RootInstanceId = input.RootInstanceId,
        SubItemType = input.SubItemType,
        TerminationOrigin = input.Termination?.Origin,
        InitiatorInstanceId = input.Termination?.InitiatorInstanceId,
        CascadeId = input.Termination?.CascadeId,
        Sync = input.Sync,
        TraceRoot = input.TraceRoot,
        ParentTraceRoot = input.ParentTraceRoot,
        EpisodeStartedAt = input.EpisodeStartedAt,
        EpisodeTrigger = input.EpisodeTrigger,
        EpisodeTransitionKey = input.EpisodeTransitionKey,
        EpisodeTraceRoot = input.EpisodeTraceRoot,
        CarriedHeaders = input.CarriedHeaders,
        RearmAttempt = rearmAttempt
    };

    /// <summary>
    /// Applies the output mapping on the fault path. A mapping that read caller roles while the provider was
    /// down becomes a failed mapping result (logged by the caller, settlement continues) instead of the
    /// transient exception the completion path redelivers on.
    /// </summary>
    private async Task<Result> ApplyOutputMappingOnFaultAsync(
        Instance parentInstance,
        Definitions.Workflow parentWorkflow,
        string parentState,
        SubFlowFaultedInput input,
        CancellationToken cancellationToken)
    {
        try
        {
            return await outputMappingService.ApplyAsync(
                parentInstance, parentWorkflow, parentState, input.InstanceData, SubflowSettlement.Faulted,
                cancellationToken, input.CarriedHeaders);
        }
        catch (CallerRolesUnavailableTransientException ex)
        {
            return Result.Fail(WorkflowErrors.SubFlowOutputMappingFailed(parentInstance.Id, ex.Message));
        }
    }
}

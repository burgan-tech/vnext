using System.Diagnostics;
using BBT.Aether.Clock;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.Cancellation;
using BBT.Workflow.Execution.Continuations;
using BBT.Workflow.Execution.Persistence;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Execution.Transitions;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Files;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.SubFlow.Headers;
using BBT.Workflow.Telemetry;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Pipeline;

/// <summary>
/// Orchestrates the execution of transition lifecycle steps in a deterministic order.
/// Admission is Busy-as-mutex: the first request-handling hop takes the short status lock
/// only for the Active→Busy check-and-set; the pipeline body and its auto-chain then run
/// with no held lease — the Busy flag itself is the mutual exclusion.
/// </summary>
public class TransitionPipeline
{
    private readonly TransitionExecutor _executor;
    private readonly ISubItemEventDataResolver? _subItemDataResolver;
    /// <summary>Optional: when absent, a routable step failure simply faults as before.</summary>
    private readonly IErrorBoundaryResolver? _errorBoundaryResolver;
    private readonly ICarriedHeaderPolicy? _carriedHeaderPolicy;
    /// <summary>Optional: when absent, every fault raises its cleanup event as before.</summary>
    private readonly ITerminalCleanupDecider? _cleanupDecider;
    private readonly ContinuationDispatcher _continuationDispatcher;
    private readonly IInstanceBusyManager _busyMarker;
    private readonly ITransitionContextFactory _contextFactory;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IInstanceJobRepository _instanceJobRepository;
    private readonly IUnitOfWorkManager _uowManager;
    private readonly ITransitionValidationService _validationService;
    private readonly IPipelineProfileResolver _profileResolver;
    private readonly IStateNotificationScheduler _stateNotificationScheduler;
    private readonly ITransitionAdmissionService _admissionService;
    private readonly IInstanceStatusLock _statusLock;
    private readonly ILogger<TransitionPipeline> _logger;
    private readonly IFileAdmission _fileAdmission;
    private readonly IHopCommitter _hopCommitter;
    private readonly IClock _clock;

    /// <summary>
    /// Maximum allowed chain depth for automatic transitions.
    /// Prevents infinite loops in recursive transition chains.
    /// </summary>
    private const int MaxChainDepth = 50;

    /// <summary>
    /// Pipeline error codes that represent a caller-actionable condition rather than an internal
    /// fault. When a step fails with one of these, the instance is still faulted but the failure is
    /// propagated to the caller so it maps to the intended HTTP status (e.g. 409) instead of being
    /// swallowed into the default "200 + Status=F" outcome. Extend deliberately — each entry must
    /// have a matching non-500 mapping in <c>AddExceptionHandling</c>.
    /// </summary>
    private static readonly HashSet<string> ClientFacingErrorCodes = new(StringComparer.Ordinal)
    {
        WorkflowErrorCodes.ResourceLockConflict,
        WorkflowErrorCodes.ResourceLockRejected,
        WorkflowErrorCodes.InstanceBusy,
    };

    /// <summary>
    /// Step failures that must NOT fault the instance. The step refused to START the work rather than
    /// failing it half-way, so the instance is exactly as it was: faulting it would destroy healthy work
    /// over a condition the caller can simply retry.
    ///
    /// The Busy flip this run took is NOT undone for us — nothing upstream compensates a failure
    /// returned from inside the chain, and the fault path only clears Busy because faulting rewrites the
    /// status. So the chain releases the reservation itself before returning; without that the instance
    /// rests Busy with no owner, which has no automatic recovery on the sync path.
    ///
    /// Extend deliberately — an entry here means "this error never leaves partial state behind".
    /// </summary>
    private static readonly HashSet<string> NonFaultingErrorCodes = new(StringComparer.Ordinal)
    {
        WorkflowErrorCodes.ResourceLockRejected,
    };

    private static bool IsClientFacingError(Error error)
        => error.Code is not null && ClientFacingErrorCodes.Contains(error.Code);

    private static bool IsNonFaultingError(Error error)
        => error.Code is not null && NonFaultingErrorCodes.Contains(error.Code);

    /// <summary>
    /// <see cref="IsNonFaultingError"/> for a hop of the chain. A cancel that took a Faulted instance over has
    /// already changed it — incidents resolved, the failed hop's record closed — so even a refusal of this kind
    /// faults it again rather than handing back a Busy that would settle Active (vnext#1252).
    /// </summary>
    private static bool LeavesTheInstanceUntouched(TransitionExecutionContext context, Error error)
        => IsNonFaultingError(error) && !context.TookOverFaultedInstance;

    /// <summary>
    /// Pipeline-step failures a workflow may REROUTE through its own <c>errorBoundary</c> instead of
    /// faulting. Deliberately narrow: a code belongs here only when the step failed BEFORE changing
    /// anything, so sending the instance down another transition from the state it never left is sound.
    /// A lock conflict is the first such case — the step refuses at <see cref="LifecycleOrder.ResourceLock"/>,
    /// which runs before OnExecute, ChangeState and OnEntry.
    /// </summary>
    private static readonly HashSet<string> BoundaryRoutableErrorCodes = new(StringComparer.Ordinal)
    {
        WorkflowErrorCodes.ResourceLockConflict,
    };

    /// <summary>
    /// Initializes a new instance of the TransitionPipeline.
    /// </summary>
    /// <param name="carriedHeaderPolicy">Filters the request headers that ride the terminal event to the parent; null disables header capture, production DI always supplies it.</param>
    public TransitionPipeline(
        TransitionExecutor executor,
        ContinuationDispatcher continuationDispatcher,
        IInstanceBusyManager busyMarker,
        ITransitionContextFactory contextFactory,
        IInstanceRepository instanceRepository,
        IInstanceJobRepository instanceJobRepository,
        IUnitOfWorkManager uowManager,
        ITransitionValidationService validationService,
        IPipelineProfileResolver profileResolver,
        IStateNotificationScheduler stateNotificationScheduler,
        ITransitionAdmissionService admissionService,
        IInstanceStatusLock statusLock,
        IFileAdmission fileAdmission,
        IHopCommitter hopCommitter,
        IClock clock,
        ILogger<TransitionPipeline> logger,
        ISubItemEventDataResolver? subItemDataResolver = null,
        IErrorBoundaryResolver? errorBoundaryResolver = null,
        ICarriedHeaderPolicy? carriedHeaderPolicy = null,
        ITerminalCleanupDecider? cleanupDecider = null)
    {
        _errorBoundaryResolver = errorBoundaryResolver;
        _carriedHeaderPolicy = carriedHeaderPolicy;
        _cleanupDecider = cleanupDecider;
        _subItemDataResolver = subItemDataResolver;
        _executor = executor;
        _continuationDispatcher = continuationDispatcher;
        _busyMarker = busyMarker;
        _contextFactory = contextFactory;
        _instanceRepository = instanceRepository;
        _instanceJobRepository = instanceJobRepository;
        _uowManager = uowManager;
        _validationService = validationService;
        _profileResolver = profileResolver;
        _stateNotificationScheduler = stateNotificationScheduler;
        _admissionService = admissionService;
        _statusLock = statusLock;
        _fileAdmission = fileAdmission;
        _hopCommitter = hopCommitter;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Executes the transition pipeline: context creation → cheap Busy pre-check → policy
    /// validation → per-kind admission (Normal reserves under the short status lock; cancel/
    /// exit/timeout bypass the Busy check; updateData runs unconditionally; pre-reserved job
    /// re-entries and internal resumes skip the reserve). The chain then runs with no lock —
    /// only the very first request-handling hop is gated.
    /// </summary>
    public async Task<Result<TransitionExecutionContext>> RunAsync(
        WorkflowExecutionContext workflowContext,
        CancellationToken cancellationToken)
    {
        // 1) Create the context WITHOUT validation — the Busy pre-check runs first so a
        //    Busy instance is rejected before any validation work.
        var contextResult = await _contextFactory.CreateAsync(workflowContext, cancellationToken);
        if (!contextResult.IsSuccess)
            return Result<TransitionExecutionContext>.Fail(contextResult.Error);

        var context = contextResult.Value!;
        context.Profile = _profileResolver.Resolve(workflowContext, context);
        context.EnqueueContinuations = workflowContext.EnqueueContinuations;
        context.IsPreReserved = workflowContext.IsPreReserved;
        context.SubflowChainReserved = workflowContext.SubflowChainReserved;
        context.InitialDataPersisted = workflowContext.InitialDataPersisted;
        context.HoldsContinuationClaim = workflowContext.HoldsContinuationClaim;
        // Exactly FileAdmission's skip condition (whatever the profile), taken while the instance is still as
        // the request found it: when it holds, context.Data is never swapped here, so the caller's sync response
        // reads no hop input (a workflow output block's `input` is null, never inline file bytes).
        workflowContext.HopPayloadNotAdmitted = SubflowForwardRule.WillForward(context);

        // 2) Cheap Busy pre-check (aggregate already loaded — no extra round trip). A timer firing
        //    in an interaction wait is the one Normal request that expects Busy: that state parks
        //    the instance Busy on purpose and nobody owns the flag, so the timer skips the pre-check
        //    and takes the Busy over at step 4 instead of being refused.
        var interactionWaitTimer = await IsInteractionWaitTimerAsync(workflowContext, context, cancellationToken);
        if (!interactionWaitTimer)
        {
            var admission = _admissionService.CheckAdmission(context);
            if (!admission.IsSuccess)
                return Result<TransitionExecutionContext>.Fail(admission.Error);
        }

        // 3) Validation. Policy always: state-machine specifications read the CURRENT state, which
        //    changes between hops. Schema only for a request whose payload nobody has validated yet
        //    — this is the sync path's single validation point, the async path having validated at
        //    its accept. A job re-entry (IsPreReserved) carries a payload the accept already
        //    validated, and the start path validates before it persists the instance row and says
        //    so with PayloadSchemaValidated; both skip it rather than re-read the schema component
        //    and re-run the validator over identical bytes.
        var payloadAlreadyValidated = workflowContext.PayloadSchemaValidated || context.IsPreReserved;
        var validationResult = payloadAlreadyValidated
            ? await _validationService.ValidatePolicyAsync(context, cancellationToken)
            : await _validationService.ValidateAsync(context, cancellationToken);
        if (!validationResult.IsSuccess)
            return Result<TransitionExecutionContext>.Fail(validationResult.Error);

        // x-storage: swap file content for handles before anything is recorded (transition body,
        // data, job payload). Only at the request's single validation point — a job re-entry and the
        // start path carry a payload that was already swapped (the async accept / the start before
        // the instance row). A request this parent relays to its active SubFlow is left for the leaf.
        // An older-version parent's relay (ChainReservedRelay) is pre-reserved but was swapped
        // nowhere, so it is swapped here even though IsPreReserved skips the schema.
        if (!payloadAlreadyValidated || workflowContext.ChainReservedRelay)
        {
            var files = await _fileAdmission.ApplyAsync(context, workflowContext, cancellationToken);
            if (!files.IsSuccess)
                return Result<TransitionExecutionContext>.Fail(files.Error);
        }

        if (context.SkipImmediateExecution)
            return Result<TransitionExecutionContext>.Ok(context);

        // 4) Admission by kind — the only place a distributed lock is taken, and only for
        //    the milliseconds of the status check-and-set.
        switch (_admissionService.Classify(context))
        {
            case AdmissionKind.Unconditional:
            {
                // updateData: always accepted, and NEVER a status owner — it neither reserves
                // Busy nor settles it (ResolveAvailable/settlement are owner-gated, SetBusyStep
                // is exempt). The pipeline still runs in full: the data is written, tasks run
                // and auto transitions are evaluated against the fresh data. When an auto
                // transition is satisfied, the continuation boundary in RunChainAsync performs
                // a REAL reserve and the chained transition proceeds as a proper owner. A
                // parent with an open SubFlow correlation short-circuits to data-only in
                // HandleUpdateDataDataOnlyStep.
                context.OwnsStatus = false;
                return await RunChainAsync(context, cancellationToken);
            }

            case AdmissionKind.BypassBusyCheck:
            {
                var takeover = await TakeOverBypassingBusyAsync(context, cancellationToken);
                if (!takeover.IsSuccess)
                    return Result<TransitionExecutionContext>.Fail(takeover.Error);

                context.OwnsStatus = true;
                return await RunChainAsync(context, cancellationToken);
            }

            case AdmissionKind.OwnerReentry:
                // SubFlow resume resumes an already-Busy instance; confirm the busy mark.
                // (Long-poll acknowledge resume is intentionally NOT re-marked: a redundant
                // resume that no-ops must not strand an already-advanced instance in Busy.)
                //
                // The parent of an S SubFlow is Busy for the subflow's whole lifetime, so on the
                // freshly loaded aggregate the confirm is normally a CAS (Active → Busy) that cannot
                // match — one UPDATE and one commit per completion for nothing. Issue it only when
                // the load actually saw the row not Busy.
                if (context.Directives.IsSubFlowResume && !context.Instance.IsBusy)
                    await _busyMarker.MarkBusyAsync(context.InstanceId, cancellationToken);

                context.OwnsStatus = true;
                return await RunChainAsync(context, cancellationToken);

            default: // AdmissionKind.Normal
            {
                // Interaction-wait timer (step 2): the parked Busy has no owner — take it over
                // (idempotent flip under the same short lock) and run as the owner.
                if (interactionWaitTimer)
                {
                    var takeover = await _admissionService.TakeOverAsync(context, cancellationToken);
                    if (!takeover.IsSuccess)
                        return Result<TransitionExecutionContext>.Fail(takeover.Error);

                    context.OwnsStatus = true;
                    _logger.ScheduledTransitionTookOverInteractionWait(
                        context.InstanceId, context.Current.Key, context.TransitionKey);
                    return await RunChainAsync(context, cancellationToken);
                }

                // A Busy parent with an active SubFlow is admitted WITHOUT a reserve: the
                // instance stays Busy for the subflow's lifetime by design, and
                // ForwardToActiveSubflowStep (order 10) relays the request to the subflow,
                // which runs the same admission logic in its own context. It does NOT own the
                // parent's status.
                //
                // No chain reserve here, and none on the async accept either any more: the leaf
                // runs its own admission when the relay reaches it (a client request is proxied
                // there at intake and does not get here at all).
                if (_admissionService.IsSubflowForward(context))
                    return await RunChainAsync(context, cancellationToken);

                var reserve = await _admissionService.ReserveAsync(context, cancellationToken);
                if (!reserve.IsSuccess)
                    return Result<TransitionExecutionContext>.Fail(reserve.Error);

                // The reserve's CAS committed Busy in its own unit of work, after this aggregate was
                // loaded Active. Mirror it here with the tracker's baseline aligned: left to
                // SetBusyStep's in-memory flip, the status rode the transition-record insert as a
                // second, guard-less UPDATE of a value the row already holds.
                await _instanceRepository.AcceptPersistedBusyAsync(context.Instance, cancellationToken);

                context.OwnsStatus = true;
                return await RunChainAsync(context, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The status flip of a cancel / exit / timeout: exempt from the Busy 409, but the flip still goes
    /// through the same short distributed lock — admission marks Busy under it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unless the accept already did it: an async accept flips Busy under its own status lock before
    /// answering the caller, and the job re-enters pre-reserved. Taking the lock again here would only
    /// re-acquire it to re-confirm a flag we already own, putting this path back on two locks per request.
    /// </para>
    /// <para>
    /// A Faulted instance gets here only for the reserved cancel — the context factory admits no other
    /// request to a terminal instance (vnext#1252) — and the intake runs that cancel inline. A job that still
    /// carries one (queued before that rule, or by an entry point that bypasses the intake) is taken over here
    /// too, because the async accept's CAS (Active → Busy) cannot flip a Faulted row: Faulted → Busy,
    /// incidents resolved, the failed hop's open record closed, in one transaction. Before that nothing has
    /// changed, so a cancel refused earlier (validation, availability) leaves the instance Faulted and retryable.
    /// </para>
    /// </remarks>
    private async Task<Result> TakeOverBypassingBusyAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (context.Instance.Status.Equals(InstanceStatus.Faulted))
        {
            // Lost race: a retry or another cancel took the instance first. It is no longer Faulted, so a
            // second attempt — the caller's, or the transition job's own lock-conflict retry — reloads it and
            // cancels whatever that left (or is refused, if it completed).
            if (!await _busyMarker.TryUnfaultIntoBusyAsync(context.Instance, cancellationToken))
                return Result.Fail(WorkflowErrors.InstanceLockConflict(context.InstanceId));

            context.TookOverFaultedInstance = true;
            return Result.Ok();
        }

        return context.IsPreReserved
            ? Result.Ok()
            : await _admissionService.TakeOverAsync(context, cancellationToken);
    }

    /// <summary>
    /// Runs the full transition chain (first + auto-chained) with no held lock: admission has
    /// already reserved the instance (or the request kind is exempt), so the Busy flag carries
    /// mutual exclusion across every hop with zero per-hop overhead.
    /// </summary>
    private async Task<Result<TransitionExecutionContext>> RunChainAsync(
        TransitionExecutionContext initialContext,
        CancellationToken cancellationToken)
    {
        var context = initialContext;
        var hop = 0;
        // A gate winner handed over by IParkedGateRecheck arrives holding the claim; released below like our own.
        var continuationClaimHeld = initialContext.HoldsContinuationClaim;

        try
        {
        while (true)
        {
            hop++;

            // The transaction span already names the FIRST transition (the job span is
            // "TransitionJob.Execute/{key}"; on the sync path the route carries the key), so hop 1
            // needs no span of its own — that redundancy is exactly what the old `transition/{key}`
            // node was. A chained hop is a DIFFERENT transition running under the same transaction,
            // so it gets a group span; without one, two transitions' step spans would sit side by
            // side under one parent with nothing to tell them apart. It also gives
            // TransitionExecutor.EnrichTelemetry a per-hop span to tag, instead of every hop
            // overwriting the transaction's tags.
            using var hopActivity = hop == 1 // skipcq: CS-W1100 — held for its scope; disposing ends the span
                ? null
                : PipelineStepActivityHelper.StartOperationActivity($"Transition.{context.TransitionKey}");

            // Guard: Prevent infinite chain loops
            if (context.ChainDepth > MaxChainDepth)
            {
                _logger.TransitionChainDepthExceeded(context.ChainDepth, MaxChainDepth, context.TransitionKey);
                return await FailChainAsync(context,
                    WorkflowErrors.TransitionChainDepthExceeded(
                        context.ChainDepth, MaxChainDepth, context.TransitionKey),
                    cancellationToken);
            }

            // Execute pipeline steps for this transition
            var pipelineResult = await ExecuteHopStepsAsync(context, cancellationToken);
            if (!pipelineResult.IsSuccess)
            {
                // The caller will see success for most faults (below), so the failure has to be
                // put on the enclosing spans here or the transaction reads as a success.
                // onConflict: Reject — adım işe hiç başlamadı, instance olduğu gibi duruyor.
                // Fault etmek sağlam bir süreci, çağıranın tekrar deneyebileceği bir durum uğruna
                // öldürmek olurdu. Fail dönüyoruz; admission katmanı Busy flip'ini telafi ediyor.
                if (LeavesTheInstanceUntouched(context, pipelineResult.Error))
                {
                    _logger.TransitionRejectedWithoutFaulting(
                        context.InstanceId, context.TransitionKey, pipelineResult.Error.Code);

                    // Hand the status back. The instance is not faulted and no settle runs on this
                    // path, so the Busy this run reserved would otherwise stay forever — the caller
                    // gets its 409 and the instance is wedged. Only when this run owns the status:
                    // a pre-reserved or subflow-forwarded run is holding somebody else's flip.
                    if (context.OwnsStatus)
                        await _admissionService.ReleaseReservationAsync(context, cancellationToken);

                    return Result<TransitionExecutionContext>.Fail(pipelineResult.Error);
                }

                // The workflow may have declared what to do with this failure. When a boundary rule
                // names a transition, the instance is REROUTED instead of faulted: it never left its
                // state (see BoundaryRoutableErrorCodes), so another transition out of that same state
                // is a legitimate continuation, not a patch over broken state. Falls through to the
                // dispatch below, exactly like a normal auto-chain hop.
                if (TryRouteByErrorBoundary(context, pipelineResult.Error))
                {
                    _logger.TransitionReroutedByErrorBoundary(
                        context.InstanceId, context.TransitionKey, pipelineResult.Error.Code,
                        context.Directives.NextTransition?.TransitionKey);
                }
                else
                {
                    Activity.Current.MarkFaultedOnLocalChain(pipelineResult.Error.Code, pipelineResult.Error.Message);

                    await MarkInstanceFaultedAsync(context, pipelineResult.Error, cancellationToken);

                    // The instance is now faulted (F) regardless. For caller-actionable errors
                    // (e.g. ResourceLockConflict) propagate the failure so the HTTP layer returns the
                    // mapped status (409) instead of swallowing it into "200 + Status=F". All other
                    // pipeline faults keep the existing 200 + Status=F behavior.
                    if (IsClientFacingError(pipelineResult.Error))
                        return Result<TransitionExecutionContext>.Fail(pipelineResult.Error);

                    return Result<TransitionExecutionContext>.Ok(context);
                }
            }

            // updateData continuation handoff: updateData never owns the status, so a satisfied
            // auto transition must not advance under a non-owner. Reserve HERE (short status
            // lock) before any dispatch — inline hops inherit the ownership, enqueued hops
            // re-enter as genuinely pre-reserved.
            //
            // When the reserve fails the Busy has one of two meanings, and they must be told
            // apart. A state with automatic transitions PARKS Busy at rest (ResolveAvailableStep
            // deliberately never resolves it) — every fan-in wait state is such a state, its
            // Busy has NO owner, and dropping there would stall the gate forever. A Busy with a
            // LIVE owner shows up as an active transition job for a different transition key
            // (async accept intents and per-hop chain jobs, plus a timer once it is DUE — an
            // armed timer still waiting holds nothing, and counting it dropped the gate of a
            // Busy-subtype wait state whose only job was its own hours-away timeout). Only that
            // case is dropped: the owner is already advancing, and every later updateData
            // re-evaluates against fresher data. Parked
            // Busy is taken over instead (idempotent flip under the same short lock). An
            // in-process sync chain leaves no job row and is invisible to this probe, and there is
            // NO duplicate transition-record guard downstream to catch the loser — only the
            // per-hop policy checks do. Duplicate REQUESTS are stopped one layer up, by the
            // accept-time active-job guard inside the admission lock.
            //
            // Parked Busy has no owner, so the live-owner probe cannot tell two updateData
            // executions of the SAME key apart (each excludes its own key): N children reporting
            // "ready" within milliseconds all satisfied the gate and all took it over, running the
            // same chain N times in parallel (measured: contract domain, all-documents-ready two to
            // three times per contract, duplicated parent notifications and finalize calls). The
            // takeover is therefore gated by a set-based continuation claim — Busy, still in the
            // state this execution's auto transition leaves from, and no unexpired claim. One
            // execution wins; the others drop, because the winner already advances from that state.
            // The claim is released when this chain ends (it may park again in the same gate and a
            // later signal must be able to move it); a crashed owner's claim expires after its TTL.
            var reservedForHandoff = false;
            if (context.Directives.NextTransition is { } handoff
                && !context.OwnsStatus
                && context.IsUpdateDataTransition())
            {
                var reserve = await _admissionService.ReserveAsync(context, cancellationToken);
                var handedOff = reserve.IsSuccess;

                if (!handedOff && !await HasLiveTransitionOwnerAsync(context, cancellationToken))
                {
                    // The state this execution evaluated its auto gate in (an updateData targets $self,
                    // so it is also the instance's persisted CurrentState). No state at all cannot
                    // occur for a parked instance; keep the unclaimed takeover rather than stall.
                    var stateKey = context.Current?.Key ?? context.Instance.CurrentState;
                    var claimed = stateKey is null
                        || await _instanceRepository.TryClaimContinuationAsync(
                            context.InstanceId, stateKey, _clock.UtcNow,
                            InstanceContinuationClaim.DefaultTtl, cancellationToken);

                    if (claimed)
                    {
                        continuationClaimHeld = stateKey is not null;
                        var takeover = await _admissionService.TakeOverAsync(context, cancellationToken);
                        handedOff = takeover.IsSuccess;
                    }
                    else
                    {
                        _logger.UpdateDataContinuationClaimLost(
                            context.InstanceId, context.TransitionKey, handoff.TransitionKey, stateKey);
                    }
                }

                if (handedOff)
                {
                    context.OwnsStatus = true;
                    reservedForHandoff = true;
                    _logger.UpdateDataContinuationReserved(
                        context.InstanceId, context.TransitionKey, handoff.TransitionKey);
                }
                else
                {
                    context.Directives.ConsumeNextTransition();
                    _logger.UpdateDataContinuationDropped(
                        context.InstanceId, context.TransitionKey, handoff.TransitionKey, reserve.Error.Code);
                }
            }

            // A post-commit job marks the handoff boundary. The runner owns executing this
            // remote work after the originating UoW has committed.
            // Do not consume the jobs: it returns the intact directives to the runner.
            if (context.Directives.PostCommitJobs.Count > 0)
            {
                return await CommitHandoffHopAsync(context, cancellationToken);
            }

            // Auto-chain always runs in the awaited pipeline loop, including async entry jobs.
            // Capture before dispatch because the strategy consumes NextTransition.
            var hadNextTransition = context.Directives.NextTransition is not null;

            var continuationResult = await _continuationDispatcher.DispatchAsync(
                ContinuationMode.Inline, context, cancellationToken);
            if (!continuationResult.IsSuccess)
            {
                // Same compensation as the barrier path: a handoff reserve without a live
                // continuation would leave the instance Busy with no owner.
                if (reservedForHandoff)
                    await _admissionService.ReleaseReservationAsync(context, cancellationToken);

                // The hop itself completed; only its continuation could not be built. The hop is written like any
                // completed hop, then the chain ends.
                var completedHop = await CommitHopAsync(
                    context, ct => _hopCommitter.CommitAsync(context.Instance, context.Workflow, cancellationToken: ct), cancellationToken);
                if (!completedHop.IsSuccess)
                    return await FaultUncommittedHopAsync(context, completedHop.Error, cancellationToken);

                return await FailChainAsync(context, continuationResult.Error, cancellationToken);
            }

            if (continuationResult.Value is null)
            {
                return await CommitRestingHopAsync(context, hadNextTransition, cancellationToken);
            }

            // The hop is done and another one follows on the same in-memory instance: this hop's
            // flush lands first, so the next hop starts from a committed state.
            var hopCommit = await CommitHopAsync(
                context,
                ct => _hopCommitter.CommitAsync(context.Instance, context.Workflow, continuesInline: true, ct),
                cancellationToken);
            if (!hopCommit.IsSuccess)
                return await FaultUncommittedHopAsync(context, hopCommit.Error, cancellationToken);

            // Rebuild and validate the next chained transition context (single source of truth).
            var nextContextResult = await CreateAndValidateContextAsync(continuationResult.Value, context, cancellationToken);
            if (!nextContextResult.IsSuccess)
                return await FailChainAsync(context, nextContextResult.Error, cancellationToken);

            context = nextContextResult.Value!;
        }
        }
        finally
        {
            if (continuationClaimHeld)
                await ReleaseContinuationClaimAsync(initialContext.InstanceId);
        }
    }

    /// <summary>
    /// Ends a hop at a post-commit handoff: one flush writes the hop, and the continuation stays intact
    /// so the runner awaits it after the commit and the child handoff.
    /// </summary>
    private async Task<Result<TransitionExecutionContext>> CommitHandoffHopAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // The handoff ends the hop without a settlement, so no Busy release closes it: a same-state
        // hop's pending ModifiedAt stamp is applied here (see TransitionSettlement for the settled path).
        if (context.Directives.ModifiedAtStampPending)
            context.Instance.MarkModified();

        // The child's input mapping, the output mapping and the resume all read the parent from the database: the
        // handoff's flush writes the hop's data (a history: none stage's too) before the runner starts the child.
        var handoffCommit = await CommitHopAsync(
            context, ct => _hopCommitter.CommitAsync(context.Instance, context.Workflow, cancellationToken: ct), cancellationToken);
        if (!handoffCommit.IsSuccess)
            return await FaultUncommittedHopAsync(context, handoffCommit.Error, cancellationToken);

        return Result<TransitionExecutionContext>.Ok(context);
    }

    /// <summary>
    /// Ends the inline chain at a rest point. The deferred status is applied inside the hop's flush: the
    /// guarded Busy→Active release commits in one transaction with the state it rests in, and a lost
    /// guard leaves the status to whoever won it.
    /// </summary>
    private async Task<Result<TransitionExecutionContext>> CommitRestingHopAsync(
        TransitionExecutionContext context,
        bool hadNextTransition,
        CancellationToken cancellationToken)
    {
        // history: none — a one-shot stage must end at Finish (or hand off to a SubFlow).
        if (await SettleHistoryNoneStageAsync(context, cancellationToken))
            return Result<TransitionExecutionContext>.Ok(context);

        var resolvedStatus = context.Directives.ConsumeResolvedStatus();

        // Decided before the flush (the same guard the settlement applies), so a hop that writes data sends the
        // release's CAS in the data write's lock round trip instead of a round trip of its own.
        var release = TransitionSettlement.PlanBusyRelease(context, resolvedStatus);
        var restCommit = await CommitHopAsync(
            context,
            ct => _hopCommitter.CommitAtRestAsync(
                context.Instance,
                context.Workflow,
                release,
                rest => TransitionSettlement.SettleStatusAsync(
                    context, resolvedStatus, _instanceRepository, _logger,
                    chainSettled: !hadNextTransition, rest, release),
                ct),
            cancellationToken);
        if (!restCommit.IsSuccess)
            return await FaultUncommittedHopAsync(context, restCommit.Error, cancellationToken);

        // An external call (the job scheduler): after the commit, never inside it.
        if (!hadNextTransition)
        {
            await TransitionSettlement.ScheduleNotificationAsync(
                context, _stateNotificationScheduler, _logger, cancellationToken);
        }

        context.GateRecheck = DecideGateRecheck(context, hadNextTransition);
        return Result<TransitionExecutionContext>.Ok(context);
    }

    /// <summary>
    /// Whether the gate of the state this run rests in has to be looked at again once the run has committed
    /// (<see cref="ParkedGateRecheck"/>). Costs nothing here: the runner makes the one read.
    /// </summary>
    /// <remarks>
    /// Two sides, one rule — the writer that commits second rechecks:
    /// <list type="bullet">
    /// <item>The owner that PARKS the gate (Busy kept at a state with automatic transitions, none satisfied): its rule
    /// ran on the data it held. If its flush merged onto a head that moved during the hop, or the head moves before
    /// the recheck reads it, an updateData's data landed that the rule never saw.</item>
    /// <item>A non-owning <c>updateData</c>: it evaluated the automatic transitions of the state it LOADED, but its
    /// data write found the instance in another state (read under the row lock) — a chain moved it meanwhile. The gate
    /// of that state never saw this updateData's data unless its own recheck catches it, so this side asks too.</item>
    /// </list>
    /// </remarks>
    private static ParkedGateRecheck? DecideGateRecheck(TransitionExecutionContext context, bool hadNextTransition)
    {
        if (context.OwnsStatus)
        {
            var parked = !hadNextTransition
                         && context.Instance.IsBusy
                         && context.Instance.CurrentState is { } restState
                         && HasRecheckableGate(context.Workflow, restState);
            if (!parked)
                return null;

            var dataMoved = context.Instance.DataBuffer?.FlushedOntoMovedHead == true;
            return new ParkedGateRecheck(
                context.Instance.CurrentState!,
                dataMoved ? null : context.Instance.DataSequence,
                dataMoved,
                RequestingTransitionKey: null);
        }

        if (context.IsUpdateDataTransition()
            && context.Instance.StateAtLastDataWrite is { } persistedState
            && !string.Equals(persistedState, context.Current?.Key, StringComparison.Ordinal)
            && HasRecheckableGate(context.Workflow, persistedState))
        {
            return new ParkedGateRecheck(persistedState, null, DataMoved: true, context.TransitionKey);
        }

        return null;
    }

    /// <summary>
    /// A state whose parked Busy a recheck may take over: it has automatic transitions and is not an AiAgent state
    /// (rule-less exits there must never fire without an in-hop decision).
    /// </summary>
    private static bool HasRecheckableGate(Definitions.Workflow workflow, string stateKey)
        => workflow.States.FirstOrDefault(s => string.Equals(s.Key, stateKey, StringComparison.Ordinal)) is { } state
           && state.StateType != Definitions.StateType.AiAgent
           && state.AutoTransitions.Any();

    /// <summary>
    /// Runs the hop's flush and turns a failure into a <see cref="Result"/>: a flush that throws is a hop
    /// failure like a step that throws (<see cref="TransitionExecutor"/> catches those), never an
    /// exception that leaves the instance Busy with nothing written.
    /// </summary>
    private async Task<Result> CommitHopAsync(
        TransitionExecutionContext context,
        Func<CancellationToken, Task> commit,
        CancellationToken cancellationToken)
    {
        try
        {
            await commit(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.HopCommitFailed(ex, context.InstanceId, context.TransitionKey);
            context.FailureCause = ex;
            return Result.Fail(Error.Failure("HopCommitFailed", ex.Message));
        }

        await ArmFlushedJobsAsync(context, cancellationToken);
        return Result.Ok();
    }

    /// <summary>
    /// Enqueues the jobs the hop armed (<see cref="PipelineDirectives.DeferJobArmUntilFlushed"/>) now that their
    /// tracking rows are committed. The scheduler itself is called after the unit of work completes, as for every
    /// enqueue. The hop is written by then, so a failed enqueue cannot undo it: it is logged, and the job's row stays
    /// for the state function and the cancellation paths, as an arm that the scheduler never accepted.
    /// </summary>
    private async Task ArmFlushedJobsAsync(TransitionExecutionContext context, CancellationToken cancellationToken)
    {
        foreach (var arm in context.Directives.ConsumeJobArms())
        {
            try
            {
                await arm(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.FlushedJobArmFailed(ex, context.InstanceId, context.TransitionKey);
            }
        }
    }

    /// <summary>
    /// Faults the instance after its hop's flush failed. The flush wrote nothing, so the hop is discarded like any
    /// failed hop and the fault is recorded against the last committed state; the caller sees the same 200 +
    /// <c>F</c> as for any other pipeline fault.
    /// </summary>
    private async Task<Result<TransitionExecutionContext>> FaultUncommittedHopAsync(
        TransitionExecutionContext context,
        Error error,
        CancellationToken cancellationToken)
    {
        context.Directives.DiscardActivation();
        Activity.Current.MarkFaultedOnLocalChain(error.Code, error.Message);
        await MarkInstanceFaultedAsync(context, error, cancellationToken);
        return Result<TransitionExecutionContext>.Ok(context);
    }

    /// <summary>
    /// Runs the hop's steps. A reader that reaches this instance by id from inside the hop (a script's
    /// <c>GetFileAsync</c>) sees the hop's pending data, not the pre-hop row the database still holds until the flush.
    /// </summary>
    private async Task<Result> ExecuteHopStepsAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        using (HopDataView.Enter(context.Instance))
        {
            return await _executor.ExecuteOneAsync(context, cancellationToken);
        }
    }

    /// <summary>
    /// Clears this chain's continuation claim. Not bound to the request's cancellation: a cancelled
    /// request must still release, or the gate stays closed until the claim's TTL.
    /// </summary>
    private async Task ReleaseContinuationClaimAsync(Guid instanceId)
    {
        try
        {
            await _instanceRepository.ReleaseContinuationClaimAsync(instanceId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.UpdateDataContinuationClaimReleaseFailed(ex, instanceId);
        }
    }

    /// <summary>
    /// Ends a chain that cannot continue. A <c>history: none</c> instance (vnext#1006) is faulted with the data of its
    /// stage's completed hops written by the fault — returning the failure alone would leave it Busy with nothing
    /// persisted. Every other instance keeps the existing behaviour: the failure is returned.
    /// </summary>
    private async Task<Result<TransitionExecutionContext>> FailChainAsync(
        TransitionExecutionContext context,
        Error error,
        CancellationToken cancellationToken)
    {
        // The flow's history mode, never "is the data buffered": every hop buffers its data now.
        if (!context.Workflow.SuppressesHistory || IsNonFaultingError(error))
            return Result<TransitionExecutionContext>.Fail(error);

        Activity.Current.MarkFaultedOnLocalChain(error.Code, error.Message);
        await MarkInstanceFaultedAsync(context, error, cancellationToken);

        return IsClientFacingError(error)
            ? Result<TransitionExecutionContext>.Fail(error)
            : Result<TransitionExecutionContext>.Ok(context);
    }

    /// <summary>
    /// The rest point of a <c>history: none</c> stage (vnext#1006). A stage that rests completed, with an open
    /// SubFlow, or under a non-owner settles normally; the rest's flush writes its buffer. Any
    /// other rest is a non-Finish state the one-shot flow cannot leave: the hop that got there completed, so it is
    /// written (its state and the stage's data), and the instance is then faulted with <c>HistoryNoneNotTerminal</c>.
    /// Returns true when it faulted.
    /// </summary>
    private async Task<bool> SettleHistoryNoneStageAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // The flow's history mode, never "is the data buffered": every hop buffers its data now.
        if (!context.Workflow.SuppressesHistory || context.Instance.IsCompleted)
            return false;

        // Resting with an open SubFlow, or under a non-owner: the rest's flush writes the buffered data.
        if (!context.OwnsStatus || TransitionSettlement.HasOpenSubFlow(context))
            return false;

        var state = context.Instance.GetCurrentState;
        _logger.HistoryNoneStageFaulted(context.InstanceId, context.WorkflowKey, state);
        var error = WorkflowErrors.HistoryNoneNotTerminal(context.InstanceId, state);

        var restingHop = await CommitHopAsync(
            context, ct => _hopCommitter.CommitAsync(context.Instance, context.Workflow, cancellationToken: ct), cancellationToken);
        if (!restingHop.IsSuccess)
        {
            await FaultUncommittedHopAsync(context, restingHop.Error, cancellationToken);
            return true;
        }

        Activity.Current.MarkFaultedOnLocalChain(error.Code, error.Message);
        await MarkInstanceFaultedAsync(context, error, cancellationToken);
        return true;
    }

    /// <summary>
    /// Whether this execution is a timer firing in an interaction wait (<see cref="State.IsInteractionWait"/>)
    /// whose Busy nobody owns. The author parks the instance Busy there to steer the client and waits
    /// for an outside trigger; the state's scheduled transition is the way out when that trigger never
    /// comes, and a Busy 409 would consume the timer and leave the instance parked for good.
    /// </summary>
    private async Task<bool> IsInteractionWaitTimerAsync(
        WorkflowExecutionContext workflowContext,
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // The inbound trigger, not the definition's: only the timer job itself carries Scheduled.
        if (workflowContext.TriggerType != TriggerType.Scheduled)
            return false;

        // Busy for another reason is never taken over: an open SubFlow owns it for the child's
        // lifetime, and an armed long-poll ack means the pipeline is paused at step 75 and resumes
        // through the acknowledge or its fallback (no timer of this state is armed before that).
        var instance = context.Instance;
        if (!instance.IsBusy
            || instance.HasActiveSubFlow
            || instance.IsAwaitingLongPollAck
            || context.Current is not { IsInteractionWait: true })
            return false;

        return !await HasLiveTransitionOwnerAsync(context, cancellationToken);
    }

    /// <summary>
    /// Whether the instance's Busy has a LIVE owner: an active transition job (async accept
    /// intent, per-hop chain job, or a DUE timer — see <see cref="InstanceJob.IsLiveTransitionOwner"/>;
    /// an armed timer that has not reached its time is not an owner) targeting a DIFFERENT transition
    /// than this execution's own. Rows for this execution's own transition key are its own
    /// accept intent (or a concurrent duplicate of it) — neither is a chain owner. Used by the
    /// updateData continuation handoff to tell owned Busy (drop and let the owner advance)
    /// from parked Busy at an auto-gated rest state (take over, or the gate stalls forever), and
    /// by the interaction-wait timer for the same distinction.
    /// </summary>
    private async Task<bool> HasLiveTransitionOwnerAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        var activeJobs = await _instanceJobRepository.GetListActiveAsync(
            context.InstanceId, cancellationToken);

        var utcNow = _clock.UtcNow;
        return activeJobs.Any(job => job.IsLiveTransitionOwner(context.TransitionKey, utcNow));
    }

    /// <summary>
    /// Asks the workflow's own <c>errorBoundary</c> what to do with a routable step failure and, when a
    /// rule names a transition, requests it as the chain's next hop. Returns whether the failure was
    /// rerouted; <c>false</c> leaves the caller on the fault path untouched.
    ///
    /// Only <see cref="BoundaryRoutableErrorCodes"/> reach here, so "reroute" never papers over partial
    /// state. The boundary chain is the same one task failures use — state level first, then global —
    /// which is what lets a domain write ONE rule (e.g. <c>errorCodes: ["Execution:200010"]</c>) and have
    /// both its task errors and its lock conflicts honour it.
    ///
    /// An incident is recorded so the reroute is visible: without it the instance would move on with no
    /// trace of why, and the first question after an incident-free reroute is always "what happened?".
    /// The hop is requested with <see cref="TransitionRequestReasons.ErrorBoundary"/>, which also makes
    /// FinalizeTransitionStep resolve that incident once the reroute lands.
    ///
    /// DEPENDENCY — the ErrorBoundary pipeline profile must keep running the Schedule step. The whole
    /// point of a reroute is usually "park somewhere and come back", and parking means arming a timer on
    /// the target state. vnext#842 proposes excluding Auto AND Schedule from that profile: excluding Auto
    /// is right (it stops cascading error handling), excluding Schedule would silently strand every
    /// timer-based recovery — the instance would reach its waiting state and never leave it.
    /// </summary>
    private bool TryRouteByErrorBoundary(TransitionExecutionContext context, Error error)
    {
        if (_errorBoundaryResolver is null || error.Code is null || !BoundaryRoutableErrorCodes.Contains(error.Code))
            return false;

        var currentState = context.Workflow.GetState(context.Instance.GetCurrentState).Value;

        var resolution = _errorBoundaryResolver.Resolve(
            new NormalizedError
            {
                Code = error.Code,
                Layer = ErrorLayer.Pipeline,
                Message = error.Message,
                Source = ErrorSource.ResultFailure,
                OriginalCode = error.Code,
                IsTransient = true,
            },
            taskBoundary: null,
            stateBoundary: currentState?.ErrorBoundary,
            globalBoundary: context.Workflow.ErrorBoundary);

        if (!resolution.IsHandled || string.IsNullOrWhiteSpace(resolution.TransitionKey))
            return false;

        context.Instance.AddIncident(InstanceIncidentFactory.Create(
            state: context.Instance.GetCurrentState,
            transition: context.TransitionKey,
            taskKey: null,   // a pipeline step, not a task
            message: error.Message ?? error.Code,
            errorCode: error.Code,
            errorLayer: ErrorLayer.Pipeline.ToString(),
            boundaryAction: resolution.Action.ToString(),
            boundaryLevel: resolution.ResolvedAtLevel?.ToString(),
            traceId: context.TraceId));

        context.Directives.RequestNextTransition(
            new NextTransitionRequest(resolution.TransitionKey!, TransitionRequestReasons.ErrorBoundary));

        return true;
    }

    /// <summary>
    /// Creates and validates a transition context from a workflow context.
    /// Used by auto-chain iterations (the initial entry runs the admission prologue instead).
    /// </summary>
    private async Task<Result<TransitionExecutionContext>> CreateAndValidateContextAsync(
        WorkflowExecutionContext workflowContext,
        TransitionExecutionContext previous,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Only this in-loop path reuses tracked entities. Runner/post-commit/retry entries still
        // call CreateAsync in their new scope and rehydrate authoritative state.
        // Preserve GetActiveAsync's terminal guard without issuing another aggregate query.
        if (previous.Instance.IsCompleted)
            return Result<TransitionExecutionContext>.Fail(Error.Validation(
                WorkflowErrorCodes.InstanceCompleted,
                $"Instance {previous.InstanceId} is already completed with status: {previous.Instance.Status.Code}",
                workflowContext.InstanceId));

        var contextResult = _contextFactory.CreateFromPreloaded(
            workflowContext, previous.Workflow, previous.Instance);
        if (!contextResult.IsSuccess)
            return Result<TransitionExecutionContext>.Fail(contextResult.Error);

        var context = contextResult.Value!;

        // Policy-only: state-machine specifications re-run on every hop because the current
        // state changes between auto-chain iterations. Schema validation, by contrast, runs
        // once at the request intake (HTTP app service, async accept, event delivery, start)
        // — every pipeline entry is either such an intake's dispatch or a system-generated
        // hop whose payload was produced by the engine itself.
        var validationResult = await _validationService.ValidatePolicyAsync(context, cancellationToken);
        if (!validationResult.IsSuccess)
            return Result<TransitionExecutionContext>.Fail(validationResult.Error);

        context.Profile = _profileResolver.Resolve(workflowContext, context);
        context.EnqueueContinuations = workflowContext.EnqueueContinuations;
        context.IsPreReserved = workflowContext.IsPreReserved;
        context.SubflowChainReserved = workflowContext.SubflowChainReserved;
        context.OwnsStatus = workflowContext.OwnsStatus;
        return Result<TransitionExecutionContext>.Ok(context);
    }

    /// <summary>
    /// Marks the workflow instance as faulted. Whatever the failed hop did is discarded first — nothing of it is
    /// written (single-commit hop): the instance stays at its last committed state and data. The fault flip is
    /// serialized under the short status lock (best effort — on acquisition failure it proceeds unguarded, because
    /// leaving a failed pipeline invisible is worse than a narrow double-write window). The fault itself is written by
    /// <see cref="PersistFaultAsync"/>, and the run's <see cref="TransitionExecutionContext.Instance"/> becomes the
    /// faulted instance it wrote, so the response shows what the database holds.
    /// </summary>
    private async Task MarkInstanceFaultedAsync(
        TransitionExecutionContext context,
        Error error,
        CancellationToken callerCancellationToken)
    {
        // The fault write is a compensation: it exists because the run failed, often because the
        // caller's token was cancelled (client disconnect). It runs on its own bounded token, so an
        // abandoned request cannot leave the instance stranded Busy.
        _ = callerCancellationToken;
        using var compensation = CompensationCancellation.Create();
        var cancellationToken = compensation.Token;

        _logger.InstanceFaultedDueToPipelineError(context.InstanceId, error.Code, error.Message, context.FailureCause);

        // The failure path's own rest point: a status lock, a fresh unit of work, a reload and a
        // commit that used to run unnamed after the failing step's span had already closed.
        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "Instance.Fault", context.TransitionKey);
        activity.SetResultError(error.Code, error.Message);

        await using var statusScope = await _statusLock.AcquireAsync(context.LockKey, cancellationToken); // skipcq: CS-W1100 — held for its scope; disposing releases the lock


        // The failed hop is discarded: its tracked changes leave this unit of work (which commits after the fault),
        // its data appends, journal, incidents and events leave the aggregate, and the work it queued for after the
        // commit is dropped. What the fault writes in their place comes back.
        var discarded = await _hopCommitter.DiscardAsync(context.Instance, UnwrittenRecordOf(context), cancellationToken);
        context.Directives.ConsumeDeferredEvents();
        context.Directives.ConsumePostCommitJobs();
        context.Directives.ConsumeJobArms();
        context.Directives.ConsumeNextTransition();

        // Decided HERE, on the failed hop's own unit of work, not inside PersistFaultAsync's RequiresNew scope: a job
        // row an earlier hop of this unit of work wrote may still be uncommitted (a transactional unit of work commits
        // after the fault) and only this scope can see it. After the discard, so the jobs the failed hop only staged
        // (gone with it) are not counted. A probe the failed transaction can no longer run throws, and that answers
        // "raise the event".
        var publishCleanup = await IsFaultCleanupNeededAsync(context, cancellationToken);

        // A faulted instance has no parked gate: nothing for TransitionRunner to recheck after the fault.
        context.GateRecheck = null;

        var (instance, commitContext) = await PersistFaultAsync(context, error, discarded, publishCleanup, cancellationToken);

        // The aggregate the pipeline ran on holds the failed hop's in-memory work (a state it never committed, Busy, or
        // Active for an updateData or a cancel) and is no longer tracked. The sync response is built from the
        // context's instance (vnext#1252), so it becomes the faulted one, as written.
        context.Instance = instance;

        // Faulted is a rest point the client observes, so the activation episode closes here —
        // after the commit, like every other rest point. Regardless of OwnsStatus: whatever this
        // execution owned, the instance now rests Faulted because of it.
        ActivationActivity.Emit(
            PipelineStepActivityHelper.ActivitySource,
            TelemetryConstants.ActivationOutcomes.Faulted,
            context.InstanceId,
            context.Domain,
            context.WorkflowKey,
            context.TransitionKey,
            instance.GetCurrentState,
            settlingCommit: commitContext);

        _logger.InstanceFaultedSuccessfully(context.InstanceId);
    }

    /// <summary>
    /// Whether the fault must raise <c>InstanceFaultedCleanupEvent</c>. No decider, or a context without a
    /// definition or instance, keeps the old behaviour: always raise it.
    /// </summary>
    private async Task<bool> IsFaultCleanupNeededAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (_cleanupDecider is null || context.Workflow is null || context.Instance is null)
            return true;

        var reason = await _cleanupDecider.DecideAsync(
            context.Instance, context.Workflow, terminalState: null, cancellationToken);
        return reason.RequiresCleanup();
    }

    /// <summary>
    /// Writes the fault in a unit of work of its own and returns the copy it faulted with the commit's span context.
    /// Uses a RequiresNew scope: the flow's unit of work holds nothing of the discarded hop any more, and the fault is
    /// one transaction (<see cref="IHopCommitter.CommitFaultAsync"/>) — the stage's data (<c>history: none</c>), the
    /// reload faulted with the failure's incident, the failed hop's record and journal rows.
    /// </summary>
    private async Task<(Instance Faulted, ActivityContext Commit)> PersistFaultAsync(
        TransitionExecutionContext context,
        Error error,
        DiscardedHop discarded,
        bool publishCleanup,
        CancellationToken cancellationToken)
    {
        await using var faultUow = _uowManager.Begin(
            new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });

        var hopInstance = context.Instance;
        var instance = await _hopCommitter.CommitFaultAsync(
            hopInstance,
            discarded,
            context.Workflow,
            ct => FaultReloadedAsync(context, hopInstance, error, discarded.Incidents, publishCleanup, ct),
            cancellationToken);
        return (instance, await CommitFaultAsync(faultUow, context.TransitionKey, cancellationToken));
    }

    /// <summary>
    /// Reloads the instance on the fault's unit of work — its last committed state and data — records the failure's
    /// incident on it and faults it.
    /// </summary>
    /// <remarks>
    /// One failure, one incident: the incident the failed hop recorded (a boundary's verdict, an unhandled task
    /// failure) is moved onto the reload. Only a failure that recorded nothing — a pipeline error with no task error
    /// behind it (resource-lock conflict, chain depth, policy/schema rejections), a failed flush, an unhandled
    /// non-blocking-failure fault — gets the fallback pipeline incident, and not when one is already active.
    /// </remarks>
    private async Task<Instance> FaultReloadedAsync(
        TransitionExecutionContext context,
        Instance hopInstance,
        Error error,
        IReadOnlyList<InstanceIncident> hopIncidents,
        bool publishCleanup,
        CancellationToken cancellationToken)
    {
        // Narrow shape on purpose: Fault() walks the correlations for the child-fault cascade and puts LatestData in
        // the event payload — FindWithAllCorrelationsAndDataAsync covers both as split queries, where
        // FindAsync(id, includeDetails: true) produced one cartesian JOIN over DataList × Correlations.
        var instance = await _instanceRepository.FindWithAllCorrelationsAndDataAsync(context.InstanceId, cancellationToken)
                       ?? hopInstance;

        // When an incident is already active it must be on the aggregate: Fault() copies it into the
        // upward InstanceSubFaultedEvent payload. No query when the flag is false.
        await _instanceRepository.LoadActiveIncidentsAsync(instance, cancellationToken);

        foreach (var incident in hopIncidents)
            instance.AddIncident(incident);

        if (hopIncidents.Count == 0 && !instance.HasActiveIncident)
        {
            var incident = InstanceIncidentFactory.Create(
                state: instance.GetCurrentState,
                transition: context.TransitionKey,
                taskKey: null,
                message: error.Message ?? "Unhandled pipeline error",
                errorCode: error.Code ?? "Pipeline:Unhandled",
                errorLayer: "Pipeline",
                stackTrace: context.FailureCause?.ToString(),
                traceId: context.TraceId);

            instance.AddIncident(incident);
            _logger.IncidentRecorded(instance.Id, incident.State, incident.Transition, incident.ErrorCode, incident.BoundaryAction);
        }

        // The reload may carry a resource lock the pipeline's copy does not (and the reverse): either one
        // keeps the event, which is the release backstop on a fault — nothing releases in-request here.
        instance.Fault(context.Domain, context.CallerMode == ExecMode.Sync,
            subItemData: await _subItemDataResolver.ResolveOrStoredAsync(instance, cancellationToken),
            carriedHeaders: _carriedHeaderPolicy?.Capture(context.Headers),
            publishCleanup: publishCleanup || instance.GetTrackedResourceLocks().Count > 0);
        return instance;
    }

    /// <summary>
    /// The failed hop's transition record, for the fault to write unfinished — the shape retry looks for. None for a
    /// <c>history: none</c> flow, which keeps no record; a record already in the database is filtered out by the
    /// committer.
    /// </summary>
    private static InstanceTransition? UnwrittenRecordOf(TransitionExecutionContext context)
        => !context.Workflow.SuppressesHistory
           && context.Items.TryGetValue(WellKnownItems.InstanceTransition, out var item)
           && item is InstanceTransition record
            ? record
            : null;

    /// <summary>
    /// Commits the fault under its own span and returns that span's context, which the activation episode
    /// names as its settling commit.
    /// </summary>
    private static async Task<ActivityContext> CommitFaultAsync(
        IUnitOfWork faultUow,
        string transitionKey,
        CancellationToken cancellationToken)
    {
        using var commitActivity = PipelineStepActivityHelper.StartTransitionActivity("Uow.Commit", transitionKey);
        await faultUow.CommitAsync(cancellationToken);
        return commitActivity?.Context ?? default;
    }
}

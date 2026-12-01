using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.Cancellation;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Admission;

/// <inheritdoc />
/// <remarks>
/// Ordering invariant: every status flip performed here commits inside the busy manager's
/// RequiresNew UoW while the short status lock is still held — the flip is durable before the
/// lock releases, so a competing admission can never observe a stale status.
/// </remarks>
public sealed class TransitionAdmissionService(
    IInstanceStatusLock statusLock,
    IInstanceBusyManager busyManager,
    ILogger<TransitionAdmissionService> logger) : ITransitionAdmissionService
{
    /// <inheritdoc />
    public AdmissionKind Classify(TransitionExecutionContext context)
    {
        // Well-known kinds resolve from the definition + key — shared with ClassifyKey so the
        // app-service fast-fail and the pipeline prologue can never disagree.
        if (context.Transition?.Key is { } key)
        {
            var wellKnown = ClassifyKey(context.Workflow, key);
            if (wellKnown != AdmissionKind.Normal)
                return wellKnown;
        }

        if (context.Directives.IsTimeoutTransition)
            return AdmissionKind.BypassBusyCheck;

        // A SubProcess wake (vnext#1259) never owns the status: like updateData it only evaluates, and a winner is
        // handed off through the reserve / parked-claim compare-and-sets at the continuation boundary. It must not
        // fall into the OwnerReentry branch below — that one takes a Busy parent over without asking (R3).
        if (context.Directives.IsSubProcessWake)
            return AdmissionKind.Unconditional;

        // A subflow error-boundary transition resumes the parent under the Busy ownership that
        // the blocking subflow established for its lifetime. Treating it as Normal would reject
        // the expected Busy parent after the correlation is completed (and therefore no longer
        // qualifies for subflow forwarding). Scope this exemption specifically to error-boundary
        // transitions: IsReentry also covers timers and retries, which must retain their own
        // admission semantics.
        if (context.IsErrorBoundaryTransition)
            return AdmissionKind.OwnerReentry;

        // Subflow resume / long-poll ack resume own the Busy instance by directive; a
        // background-job re-entry (async accept or chain continuation) owns it because the
        // accept already reserved it. Shared transitions and state transitions classify as
        // Normal — they are subject to the Busy 409.
        if (context.Directives.IsInternalResume || context.IsPreReserved)
            return AdmissionKind.OwnerReentry;

        return AdmissionKind.Normal;
    }

    /// <inheritdoc />
    public AdmissionKind ClassifyKey(Definitions.Workflow workflow, string transitionKey)
    {
        if (Matches(transitionKey, WellKnownTransitionKeys.UpdateData, workflow.UpdateData?.Key))
            return AdmissionKind.Unconditional;

        if (Matches(transitionKey, WellKnownTransitionKeys.Cancel, workflow.Cancel?.Key)
            || Matches(transitionKey, WellKnownTransitionKeys.Exit, workflow.Exit?.Key))
            return AdmissionKind.BypassBusyCheck;

        return AdmissionKind.Normal;

        // Same matching rules as the TransitionExecutionContext extensions: the reserved alias
        // (accepted on the request side) or the workflow's configured key, OrdinalIgnoreCase.
        static bool Matches(string requested, string alias, string? configuredKey)
            => requested.Equals(alias, StringComparison.OrdinalIgnoreCase)
               || (configuredKey is not null
                   && configuredKey.Equals(requested, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    public bool IsSubflowForward(TransitionExecutionContext context)
        => Classify(context) == AdmissionKind.Normal
           && context.Instance.IsBusy
           && context.Instance.HasActiveSubFlow;

    /// <inheritdoc />
    public Result CheckAdmission(TransitionExecutionContext context)
    {
        if (Classify(context) != AdmissionKind.Normal)
            return Result.Ok();

        if (context.Instance.IsBusy)
        {
            // A Busy parent with an open SubFlow is not a conflict: the request is admitted and
            // ForwardToActiveSubflowStep relays it to the subflow, which runs its own admission.
            if (context.Instance.HasActiveSubFlow)
                return Result.Ok();

            logger.TransitionRejectedInstanceBusy(context.InstanceId, context.TransitionKey);
            return Result.Fail(WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey));
        }

        return Result.Ok();
    }

    /// <inheritdoc />
    public async Task<Result> AcceptAsync(
        TransitionExecutionContext context,
        Func<AcceptFlip, CancellationToken, Task<Result>> underLock,
        CancellationToken cancellationToken = default)
    {
        // updateData accepts UNCONDITIONALLY and in PARALLEL — no lock, mirroring the sync path
        // (TransitionPipeline's Unconditional case never locked). The lock's only job here is to
        // serialize the status flip with the duplicate-job guard, and updateData has neither: it
        // is status-neutral (flip = None), and the guard does not apply to it — N simultaneous
        // updateData requests with the same logical identity are LEGITIMATE, each carrying its
        // own payload, and the enqueue is collision-free by construction (job id/name are unique
        // per request). Instance-data writes are serialized downstream by the per-instance write
        // funnel. Taking the lock anyway made N parallel notifiers fight over the parent's key
        // and pushed every loser into its error-boundary retry ladder for nothing.
        if (Classify(context) == AdmissionKind.Unconditional)
            return await underLock(AcceptFlip.None, cancellationToken);

        await using var scope = await statusLock.AcquireAsync(context.LockKey, cancellationToken);
        if (!scope.IsAcquired)
            return Result.Fail(WorkflowErrors.InstanceLockConflict(context.InstanceId));

        var flipResult = await FlipUnderLockAsync(context, cancellationToken);
        if (!flipResult.IsSuccess)
            return Result.Fail(flipResult.Error);

        var flip = flipResult.Value;

        Result outcome;
        try
        {
            outcome = await underLock(flip, cancellationToken);
        }
        catch
        {
            // A throwing enqueue strands the flip exactly as a failed one does.
            await CompensateUnderLockAsync(context, flip, cancellationToken);
            throw;
        }

        if (!outcome.IsSuccess)
            await CompensateUnderLockAsync(context, flip, cancellationToken);

        return outcome;
    }

    /// <summary>
    /// Performs the status flip the request's kind calls for. Runs with the status lock already
    /// held, so it talks to the busy manager directly instead of going through
    /// <see cref="ReserveAsync"/> / <see cref="TakeOverAsync"/>, which would try to acquire the
    /// same non-reentrant key again.
    /// </summary>
    private async Task<Result<AcceptFlip>> FlipUnderLockAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // Subflow resume / long-poll ack resume already own the Busy they will run under.
        if (context.Directives.IsInternalResume)
            return Result<AcceptFlip>.Ok(AcceptFlip.None);

        switch (Classify(context))
        {
            // updateData is status-neutral by design, and an owner re-entry already holds the flag.
            case AdmissionKind.Unconditional:
            case AdmissionKind.OwnerReentry:
                return Result<AcceptFlip>.Ok(AcceptFlip.None);

            case AdmissionKind.BypassBusyCheck:
            {
                // cancel / exit / timeout: exempt from the Busy 409, but they DO set the status,
                // so they take the same lock as everything else and flip under it. Idempotent —
                // only a flip we actually performed may be compensated.
                var flipped = await busyManager.MarkBusyAsync(context.InstanceId, cancellationToken);
                logger.InstanceBusyReserved(context.InstanceId, context.TransitionKey);
                return Result<AcceptFlip>.Ok(flipped ? AcceptFlip.TakenOver : AcceptFlip.None);
            }

            default: // AdmissionKind.Normal
            {
                // The parent is Busy for the subflow's lifetime by design and does not reserve
                // itself, and it no longer reserves the chain below it either: a client transition
                // is proxied to the leaf at intake (SubflowProxyService), and the leaf runs the
                // full admission there. An entry that still reaches the async accept with a
                // forwardable key enqueues a parent job with NO flip and NO chain claim; its forward
                // then runs the leaf's normal admission. Old-version parents that still reserve the
                // chain are honoured on the receiving side (TransitionInput.ChainReserved).
                if (IsSubflowForward(context))
                    return Result<AcceptFlip>.Ok(AcceptFlip.None);

                var admission = CheckAdmission(context);
                if (!admission.IsSuccess)
                    return Result<AcceptFlip>.Fail(admission.Error);

                var outcome = await busyManager.TryMarkBusyWithPropagationAsync(
                    context.Instance, cancellationToken);

                switch (outcome)
                {
                    case BusyMarkOutcome.Marked:
                        logger.InstanceBusyReserved(context.InstanceId, context.TransitionKey);
                        return Result<AcceptFlip>.Ok(AcceptFlip.Reserved);

                    case BusyMarkOutcome.AlreadyBusy:
                        logger.TransitionRejectedInstanceBusy(context.InstanceId, context.TransitionKey);
                        return Result<AcceptFlip>.Fail(
                            WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey));

                    default: // Skipped — completed or vanished between context creation and accept
                        return Result<AcceptFlip>.Fail(ExecutionErrors.InstanceAlreadyCompleted(
                            context.InstanceId, context.Instance.Status.Description));
                }
            }
        }
    }

    /// <summary>
    /// Undoes an accept's own flip when the work under the lock failed. Talks to the busy manager
    /// directly — the Release* methods acquire the status lock this call still holds.
    /// Never throws: compensation must not mask the original failure.
    /// </summary>
    private async Task CompensateUnderLockAsync(
        TransitionExecutionContext context,
        AcceptFlip flip,
        CancellationToken cancellationToken)
    {
        // Own bounded token: the caller's is typically the cancelled one that got us here.
        using var cts = CompensationCancellation.Create();
        try
        {
            switch (flip)
            {
                case AcceptFlip.Reserved:
                case AcceptFlip.TakenOver:
                    if (await busyManager.TryReleaseAsync(context.InstanceId, cts.Token))
                        logger.InstanceStatusSettled(context.InstanceId, InstanceStatus.Active.Code);
                    break;
            }
        }
        catch (Exception exception)
        {
            // At accept time no job row exists yet, so nothing recovers a stranded Busy — which is
            // why the release above must run on a live token.
            logger.ReservationReleaseFailed(exception, context.InstanceId);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// No distributed lock: the flip is a set-based CAS
    /// (<see cref="IInstanceRepository.TryMarkBusyAsync(System.Guid,System.Threading.CancellationToken)"/>,
    /// guard in the WHERE), and this path runs nothing else that needs serializing alongside it —
    /// unlike <see cref="AcceptAsync"/>, which also has to serialize the duplicate-active-job
    /// guard's check-then-insert. Postgres's own row lock during the UPDATE is what excludes a
    /// concurrent racer; a distributed lock here would only add latency around a guarantee the
    /// database statement already provides.
    /// </remarks>
    public async Task<Result> ReserveAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        // The Busy CAS (with ancestor propagation) was visible only as bare Db.UPDATE spans, so a
        // sync 409 had no span saying why. Named per kind, outcome as a tag.
        using var activity = StartAdmissionActivity("Admission.Reserve", context);

        // The pipeline loaded this aggregate a moment ago; the busy manager CASes straight away
        // instead of reading the row a second time (it reads only when the CAS loses).
        var outcome = await busyManager.TryMarkBusyWithPropagationAsync(
            context.Instance, cancellationToken);

        switch (outcome)
        {
            case BusyMarkOutcome.Marked:
                activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome, "marked");
                logger.InstanceBusyReserved(context.InstanceId, context.TransitionKey);
                return Result.Ok();

            case BusyMarkOutcome.AlreadyBusy:
                // A rejection, not a fault of this span's operation: the CAS worked and answered.
                activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome, "already_busy");
                logger.TransitionRejectedInstanceBusy(context.InstanceId, context.TransitionKey);
                return Result.Fail(WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey));

            default: // Skipped — completed or vanished between context creation and reserve
                activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome, "skipped");
                return Result.Fail(ExecutionErrors.InstanceAlreadyCompleted(
                    context.InstanceId, context.Instance.Status.Description));
        }
    }

    /// <inheritdoc />
    public async Task<Result> ReserveInStateAsync(
        TransitionExecutionContext context,
        string expectedState,
        CancellationToken cancellationToken = default)
    {
        using var activity = StartAdmissionActivity("Admission.ReserveInState", context);
        var outcome = await busyManager.TryMarkBusyInStateWithPropagationAsync(
            context.Instance, expectedState, cancellationToken);

        if (outcome == BusyMarkOutcome.Marked)
        {
            activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome, "marked");
            logger.InstanceBusyReserved(context.InstanceId, context.TransitionKey);
            return Result.Ok();
        }

        // Busy (an owner, or a parked rest the caller may still claim), moved on, or terminal: not reserved.
        activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome,
            outcome == BusyMarkOutcome.AlreadyBusy ? "already_busy" : "skipped");
        return outcome == BusyMarkOutcome.AlreadyBusy
            ? Result.Fail(WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey))
            : Result.Fail(ExecutionErrors.InstanceAlreadyCompleted(context.InstanceId, context.Instance.Status.Description));
    }

    /// <inheritdoc />
    /// <remarks>
    /// No distributed lock, same reasoning as <see cref="ReserveAsync"/>: the flip is a
    /// set-based CAS and nothing else runs alongside it here.
    /// </remarks>
    public async Task<Result> TakeOverAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        // Exempt from the Busy 409; idempotent when already Busy (the CAS is a no-op). A
        // Completed instance is left untouched — HandleCancelPreflightStep surfaces the terminal
        // error.
        using var activity = StartAdmissionActivity("Admission.TakeOver", context);
        await busyManager.MarkBusyAsync(context.InstanceId, cancellationToken);
        activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome, "marked");
        logger.InstanceBusyReserved(context.InstanceId, context.TransitionKey);
        return Result.Ok();
    }

    /// <inheritdoc />
    public async Task<Result> ReserveSubflowChainAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        using var activity = StartAdmissionActivity("Admission.ReserveSubflowChain", context);

        await using var scope = await statusLock.AcquireAsync(context.LockKey, cancellationToken);
        if (!scope.IsAcquired)
        {
            activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome, "lock_conflict");
            return Result.Fail(WorkflowErrors.InstanceLockConflict(context.InstanceId));
        }

        // MarkBusyWithPropagation, NOT TryMarkBusyWithPropagation: the relay levels are already
        // Busy and the Try- variant deliberately short-circuits on AlreadyBusy (its 409 contract),
        // so it would never reach the leaf — which is the only level the client can observe.
        await busyManager.MarkBusyWithPropagationAsync(context.InstanceId, cancellationToken);
        activity?.SetTag(TelemetryConstants.TagNames.AdmissionOutcome, "marked");

        logger.InstanceBusyReserved(context.InstanceId, context.TransitionKey);
        return Result.Ok();
    }

    private static System.Diagnostics.Activity? StartAdmissionActivity(
        string operationName,
        TransitionExecutionContext context)
    {
        var activity = PipelineStepActivityHelper.StartTransitionActivity(operationName, context.TransitionKey);
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, context.InstanceId.ToString());
        return activity;
    }

    /// <inheritdoc />
    public Task ReleaseSubflowChainAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
        => ReleaseSubflowChainAsync(context.InstanceId, context.LockKey, cancellationToken);

    /// <inheritdoc />
    public async Task ReleaseSubflowChainAsync(
        Guid instanceId,
        string lockKey,
        CancellationToken cancellationToken = default)
    {
        using var cts = CompensationCancellation.Create();
        try
        {
            await using var scope = await statusLock.AcquireAsync(lockKey, cts.Token);
            if (!scope.IsAcquired)
            {
                logger.StatusLockAcquireFailed(lockKey);
                return;
            }

            await busyManager.ReleaseWithPropagationAsync(instanceId, cts.Token);
        }
        catch (Exception exception)
        {
            // Compensation must never mask the original failure. A Busy left behind here is
            // recovered only on the async path, where TransitionJobHandler routes a lock-conflict
            // failure to IJobTimeoutRecoveryService; any other failure has no automatic recovery
            // at all (WorkflowLogs: "Busy has no recovery API"). Manual cancel/exit is the only remedy.
            logger.ReservationReleaseFailed(exception, instanceId);
        }
    }

    /// <inheritdoc />
    public async Task ReleaseReservationAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        using var cts = CompensationCancellation.Create();
        try
        {
            await using var scope = await statusLock.AcquireAsync(context.LockKey, cts.Token);
            if (!scope.IsAcquired)
            {
                logger.StatusLockAcquireFailed(context.LockKey);
                return;
            }

            var released = await busyManager.TryReleaseAsync(context.InstanceId, cts.Token);
            if (released)
                logger.InstanceStatusSettled(context.InstanceId, InstanceStatus.Active.Code);
        }
        catch (Exception exception)
        {
            // Compensation must never mask the original failure. A Busy left behind here is
            // recovered only on the async path, where TransitionJobHandler routes a lock-conflict
            // failure to IJobTimeoutRecoveryService; any other failure has no automatic recovery
            // at all (WorkflowLogs: "Busy has no recovery API"). Manual cancel/exit is the only remedy.
            logger.ReservationReleaseFailed(exception, context.InstanceId);
        }
    }
}

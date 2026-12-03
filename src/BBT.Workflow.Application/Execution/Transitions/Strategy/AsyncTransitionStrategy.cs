using BBT.Workflow.Runtime;
using System.Diagnostics;
using System.Text.Json;
using BBT.Aether.BackgroundJob;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.BackgroundJobs.Handlers;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.BackgroundJobs.Payloads;
using BBT.Workflow.Execution.Continuations;
using BBT.Workflow.Execution.Events;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Files;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Execution.Strategies;

/// <summary>
/// Asynchronous transition execution strategy.
/// Executes transitions as background jobs for better scalability and fault tolerance.
/// <para>
/// The accept takes exactly ONE distributed lock, and it is the same short status lock the sync
/// pipeline uses: <see cref="ITransitionAdmissionService.AcceptAsync"/> acquires
/// <c>ctx.LockKey</c>, performs the kind's status flip (reserve / take-over / nothing), and runs
/// the duplicate-job guard and the durable enqueue while still holding it.
/// The guard shares that critical section because its check-then-insert has no database
/// constraint behind it — it is not a second concern deserving a second lock. Ordering is
/// fast-fail Busy check → validation → lock → flip → guard → enqueue → release, so no lock is
/// held during context creation or schema/policy validation. Callers see the instance Busy the
/// moment the request is accepted.
/// </para>
/// <para>
/// A Busy parent with an active SubFlow is admitted without a reserve — neither of itself (it is
/// Busy for the subflow's lifetime by design) nor of the chain below it. A client transition never
/// gets here for such a parent: <c>SubflowProxyService</c> proxies it to the leaf at intake, and the
/// leaf runs the full admission. An entry that still reaches this strategy with a forwardable key
/// enqueues a parent job without a chain claim, and its forward runs the leaf's normal admission.
/// The only chain claim (<c>TransitionInput.ChainReserved</c>) this strategy still carries is one an
/// older-version parent sent, inherited from <see cref="TransitionExecutionContext.SubflowChainReserved"/>.
/// </para>
/// <para>
/// Enqueue atomicity is governed by <c>WorkflowExecutionOptions.DirectEnqueueContinuations</c>:
/// when ON (default), the durable intent + Dapr schedule commit in one unit of work (transactional
/// enqueue). On Dapr failure the gateway falls back to the transactional outbox. When OFF, the
/// outbox path is always used — the Inbox performs the Dapr enqueue (fully transactional, at the
/// cost of the outbox/inbox poll hop). Both paths use the same <see cref="ITransitionEnqueueGateway"/>.
/// </para>
/// </summary>
public sealed class AsyncTransitionStrategy(
    ITransitionContextFactory ctxFactory,
    IInstanceJobRepository jobRepository,
    ITransitionValidationService validationService,
    IUnitOfWorkManager uowManager,
    ITransitionAdmissionService admissionService,
    ITransitionEnqueueGateway enqueueGateway,
    IFileAdmission fileAdmission,
    IOptions<WorkflowExecutionOptions> executionOptions,
    ILogger<AsyncTransitionStrategy> logger,
    IRuntimeInfoProvider? runtimeInfoProvider = null) : ITransitionStrategy
{
    public ExecMode Mode => ExecMode.Async;

    /// <inheritdoc />
    /// <summary>
    /// Executes transition asynchronously by enqueuing a background job.
    /// Railway chain: Create Context → Validate (schema + policy) → x-storage swap → Set Busy → Enqueue Job → Return Context
    /// </summary>
    /// <remarks>
    /// Validation must run BEFORE lock acquisition and job enqueue so that callers
    /// receive 400 Bad Request for invalid payloads instead of accepting the request,
    /// flipping the instance to Busy, and discovering the schema violation later in
    /// the background job (which would leave the instance in a Faulted state).
    /// This also guarantees correct behavior when callers bypass the AppService
    /// pre-validation guard and invoke the workflow execution service directly.
    /// </remarks>
    public Task<Result<TransitionExecutionContext>> ExecuteAsync(
        WorkflowExecutionContext context,
        CancellationToken cancellationToken)
    {
        var activity = Activity.Current;
        return ctxFactory.CreateAsync(context, cancellationToken)
            .BindAsync(ctx => Task.FromResult(RefuseTransientInput(ctx)))
            .BindAsync(ctx => ValidateAsync(ctx, context.PayloadSchemaValidated, cancellationToken))
            .BindAsync(ctx => ApplyFilesAsync(ctx, context, cancellationToken))
            .BindAsync(ctx => EnqueueJobAndReturnContextAsync(ctx, context, activity, cancellationToken));
    }

    /// <summary>
    /// transientInput (vnext#1237): a queued request is stored with its body (job row, outbox fallback), so a transition that
    /// declares transient input is never accepted here. The intake forces such a transition to run synchronously (publish
    /// requires <c>executionType: "S"</c>; the SubFlow proxy, retry and start are forced), so reaching this is a defect
    /// somewhere upstream — refused before validation, the Busy flip and any write.
    /// </summary>
    private static Result<TransitionExecutionContext> RefuseTransientInput(TransitionExecutionContext ctx)
        => ctx.Transition?.HasTransientInput == true
            ? Result<TransitionExecutionContext>.Fail(WorkflowErrors.TransientInputRequiresSync(ctx.TransitionKey))
            : Result<TransitionExecutionContext>.Ok(ctx);

    /// <summary>
    /// Validates the transition context before any side effects (Busy flip, lock acquisition, job
    /// enqueue). Mirrors the guard in <c>TransitionPipeline.RunAsync</c> for the sync path.
    /// </summary>
    /// <remarks>
    /// Policy is re-validated always — it reads the instance's current state, which the caller may
    /// not have seen. The SCHEMA is skipped when the caller already validated the same payload
    /// against the same transition (the start path, which must validate before persisting the
    /// instance row); re-reading the schema component and re-running the validator over identical
    /// bytes cannot reach a different verdict.
    /// </remarks>
    private async Task<Result<TransitionExecutionContext>> ValidateAsync(
        TransitionExecutionContext ctx,
        bool payloadSchemaValidated,
        CancellationToken cancellationToken)
    {
        var validationResult = payloadSchemaValidated
            ? await validationService.ValidatePolicyAsync(ctx, cancellationToken)
            : await validationService.ValidateAsync(ctx, cancellationToken);
        return validationResult.IsSuccess
            ? Result<TransitionExecutionContext>.Ok(ctx)
            : Result<TransitionExecutionContext>.Fail(validationResult.Error);
    }

    /// <summary>
    /// x-storage swap (spec §3) after validation and before the accept lock, the Busy flip and the
    /// job/outbox rows — the job payload is built from <c>context.Data.Attributes</c>, which the swap
    /// rewrites, so the bytes never reach the job row or the outbox. A store failure answers 503 before
    /// any 202. Skipped when the caller already validated (and so swapped) the payload: the start path.
    /// </summary>
    /// <remarks>
    /// A request this parent relays to its active SubFlow is skipped here
    /// (<c>SubflowForwardRule.WillForward</c>): the leaf owns the swap. A client request is proxied to
    /// the leaf at intake and never gets here; any other entry enqueues a parent job without a chain
    /// claim, so its forward reaches the leaf as a normal request that the leaf admits (and swaps) at
    /// its own validation point. A relay an OLDER parent sends with the chain claim re-enters the leaf
    /// pre-reserved; the leaf's pipeline still swaps it (<c>WorkflowExecutionContext.ChainReservedRelay</c>).
    /// </remarks>
    private async Task<Result<TransitionExecutionContext>> ApplyFilesAsync(
        TransitionExecutionContext ctx,
        WorkflowExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (context.PayloadSchemaValidated)
            return Result<TransitionExecutionContext>.Ok(ctx);

        var files = await fileAdmission.ApplyAsync(ctx, context, cancellationToken);
        return files.IsSuccess
            ? Result<TransitionExecutionContext>.Ok(ctx)
            : Result<TransitionExecutionContext>.Fail(files.Error);
    }

    /// <summary>
    /// Acquires a distributed lock on the instance before processing.
    /// Under the lock: checks for an existing active job (409 if found), then
    /// sets the instance to Busy and enqueues the background job.
    /// If the lock cannot be acquired, returns 409 — mirrors sync pipeline behavior.
    /// </summary>
    private async Task<Result<TransitionExecutionContext>> EnqueueJobAndReturnContextAsync(
        TransitionExecutionContext ctx,
        WorkflowExecutionContext context,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        // One id, one name, built ONCE here: the job name is unique per enqueue (see JobName), so
        // rebuilding it downstream would produce a different string than the row and the scheduler
        // entry. The active-job guard below matches the LOGICAL identity instead (structured
        // columns), which is what "a job for this transition is already queued" actually means.
        var jobId = Guid.NewGuid();
        var sourceStateKey = ctx.Current?.Key ?? string.Empty;
        var jobName = JobName.ForAsyncTransition(
            ctx.InstanceId, sourceStateKey, context.TransitionKey, jobId, runtimeInfoProvider.JobDomain(ctx.Domain));
        EnrichTelemetry(activity, ctx, jobName.Value);

        // Both set inside the under-lock callback, read after it. The handle is non-null only when
        // the direct path recorded the job with arming deferred, i.e. when this method still owes
        // the scheduler a call. The outbox event is captured so that if that deferred arm fails,
        // the accept re-arms the identical job through the transactional outbox instead of releasing
        // the flip — see the arm-failure catch below for why releasing would be unsafe.
        IBackgroundJobArmHandle? armHandle = null;
        TransitionContinuationRequested? outboxEvent = null;

        // updateData (Unconditional) accepts every request, in parallel: no duplicate-job dedupe.
        // Two simultaneous updateData requests share the same logical identity (instance, source
        // state, transition key) yet are BOTH legitimate — each carries its own payload, and
        // dropping one would lose a caller's data. Physical collision is impossible anyway: the
        // job id/name above are unique per enqueue. Admission runs this kind's accept lock-free
        // for the same reason, so the guard would also be an unserialized check-then-insert here.
        var admissionKind = admissionService.Classify(ctx);

        // The accept's ONE distributed lock. Admission takes the status lock on ctx.LockKey,
        // performs the kind's status flip, and runs the callback below while still holding it —
        // the duplicate-job guard is a check-then-insert with no database constraint behind it,
        // so it has to share the critical section with the flip rather than get a lock of its own.
        // (Exception: Unconditional/updateData — no flip, no guard, no lock; see above.)
        var acceptResult = await admissionService.AcceptAsync(
            ctx,
            async (flip, ct) =>
            {
                if (admissionKind != AdmissionKind.Unconditional
                    && await jobRepository.AnyActiveTransitionJobAsync(
                        ctx.InstanceId,
                        JobType.AsyncTransition,
                        jobName.SourceState,
                        ctx.TransitionKey,
                        ct))
                {
                    logger.TransitionJobAlreadyQueued(jobName.Value, ctx.InstanceId, ctx.TransitionKey);
                    return Result.Fail(
                        WorkflowErrors.TransitionJobAlreadyActive(ctx.InstanceId, ctx.TransitionKey));
                }

                // This accept never reserves the chain; the only claim is one INHERITED from an
                // older-version parent's relay (it arrives pre-reserved, so admission performs no
                // flip for it). Carrying it on keeps that older accept's chain reserve claimable at
                // the leaf, which it flipped Busy — dropping it would make the leaf 409 the relay.
                var chainReserved = ctx.SubflowChainReserved;

                var enqueueResult = await EnqueueAndSaveJobAsync(
                    context, ctx, jobName, jobId, activity, chainReserved, ct);

                if (enqueueResult.IsSuccess)
                {
                    armHandle = enqueueResult.Value.Outcome.ArmHandle;
                    outboxEvent = enqueueResult.Value.OutboxEvent;
                    LogEnqueueSuccess(context, jobName.Value);
                    return Result.Ok();
                }

                LogEnqueueFailure(context);
                return Result.Fail(enqueueResult.Error);
            },
            cancellationToken);

        // Arm OUTSIDE the lock: one scheduler call, no database access — the handle carries the
        // payload from the enqueue. Only after a successful accept, so a compensated flip never
        // leaves an armed job behind. A null handle means the outbox relay owns delivery instead.
        if (acceptResult.IsSuccess && armHandle is not null)
        {
            using var armActivity = BackgroundJobActivityHelper.StartArmActivity(jobName);
            try
            {
                await armHandle.ArmAsync(cancellationToken);
                logger.TransitionJobArmedAfterLock(armHandle.JobId);
            }
            catch (Exception ex)
            {
                // The flip and the job row are already committed but the deferred arm failed. Do NOT
                // release the flip: the failure is ambiguous — the scheduler may have registered the
                // job before the client observed the error (a timeout/reset, not a definite reject) —
                // and releasing while the job is live server-side would let it later run against an
                // instance re-admitted to a different owner, breaking single-owner-Busy. Instead
                // fall back to the transactional outbox: the Inbox relay re-arms the SAME job
                // (idempotent by job name), the instance stays Busy until it does, and the request
                // still succeeds (202). This is finding AB-17's own recommended remedy (c). With
                // reference-only payloads the arm message is always small, so this path is reached
                // only by genuine scheduler/infra failures, never by an oversized body.
                armActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                logger.TransitionJobArmFailedFellBackToOutbox(
                    ex, jobName.Value, ctx.InstanceId, ctx.TransitionKey);

                try
                {
                    // CancellationToken.None + its own UoW so the outbox row is staged durably even
                    // if the request aborted; the enqueue's UoW has already committed and closed.
                    await using var fallbackUow = uowManager.Begin(
                        new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
                    await enqueueGateway.PublishOutboxFallbackAsync(outboxEvent!, CancellationToken.None);
                    await fallbackUow.CommitAsync(CancellationToken.None);
                }
                catch (Exception outboxEx)
                {
                    // Scheduler AND outbox both unavailable: the row is committed but nothing will
                    // deliver it. The instance stays Busy for manual recovery — no double-owner risk,
                    // because the flip was never released. Fail the request so the caller retries.
                    logger.TransitionJobArmOutboxFallbackFailed(
                        outboxEx, jobName.Value, ctx.InstanceId, ctx.TransitionKey);
                    var fallbackError = Error.Dependency(
                        WorkflowErrorCodes.Dependency,
                        $"Failed to arm transition job '{jobName.Value}' and its outbox fallback also failed: {outboxEx.Message}",
                        "Dapr");
                    SetActivityError(activity, fallbackError);
                    return Result<TransitionExecutionContext>.Fail(fallbackError);
                }
            }
        }

        var result = acceptResult.IsSuccess
            ? Result<TransitionExecutionContext>.Ok(ctx)
            : Result<TransitionExecutionContext>.Fail(acceptResult.Error);

        SetActivityStatus(activity, result);
        return result;
    }

    /// <summary>
    /// Persists the durable job intent (<see cref="InstanceJob"/>) and delegates the enqueue decision
    /// to <see cref="ITransitionEnqueueGateway"/> — both within a single RequiresNew unit of work so
    /// the intent and the delivery action (Dapr schedule or outbox row) commit atomically.
    /// </summary>
    private async Task<Result<EnqueueAndSaveResult>> EnqueueAndSaveJobAsync(
        WorkflowExecutionContext context,
        TransitionExecutionContext transContext,
        JobName jobName,
        Guid jobId,
        Activity? activity,
        bool subflowChainReserved,
        CancellationToken cancellationToken)
    {
        // The durable half of the accept — job row, delivery decision, commit — runs under the
        // status lock and used to be the unnamed remainder of the server span.
        using var enqueueActivity = PipelineStepActivityHelper.StartTransitionActivity(
            "Transition.Enqueue", transContext.TransitionKey);
        enqueueActivity?.SetTag(TelemetryConstants.TagNames.JobName, jobName.Value);

        // The body travels inline, whatever its size. Aether arms the scheduler with a reference to
        // the job row rather than the row's payload, so an oversized body no longer reaches etcd and
        // no longer fails the arm after the flip and job row have committed (AB-17). vNext therefore
        // needs no size decision, no cap to tune and no second table of its own.
        var requestBody = context.Data?.Attributes;

        var directPayload = BuildDirectPayload(
            context, transContext, jobName.Value, jobId, requestBody, activity, subflowChainReserved);
        var outboxEvent = BuildOutboxEvent(
            context, transContext, jobName, jobId, requestBody, activity, subflowChainReserved);

        // IsTransactional: the job row and the outbox write (if the gateway falls back) must commit as
        // ONE transaction, so a crash between them cannot leave a job row with nothing to deliver it.
        // Safe to make transactional here: arming is deferred, so no external call runs inside the UoW,
        // and the whole block runs under the accept's status lock. Same posture as
        // InstanceCommandAppService.
        await using var uow = uowManager.Begin(
            new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });

        await jobRepository.InsertAsync(
            InstanceJob.Create(
                jobId, jobName, jobId, context.Domain, context.WorkflowKey, transContext.InstanceId),
            true,
            cancellationToken);

        // deferArming: the row must commit under the status lock so the duplicate-job guard's next
        // reader sees it, but the scheduler round-trip must not — it was the dominant term of the
        // lock hold under load. The caller arms once AcceptAsync has released the lock.
        var outcome = await enqueueGateway.EnqueueAsync(
            directPayload, outboxEvent, deferArming: true, cancellationToken: cancellationToken);

        await uow.CommitAsync(cancellationToken);

        enqueueActivity?.SetTag(TelemetryConstants.TagNames.EnqueuePath, outcome.Path.ToString());
        return Result<EnqueueAndSaveResult>.Ok(new EnqueueAndSaveResult(outcome, outboxEvent));
    }

    /// <summary>
    /// The enqueue's two outputs the accept path needs after the lock: the delivery outcome (which
    /// path, plus the deferred arm handle) and the outbox event to fall back to if the arm fails.
    /// </summary>
    private readonly record struct EnqueueAndSaveResult(
        TransitionEnqueueOutcome Outcome,
        TransitionContinuationRequested OutboxEvent);

    /// <summary>
    /// Builds the payload for the direct Dapr enqueue path.
    /// </summary>
    private static TransitionJobPayload BuildDirectPayload(
        WorkflowExecutionContext context,
        TransitionExecutionContext transContext,
        string jobName,
        Guid jobId,
        JsonElement? data,
        Activity? activity,
        bool subflowChainReserved)
    {
        return new TransitionJobPayload
        {
            JobName = jobName,
            InstanceId = transContext.InstanceId,
            TransitionKey = transContext.TransitionKey,
            Domain = transContext.Domain,
            Workflow = transContext.WorkflowKey,
            Version = transContext.Workflow.Version,
            Data = data,
            JobId = jobId,
            RawBody = null, // raw body is not propagated to the background job
            InstanceKey = context.Data?.Key,
            Tags = context.Data?.Tags,
            Headers = context.Headers,
            RouteValues = context.RouteValues,
            ExecutionActor = context.Actor,
            // Carry the caller's TRUE intent, not a hardcoded false. Before #1003 the async strategy only
            // ran when Mode==CallerMode, so false was always right; now a definition can force Mode=Async
            // while the caller asked sync (CallerMode=Sync), and that intent must survive the job boundary
            // so the child's terminal signal reports the way its original caller asked (TransitionJobPayload).
            CallerSync = context.CallerMode == ExecMode.Sync,
            TraceParent = activity?.Id,
            TraceState = activity?.TraceStateString,
            // Anchor = the request's lane (the ASP.NET server span), so this hop and every hop the
            // chain adds after it are siblings under the APM transaction rather than nested.
            TraceRoot = WorkflowTraceLane.Current,
            ParentTraceRoot = WorkflowTraceLane.ParentLane,
            ChainDepth = transContext.ChainDepth,
            LaneSeq = WorkflowTraceLane.NextSeq(),
            // The activation episode opened by this request: the job that brings the instance to
            // rest measures from the request's arrival, not from its own start.
            EpisodeStartedAt = WorkflowTraceLane.Episode?.StartedAt,
            EpisodeTrigger = WorkflowTraceLane.Episode?.Trigger,
            EpisodeTransitionKey = WorkflowTraceLane.Episode?.TransitionKey,
            EpisodeTraceRoot = WorkflowTraceLane.Episode?.TraceRoot,
            CorrelationId = transContext.CorrelationId,
            Stage = context.Data?.Stage,
            SubflowChainReserved = subflowChainReserved
        };
    }

    /// <summary>
    /// Builds the outbox event for the transactional outbox path.
    /// </summary>
    private static TransitionContinuationRequested BuildOutboxEvent(
        WorkflowExecutionContext context,
        TransitionExecutionContext transContext,
        JobName jobName,
        Guid jobId,
        JsonElement? data,
        Activity? activity,
        bool subflowChainReserved)
    {
        return new TransitionContinuationRequested
        {
            InstanceId = transContext.InstanceId,
            Domain = transContext.Domain,
            Flow = transContext.WorkflowKey,
            Version = transContext.Workflow.Version,
            TransitionKey = transContext.TransitionKey,
            JobName = jobName.Value,
            JobId = jobId,
            Data = data,
            InstanceKey = context.Data?.Key,
            Tags = context.Data?.Tags,
            Stage = context.Data?.Stage,
            Headers = context.Headers,
            RouteValues = context.RouteValues,
            ExecutionActor = context.Actor.ToString(),
            TraceParent = activity?.Id,
            TraceState = activity?.TraceStateString,
            TraceRoot = WorkflowTraceLane.Current,
            ParentTraceRoot = WorkflowTraceLane.ParentLane,
            LaneSeq = WorkflowTraceLane.NextSeq(),
            EpisodeStartedAt = WorkflowTraceLane.Episode?.StartedAt,
            EpisodeTrigger = WorkflowTraceLane.Episode?.Trigger,
            EpisodeTransitionKey = WorkflowTraceLane.Episode?.TransitionKey,
            EpisodeTraceRoot = WorkflowTraceLane.Episode?.TraceRoot,
            CorrelationId = transContext.CorrelationId,
            ChainDepth = transContext.ChainDepth,
            SubflowChainReserved = subflowChainReserved,
            // #1003: preserve the caller's real intent across the outbox hop, mirroring BuildDirectPayload.
            // A definition can force Mode=Async while the caller asked sync (CallerMode=Sync); without
            // this the rebuilt payload's CallerSync would default false and the terminal signal would
            // report async for a sync caller.
            CallerSync = context.CallerMode == ExecMode.Sync,
            RootInstanceId = transContext.Instance?.GetRootInstanceId()
        };
    }

    /// <summary>
    /// Logs successful job enqueue.
    /// </summary>
    private void LogEnqueueSuccess(WorkflowExecutionContext context, string jobName)
    {
        logger.TransitionEnqueued(context.TransitionKey, context.InstanceId, jobName);
    }

    /// <summary>
    /// Enriches the activity with telemetry tags and baggage for distributed tracing correlation.
    /// Includes job name for async job correlation.
    /// </summary>
    private static void EnrichTelemetry(
        Activity? activity,
        TransitionExecutionContext ctx,
        string jobName)
    {
        if (activity is null) return;

        // Set tags for current span
        activity.SetTag(TelemetryConstants.TagNames.Domain, ctx.Workflow.Domain);
        activity.SetTag(TelemetryConstants.TagNames.Flow, ctx.Workflow.Key);
        activity.SetTag(TelemetryConstants.TagNames.FlowVersion, ctx.Workflow.Version);
        activity.SetTag(TelemetryConstants.TagNames.InstanceId, ctx.InstanceId);
        activity.SetTag(TelemetryConstants.TagNames.WorkflowInstanceId, ctx.InstanceId.ToString("D").ToLowerInvariant());
        activity.SetTag(TelemetryConstants.TagNames.CorrelationId, ctx.CorrelationId);
        var subject = GetIdentityClaim(ctx.Headers, TelemetryConstants.HeaderNames.Sub);
        var actSub = GetIdentityClaim(ctx.Headers, TelemetryConstants.HeaderNames.ActSub);
        activity.SetTag(TelemetryConstants.TagNames.Sub, subject);
        activity.SetTag(TelemetryConstants.TagNames.ActSub, actSub);
        activity.SetTag(TelemetryConstants.TagNames.TransitionKey, ctx.TransitionKey);
        activity.SetTag(TelemetryConstants.TagNames.JobName, jobName);

        // Set baggage for propagation across service boundaries
        activity.SetBaggage(TelemetryConstants.TagNames.Domain, ctx.Workflow.Domain);
        activity.SetBaggage(TelemetryConstants.TagNames.Flow, ctx.Workflow.Key);
        activity.SetBaggage(TelemetryConstants.TagNames.FlowVersion, BaggageValueFormatter.Format(ctx.Workflow.Version));
        activity.SetBaggage(TelemetryConstants.TagNames.InstanceId, ctx.InstanceId.ToString());
        activity.SetBaggage(TelemetryConstants.TagNames.WorkflowInstanceId, ctx.InstanceId.ToString("D").ToLowerInvariant());
        activity.SetBaggage(TelemetryConstants.TagNames.CorrelationId, ctx.CorrelationId);
        if (subject is not null)
        {
            activity.SetBaggage(TelemetryConstants.TagNames.Sub, subject);
        }
        if (actSub is not null)
        {
            activity.SetBaggage(TelemetryConstants.TagNames.ActSub, actSub);
        }
        activity.SetBaggage(TelemetryConstants.TagNames.TransitionKey, ctx.TransitionKey);
        activity.SetBaggage(TelemetryConstants.TagNames.JobName, jobName);
    }

    private static string? GetIdentityClaim(
        IReadOnlyDictionary<string, string?> headers,
        string headerName)
    {
        var rawValue = headers
            .FirstOrDefault(header => string.Equals(
                header.Key,
                headerName,
                StringComparison.OrdinalIgnoreCase))
            .Value;
        return TelemetryConstants.TryNormalizeIdentityClaim(rawValue, out var normalized)
            ? normalized
            : null;
    }

    /// <summary>
    /// Sets activity status based on result.
    /// </summary>
    private static void SetActivityStatus<T>(Activity? activity, Result<T> result)
    {
        if (activity is null) return;

        if (result.IsSuccess)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            SetActivityError(activity, result.Error);
        }
    }

    /// <summary>
    /// Sets activity error status with error details.
    /// </summary>
    private static void SetActivityError(Activity? activity, Error error)
    {
        if (activity is null) return;

        activity.SetStatus(ActivityStatusCode.Error, error.Message);
        activity.AddTag("error.code", error.Code);
    }

    /// <summary>
    /// Logs failed job enqueue.
    /// </summary>
    private void LogEnqueueFailure(WorkflowExecutionContext context)
    {
        logger.TransitionEnqueueFailed(context.TransitionKey, context.InstanceId);
    }
}

using System.Diagnostics;
using BBT.Aether.Events;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Aether.Users;
using BBT.Workflow.CurrentUser;
using BBT.Workflow.Execution.Cancellation;
using BBT.Workflow.Execution.PostCommit;
using BBT.Workflow.Execution.PostCommit.Relay;
using BBT.Workflow.Instances;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Logging;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Services;

/// <summary>
/// Orchestrates committed transition stages and post-commit continuation handoff.
/// Each stage gets an isolated workflow scope and RequiresNew UoW. Post-commit jobs run only
/// after that scope has committed and disposed; an inline parent continuation starts as another
/// fully isolated stage rather than reusing the pre-handoff tracked aggregate.
/// </summary>
public sealed class TransitionRunner(
    IServiceScopeFactory scopeFactory,
    ILogger<TransitionRunner> logger) : ITransitionRunner
{
    private const int MaxRunnerStages = 50;

    /// <inheritdoc />
    /// <summary>
    /// Runs one or more committed transition stages. A post-commit barrier may hand a fresh
    /// identity-only continuation back to the runner; every such continuation repeats the full
    /// workflow-scope/UoW/core lifecycle.
    /// </summary>
    public async Task<Result<TransitionOutput>> RunAsync(
        WorkflowExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var restRecheck = new SubProcessRestRecheck();
        var result = await RunStagesAsync(context, restRecheck, cancellationToken);
        await RecheckSubProcessEndsAsync(restRecheck, cancellationToken);
        return result;
    }

    private async Task<Result<TransitionOutput>> RunStagesAsync(
        WorkflowExecutionContext context,
        SubProcessRestRecheck restRecheck,
        CancellationToken cancellationToken)
    {
        var stageContext = context;

        // ChainDepth is zero-based, so the configured depth of 50 permits stages 0 through 50.
        // The next continuation (depth 51) is rejected after the final allowed stage commits.
        for (var stage = 0; stage <= MaxRunnerStages; stage++)
        {
            // ExecuteWithScopeAsync does not return until the stage UoW and workflow DI scope
            // have both disposed. TransitionPipeline's own lock already ended when core returned.
            var stageResult = await ExecuteWithScopeAsync(stageContext, cancellationToken);
            restRecheck.Observe(stageContext, stageResult);
            if (!stageResult.IsSuccess)
                return Result<TransitionOutput>.Fail(stageResult.Error);

            var coreOutput = stageResult.Value!;
            if (coreOutput.Continuations.PostCommitJobs.Count == 0)
                return Result<TransitionOutput>.Ok(coreOutput.Output);

            // Capture immutable identity/request data before handlers are allowed to touch the
            // stale execution context's response/directive fields.
            var parentSnapshot = PostCommitParentSnapshot.From(coreOutput.ExecutionContext);
            var coordinationResult = await CoordinatePostCommitAsync(
                parentSnapshot,
                coreOutput.ExecutionContext,
                cancellationToken);
            if (!coordinationResult.IsSuccess)
            {
                // E31. The post-commit work failed and the policy classified the error as the
                // client's, so nothing downstream touches the status — this is the one exit that
                // runs neither Settle nor Fault. What the parent needs depends on WHICH job failed,
                // and the two producers partition the case exactly:
                //
                //   ForwardToSubflowJob  — queued at order 10, which skips to Finalize, so the
                //                          parent changed no state. Release the Busy this run took.
                //   StartSubflowJob      — queued at order 70, downstream of ChangeState, so the
                //                          parent already moved with no child to show for it.
                //                          Fault, which is visible and retryable; releasing would
                //                          advertise a healthy instance that never started a child.
                //
                // Busy has no recovery API (retry requires Faulted), so doing nothing strands every
                // level until a human intervenes. The original error surfaces unchanged either way.
                await CompensateFailedCoordinationAsync(
                    parentSnapshot,
                    coreOutput,
                    coordinationResult.Error,
                    cancellationToken);
                return Result<TransitionOutput>.Fail(coordinationResult.Error);
            }

            var decision = coordinationResult.Value!;
            if (decision.FaultRequest is not null)
            {
                return await MutateParentAsync(
                    "PostCommit.Fault",
                    parentSnapshot,
                    (service, ct) => service.FaultAsync(parentSnapshot, decision.FaultRequest, ct),
                    cancellationToken);
            }

            if (decision.NextContext is not null)
            {
                stageContext = decision.NextContext;
                continue;
            }

            if (IsSettleFreeForwardRelay(context, coreOutput) ||
                IsSettleFreeStartSubflowHandoff(context, coreOutput))
            {
                Activity.Current?.SetTag(TelemetryConstants.TagNames.SettleSkipped, true);
                return Result<TransitionOutput>.Ok(new TransitionOutput
                {
                    Id = parentSnapshot.InstanceId,
                    Status = InstanceStatus.Busy,
                    ExecutedAsync = coreOutput.Output.ExecutedAsync
                });
            }

            if (IsSettleFreeClientHandoff(context, coreOutput))
            {
                // The Status is a placeholder: the caller's response enrichment re-reads the row and
                // takes the status from that read (InstanceOutputBase.StatusFromResponseRead).
                Activity.Current?.SetTag(TelemetryConstants.TagNames.SettleSkipped, true);
                return Result<TransitionOutput>.Ok(new TransitionOutput
                {
                    Id = parentSnapshot.InstanceId,
                    Status = InstanceStatus.Busy,
                    ExecutedAsync = coreOutput.Output.ExecutedAsync,
                    StatusFromResponseRead = true
                });
            }

            // HandoffToChild (and a ContinueParent job with no remaining continuation) settles
            // from a fresh authoritative reload. The old outer NextTransition is never executed.
            return await MutateParentAsync(
                "PostCommit.Settle",
                parentSnapshot,
                (service, ct) => service.SettleAsync(parentSnapshot, coreOutput.Continuations, ct),
                cancellationToken);
        }

        logger.LogWarning(
            "Transition runner stage depth exceeded {MaxStages} for transition {TransitionKey}",
            MaxRunnerStages,
            stageContext.TransitionKey);
        return Result<TransitionOutput>.Fail(
            WorkflowErrors.TransitionChainDepthExceeded(
                MaxRunnerStages + 1,
                MaxRunnerStages,
                stageContext.TransitionKey));
    }

    /// <summary>
    /// Whether this hop is an intermediate level of a SubFlow forward chain that has nothing to
    /// settle. Every level of a nested forward re-runs the pipeline and, on the way back up, used to
    /// take the status lock, reload the parent with its correlations and commit — only for
    /// <c>TransitionSettlement</c> to find the open SubFlow correlation and change nothing (no flip,
    /// no verdict, no <c>sub:state-changed</c>, and no notification, because order 10 marks the hop
    /// terminal so no resolved status exists). Measured on subflow-depth-lab: 4 such settles of
    /// ~5 ms each in a depth-5 transition of ~85 ms.
    /// <para>
    /// All three conditions are required. <b>Identity-only caller</b>: the relay reads only
    /// <c>Status</c>; a client-facing caller still settles, because its response projects the
    /// reloaded aggregate. <b>Forward only</b>: a StartSubflowJob hop moved the parent and must
    /// settle or fault. <b>Child non-terminal</b>: the child's OWN status, as its relay answered it —
    /// Busy or Active means its blocking correlation is still open, so the parent is Busy by the
    /// <c>AddCorrelation</c> invariant and that is the status returned. A terminal child
    /// (Completed/Faulted/Passive) resumed or faulted the parent in another scope, and only a fresh
    /// reload can say where that left it. A concurrent parent-retained cancel/exit settles the parent
    /// itself; the relay above reads Busy instead of Completed, which it only uses to decide whether
    /// to re-read its own parent.
    /// </para>
    /// </summary>
    private static bool IsSettleFreeForwardRelay(WorkflowExecutionContext requestContext, TransitionCoreOutput coreOutput)
    {
        if (!requestContext.IdentityOnlyResponse)
            return false;

        var jobs = coreOutput.Continuations.PostCommitJobs;
        if (jobs.Count == 0 || !jobs.All(job => job is ForwardToSubflowJob))
            return false;

        var response = coreOutput.ExecutionContext.ClientResponse;
        return response is { Error: null, SubflowStatus: { } childStatus } && !childStatus.IsTerminal;
    }

    /// <summary>
    /// Whether this hop is an intermediate level of a nested SubFlow <b>start</b> chain whose
    /// settlement could not change anything. The hop that enters a SubFlow state is marked terminal
    /// by <c>HandleSubFlowStep</c> (skip to Finalize), so <c>ResolveAvailableStep</c> defers no
    /// status and <c>ContinuationSet.ResolvedStatus</c> is null; every inline hop also gets fresh
    /// directives, so no earlier hop's resolved status leaks into it. With no resolved status,
    /// <c>PostCommitParentMutationService.SettleAsync</c> schedules no notification and
    /// <c>TransitionSettlement</c> flips nothing; whether the child is still running (correlation
    /// open — no <c>sub:state-changed</c> either) or completed inline and resumed this parent in
    /// its own scope (parent no longer Busy — no verdict), the settle writes nothing and commits
    /// nothing. Measured on morph-idm zeebe-approval (test, 2026-11-03): nine such settles of
    /// 58 ms average in one request, each a status lock, three SELECTs and an empty commit.
    /// <para>
    /// Same identity-only gate as the forward relay: the caller is <c>SubflowStarter</c>, which reads
    /// only the child's resolved version from the response. A client-facing root still settles,
    /// because its response projects the reloaded aggregate (<c>NeedsLatestDataForSettle</c>). The
    /// one thing skipped is a telemetry-only <c>BusyParked</c>/<c>BusySubtype</c> verdict for a
    /// parent that an inline child resumed into another Busy rest — the resume stage that moved it
    /// there already emitted it.
    /// </para>
    /// </summary>
    private static bool IsSettleFreeStartSubflowHandoff(WorkflowExecutionContext requestContext, TransitionCoreOutput coreOutput)
    {
        if (!requestContext.IdentityOnlyResponse)
            return false;

        var jobs = coreOutput.Continuations.PostCommitJobs;
        return jobs.Count > 0 && jobs.All(job => job is StartSubflowJob);
    }

    /// <summary>
    /// Whether a client-facing caller's post-commit settlement provably cannot write, so it is skipped and
    /// the response's own re-read of the instance supplies the status. Same reasoning as
    /// <see cref="IsSettleFreeStartSubflowHandoff"/>, for the caller that builds its response from its own
    /// re-read of the instance:
    /// <list type="bullet">
    ///   <item><b>Every post-commit job a SubFlow start or forward</b>: the hop entered a SubFlow (order 70,
    ///   skip to Finalize) or forwarded to one (order 10, skip to Finalize).</item>
    ///   <item><b>No resolved status</b>: <c>TransitionSettlement</c> then cannot flip Busy→Active and
    ///   <c>SettleAsync</c> schedules no notification. The fresh settlement context carries default
    ///   directives (no pending <c>ModifiedAt</c> stamp) and a freshly loaded aggregate has no pending
    ///   <c>sub:state-changed</c>, so nothing else can be written either.</item>
    ///   <item><b><see cref="WorkflowExecutionContext.ResponseRereadsInstance"/></b>: only that caller may
    ///   take the status from its re-read. Jobs and inline continuations also run with
    ///   <c>Mode = Sync</c> and read the output's status themselves.</item>
    /// </list>
    /// The one thing a settlement could still produce is a telemetry-only <c>BusyParked</c>/<c>BusySubtype</c>
    /// verdict for a parent that an inline child resumed into another Busy rest, which the resume stage
    /// already emitted (same trade as <see cref="IsSettleFreeStartSubflowHandoff"/>).
    /// <para>
    /// Measured on the core suite before the switch was removed (council session
    /// 2026-11-29-subflow-cost-remaining-items, item 4): 148 such settles, every one <c>vnext.settle.cas=skipped</c>
    /// and none writing; skipping them took a status lock, a reload and an empty commit off each request and
    /// left the suite's results unchanged.
    /// </para>
    /// </summary>
    internal static bool IsSettleFreeClientHandoff(WorkflowExecutionContext requestContext, TransitionCoreOutput coreOutput)
    {
        if (!requestContext.ResponseRereadsInstance || requestContext.IdentityOnlyResponse)
            return false;

        var continuations = coreOutput.Continuations;
        if (continuations.ResolvedStatus is not null)
            return false;

        var jobs = continuations.PostCommitJobs;
        return jobs.Count > 0 && jobs.All(job => job is StartSubflowJob or ForwardToSubflowJob);
    }

    private async Task<Result<PostCommitCoordinationResult>> CoordinatePostCommitAsync(
        PostCommitParentSnapshot snapshot,
        TransitionExecutionContext sourceContext,
        CancellationToken cancellationToken)
    {
        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "PostCommit.Coordinate", sourceContext.TransitionKey);
        // The committed context already holds the definition this stage ran with; the fresh scope
        // reuses it instead of re-resolving the same coordinates from the component cache.
        var result = await scopeFactory.ExecuteWithWorkflowAsync(
            snapshot.Domain,
            snapshot.WorkflowKey,
            snapshot.WorkflowVersion,
            async (sp, ct) =>
            {
                var currentUser = sp.GetRequiredService<ICurrentUser>();
                var coordinator = sp.GetRequiredService<IPostCommitTransitionCoordinator>();
                using (currentUser.ChangeFromHeaders(snapshot.Headers))
                {
                    return await coordinator.CoordinateAsync(sourceContext, ct);
                }
            },
            cancellationToken,
            resolvedWorkflow: sourceContext.Workflow);
        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);

        return result;
    }

    /// <summary>
    /// Compensates a failed post-commit coordination according to the job kind that failed.
    /// </summary>
    private async Task CompensateFailedCoordinationAsync(
        PostCommitParentSnapshot snapshot,
        TransitionCoreOutput coreOutput,
        Error error,
        CancellationToken callerCancellationToken)
    {
        // Compensation runs on its own bounded token: it exists because the run failed, often
        // because the caller's token was cancelled (client disconnect); the caller's token is
        // ignored for cancellation here.
        _ = callerCancellationToken;
        using var compensation = CompensationCancellation.Create();
        var cancellationToken = compensation.Token;

        // ContinuationSet is a non-consuming projection, so the jobs are still readable here even
        // though the coordinator consumed the directives.
        // Testing for ANY StartSubflowJob (rather than the one that actually failed) is safe only
        // because the two post-commit job kinds are disjoint within one hop: ForwardToSubflowJob is
        // queued at order 10 (ForwardToActiveSubflowStep), which sets SkipToOrder = Finalize, so the
        // order-70 StartSubflowJob (HandleSubFlowStep) can never also be queued in the same run.
        var startedSubflow = coreOutput.Continuations.PostCommitJobs.OfType<StartSubflowJob>().Any();

        if (startedSubflow)
        {
            // A lost CAS on the start hop yields no verdict: the level that actually flipped Busy
            // is the one responsible for compensating it, not this one.
            // Defensive: not known to be reachable today. OwnsStatus is false only for updateData
            // (HandleSubFlowStep short-circuits before order 70 for it) and for the
            // IsSubflowForward branch (ForwardToActiveSubflowStep skips to Finalize before order 70,
            // or — for a parent shared transition — SharedTransitionTargetSelfWhenInSubFlowSpecification
            // forces target=$self and HandleSubFlowStep's same-state idempotent check takes the
            // no-new-job path), so a StartSubflowJob and OwnsStatus == false cannot coincide today;
            // pinned by RunAsync_WhenStartSubflowCoordinationFails_AndContextDoesNotOwnStatus_CompensatesNothing.
            if (!coreOutput.ExecutionContext.OwnsStatus)
                return;

            logger.SubflowStartCoordinationFaulted(snapshot.InstanceId, snapshot.TransitionKey, error.Code);
            var faultResult = await MutateParentAsync(
                "PostCommit.Fault",
                snapshot,
                (service, ct) => service.FaultAsync(
                    snapshot,
                    new PostCommitFaultRequest(error.Code, error.Message ?? "Post-commit coordination failed"),
                    ct),
                cancellationToken);
            if (!faultResult.IsSuccess)
                logger.PostCommitJobFailed(snapshot.InstanceId, "PostCommit.Fault", faultResult.Error.Message ?? faultResult.Error.Code);
            return;
        }

        // ForwardToSubflowJob: order 10 skips to Finalize on failure, so the parent changed no
        // state. Undo exactly what the accept flipped, i.e. only when the accept marked the whole
        // chain Busy down to the leaf. This runtime's accepts never do that any more (the parent
        // proxies to the leaf), so for every new request the flag is false and this is a no-op;
        // it stays for jobs an OLDER runtime's accept enqueued with the chain reserve (in flight
        // across an upgrade, or relayed by an older parent), until the subflow-chain-reserve-claim
        // deprecation is removed. A sync-origin forward never sets the flag, and there is no other
        // Busy of this run's own to release on this path.
        await ReleaseChainReserveAsync(
            snapshot, coreOutput.ExecutionContext.SubflowChainReserved, error, cancellationToken);
    }

    /// <summary>
    /// Compensates an accept-time subflow chain reserve after post-commit work failed without a
    /// fault request. Only an older runtime's accept still takes that reserve (legacy claim, kept
    /// for in-flight jobs and older parents).
    /// <para>
    /// Deliberately NOT run on the fault path: <c>Instance.Fault</c> already cascades downward,
    /// raising <c>ChildSubflowFaultRequestedEvent</c> for every active SubFlow correlation, so the
    /// children fault instead of stranding. Releasing there would race that cascade and could put
    /// a level back to Active while its fault is still in flight.
    /// </para>
    /// <para>
    /// Identity only crosses the post-commit barrier: the stage scope that built the execution
    /// context is already disposed, so the release takes the instance id and lock key from the
    /// snapshot rather than the stale context. The release acquires the status lock itself and
    /// swallows its own failures — compensation must never mask the error being returned.
    /// </para>
    /// </summary>
    private async Task ReleaseChainReserveAsync(
        PostCommitParentSnapshot snapshot,
        bool subflowChainReserved,
        Error error,
        CancellationToken cancellationToken)
    {
        if (!subflowChainReserved)
            return;

        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "PostCommit.ReleaseChainReserve", snapshot.TransitionKey);
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, snapshot.InstanceId.ToString());

        logger.SubflowChainReserveReleasing(snapshot.InstanceId, snapshot.TransitionKey, error.Code);

        await scopeFactory.ExecuteWithWorkflowAsync(
            snapshot.Domain,
            snapshot.WorkflowKey,
            snapshot.WorkflowVersion,
            async (sp, ct) =>
            {
                var admission = sp.GetRequiredService<ITransitionAdmissionService>();
                await admission.ReleaseSubflowChainAsync(snapshot.InstanceId, snapshot.LockKey, ct);
                return Result<bool>.Ok(true);
            },
            cancellationToken,
            resolvedWorkflow: snapshot.Workflow);
    }

    /// <summary>
    /// Runs one fresh-parent mutation (settle or fault) in its own workflow scope, under a single
    /// <c>PostCommit.Settle</c> / <c>PostCommit.Fault</c> span. Everything the mutation does — the
    /// status lock, the authoritative reload, <c>Transition.Settle</c>, its commit and the release —
    /// used to land directly on the transaction as unrelated siblings after
    /// <c>PostCommit.Coordinate</c>; the span names the phase they belong to.
    /// </summary>
    private async Task<Result<TransitionOutput>> MutateParentAsync(
        string operationName,
        PostCommitParentSnapshot snapshot,
        Func<IPostCommitParentMutationService, CancellationToken, Task<Result<TransitionOutput>>> mutation,
        CancellationToken cancellationToken)
    {
        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            operationName, snapshot.TransitionKey);
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, snapshot.InstanceId.ToString());

        // The snapshot carries the definition across the handoff (see PostCommitParentSnapshot.Workflow),
        // and the mutation service builds its fresh context from it — the scope has nothing to resolve.
        var result = await scopeFactory.ExecuteWithWorkflowAsync(
            snapshot.Domain,
            snapshot.WorkflowKey,
            snapshot.WorkflowVersion,
            async (sp, ct) =>
            {
                var currentUser = sp.GetRequiredService<ICurrentUser>();
                var mutationService = sp.GetRequiredService<IPostCommitParentMutationService>();
                using (currentUser.ChangeFromHeaders(snapshot.Headers))
                {
                    return await mutation(mutationService, ct);
                }
            },
            cancellationToken,
            resolvedWorkflow: snapshot.Workflow);
        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);

        return result;
    }

    /// <summary>
    /// The owner's rest re-check (vnext#1259): a run that owned the parent of a flow that declares
    /// <c>wakeOnSubProcessEnd</c> wakes it once more after its last commit, for any end a wake deferred while this run
    /// owned it — on every exit (rest, post-commit settle or fault, a failed stage that released or faulted the parent),
    /// wherever the parent came to rest. Runs in the parent flow's own workflow scope; never fails the request — the run
    /// already committed.
    /// </summary>
    private async Task RecheckSubProcessEndsAsync(SubProcessRestRecheck restRecheck, CancellationToken cancellationToken)
    {
        // A wake's own winner chain runs through this runner too; that wake loops itself, so no scope is opened for it.
        if (restRecheck.Request is not { } request || SubProcessWakeScope.IsWaking(request.ParentInstanceId))
            return;

        try
        {
            await scopeFactory.ExecuteWithWorkflowAsync(
                request.Domain,
                request.Flow,
                restRecheck.FlowVersion,
                async (sp, ct) =>
                {
                    await sp.GetRequiredService<ISubProcessParentWakeService>().AfterRestAsync(request, ct);
                    return Result.Ok();
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.SubProcessWakeFailed(ex, request.ParentInstanceId, ex.Message);
        }
    }

    /// <summary>
    /// What the rest re-check needs from a run, captured as identity only (no tracked instance crosses the commit): set
    /// once a stage that owned the parent of an opting-in flow committed, or a stage of such a flow failed — a failed
    /// stage may have held the parent before it released or faulted it, and its context is gone.
    /// </summary>
    private sealed class SubProcessRestRecheck
    {
        public SubProcessWakeRequest? Request { get; private set; }

        public string? FlowVersion { get; private set; }

        public void Observe(WorkflowExecutionContext stage, Result<TransitionCoreOutput> result)
        {
            if (Request is not null)
                return;

            if (result.IsSuccess)
            {
                var rested = result.Value!.ExecutionContext;
                if (SubProcessWakeRules.NeedsRestRecheck(rested))
                    Remember(rested.Domain, rested.WorkflowKey, rested.InstanceId, rested.Workflow.Version);
            }
            else if (stage.ResolvedWorkflow is { HasSubProcessWakeStates: true } flow
                     && Guid.TryParse(stage.InstanceId, out var instanceId))
            {
                Remember(stage.Domain, stage.WorkflowKey, instanceId, flow.Version);
            }
        }

        private void Remember(string domain, string flow, Guid instanceId, string? version)
        {
            Request = new SubProcessWakeRequest(domain, flow, instanceId);
            FlowVersion = version;
        }
    }

    /// <summary>
    /// Executes the transition in a new DI scope with RequiresNew UoW.
    /// This ensures complete isolation from any ambient UoW.
    /// Before commit, stages deferred domain events collected during pipeline execution.
    /// Durable hooks run after commit from the UoW completion callback.
    /// Uses the ExecuteWithWorkflowAsync extension for scope + workflow loading.
    /// </summary>
    private Task<Result<TransitionCoreOutput>> ExecuteWithScopeAsync(
        WorkflowExecutionContext context,
        CancellationToken cancellationToken)
    {
        // The context is handed in as the carrier: it may already hold the definition the intake
        // resolved, and when it does not, the scope's own load lands on it so the pipeline's
        // context factory reuses it instead of resolving the same flow a third time.
        return scopeFactory.ExecuteWithWorkflowAsync(context.Domain, context.WorkflowKey, context.WorkflowVersion,
            async (sp, ct) =>
            {
                var uowManager = sp.GetRequiredService<IUnitOfWorkManager>();
                var core = sp.GetRequiredService<IWorkflowExecutionCore>();
                var currentUser = sp.GetRequiredService<ICurrentUser>();
                var relayDispatcher = sp.GetRequiredService<IPostCommitRelayDispatcher>();
                var faultRelays = sp.GetService<IStageFaultRelayBuffer>();

                using (currentUser.ChangeFromHeaders(context.Headers))
                {
                    await using var uow = uowManager.Begin(
                        new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
                    try
                    {
                        return await RunStageAsync(sp, uowManager, uow, core, relayDispatcher, context, ct);
                    }
                    finally
                    {
                        // A fault the pipeline committed in a unit of work of its own (vnext#1259, A-5): relayed when the
                        // stage ends — after the commit and the stage's own relay on success, at once when the stage failed
                        // or threw (no commit follows). Across domains this relay is the fault's only delivery.
                        await RelayStageFaultsAsync(relayDispatcher, faultRelays, ct);
                    }
                }
            }, cancellationToken, carrier: context);
    }

    /// <summary>The body of one stage inside its scope and unit of work: core, deferred events, commit, relay.</summary>
    private async Task<Result<TransitionCoreOutput>> RunStageAsync(
        IServiceProvider sp,
        IUnitOfWorkManager uowManager,
        IUnitOfWork uow,
        IWorkflowExecutionCore core,
        IPostCommitRelayDispatcher relayDispatcher,
        WorkflowExecutionContext context,
        CancellationToken ct)
    {
        var coreResult = await core.ExecuteTransitionCoreAsync(context, ct);
        if (!coreResult.IsSuccess)
            return Result<TransitionCoreOutput>.Fail(coreResult.Error);

        using (PipelineStepActivityHelper.StartTransitionActivity(
                   "Events.PublishDeferred", context.TransitionKey))
        {
            await PublishDeferredEventsAsync(sp, uowManager, coreResult.Value!, ct);
        }

        // The transaction commit — everything the hop wrote reaching the database at
        // once. It sat outside every span, so a slow commit read as time the hop spent
        // nowhere.
        ActivityContext commitContext;
        using (var commitActivity = PipelineStepActivityHelper.StartTransitionActivity(
                   "Uow.Commit", context.TransitionKey))
        {
            await uow.CommitAsync(ct);
            commitContext = commitActivity?.Context ?? default;
        }

        // The activation episode closes HERE, not at Transition.Settle: the settlement's
        // Busy→Active write only becomes visible to a client polling the state function
        // once this commit lands. Emitted while the transaction (job span or server
        // span) is still Activity.Current, parented to the lane anchor with its start
        // backdated to the originating request — see ActivationActivity.
        var executionContext = coreResult.Value!.ExecutionContext;
        if (executionContext.Directives.Activation is { } verdict)
        {
            ActivationActivity.Emit(executionContext, verdict, commitContext);
            if (verdict.CasFlipped)
                Activity.Current?.AddEvent(new ActivityEvent("instance.available.committed"));
        }

        // Post-commit relay: an event whose type has a registered relay is ALSO delivered
        // to its receiver IMMEDIATELY as a command — awaited here so a sync chain's
        // response follows the settled chain, and an async job relays with gap ≈ 0. The
        // outbox rows written pre-commit stay the durable record; the Inbox handlers are
        // the backup, absorbed by ISubItemTerminalGuard for the terminal events and by the
        // per-sub-item lock plus monotonic stamp for the state channel. Events with no
        // registered relay pass through untouched and travel the outbox alone.
        await relayDispatcher.RelayAsync(coreResult.Value!.DeferredEvents, ct);

        return coreResult;
    }

    /// <summary>
    /// Relays the fault events the stage's pipeline held (<see cref="IStageFaultRelayBuffer"/>). On the run's token, or —
    /// when the run was already cancelled (a caller that went away) — on a bounded compensation token of its own: the fault
    /// stands either way, and across domains this relay is its only delivery.
    /// </summary>
    private static async Task RelayStageFaultsAsync(
        IPostCommitRelayDispatcher relayDispatcher,
        IStageFaultRelayBuffer? faultRelays,
        CancellationToken ct)
    {
        var events = faultRelays?.Drain();
        if (events is null || events.Count == 0)
            return;

        using var compensation = ct.IsCancellationRequested ? CompensationCancellation.Create() : null;
        await relayDispatcher.RelayAsync(events, compensation?.Token ?? ct);
    }

    /// <summary>
    /// Stages deferred domain events via IDistributedEventBus before UoW commit.
    /// Each event passes through TraceStampingDistributedEventBus, which stamps trace context and
    /// delegates — every event rides the outbox.
    /// Events include pre-extracted metadata from AddDistributedEvent time.
    /// </summary>
    private async Task PublishDeferredEventsAsync(
        IServiceProvider sp,
        IUnitOfWorkManager uowManager,
        TransitionCoreOutput coreOutput,
        CancellationToken ct)
    {
        if (coreOutput.DeferredEvents.Count == 0)
            return;

        var eventBus = sp.GetRequiredService<IDistributedEventBus>();

        foreach (var envelope in coreOutput.DeferredEvents)
        {
            await eventBus.PublishAsync(envelope.Event, envelope.Metadata, cancellationToken: ct);
        }
    }
}

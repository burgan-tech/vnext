using BBT.Aether.Clock;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.SubFlow;

/// <inheritdoc cref="ISubProcessParentWakeService" />
/// <remarks>
/// Scoped: it runs inside the parent flow's workflow scope (schema), opened by the SubProcess end's gateway call or by
/// the runner's rest re-check. Decisions per pass, read from one snapshot of the parent:
/// <list type="number">
///   <item>no unsettled end → done;</item>
///   <item>the parent ended (Completed, Faulted, Passive) → settle every end, done;</item>
///   <item>ends the current state does not wait on → settle them (a later hop reads them, already closed);</item>
///   <item>an open SubFlow (<c>S</c>) owns the parent, or a hop owns it (Busy without the parked marker) → defer;</item>
///   <item>Active, or Busy and parked → evaluate (non-owning). A deferred winner leaves the ends unsettled; otherwise they
///   are settled, and after a handoff the loop runs again for ends that closed while the winner's chain ran.</item>
/// </list>
/// </remarks>
public sealed class SubProcessParentWakeService(
    IUnitOfWorkManager uowManager,
    IInstanceRepository instanceRepository,
    IInstanceCorrelationRepository correlationRepository,
    IComponentCacheStore componentCacheStore,
    IWorkflowExecutionService workflowExecutionService,
    IClock clock,
    ILogger<SubProcessParentWakeService> logger) : ISubProcessParentWakeService
{
    /// <summary>Evaluation passes per wake: one per winner chain that ended more children while it ran.</summary>
    private const int MaxPasses = 5;

    private enum PassResult
    {
        Done,
        AgainAfterHandoff
    }

    /// <inheritdoc />
    public async Task WakeAsync(SubProcessWakeRequest request, CancellationToken cancellationToken = default)
    {
        if (SubProcessWakeScope.IsWaking(request.ParentInstanceId))
            return;

        using var activity = SubFlowActivityHelper.StartFlatLaneActivity(
            $"SubProcess.Wake/{request.Domain}/{request.Flow}",
            WorkflowTraceLane.ParentLane ?? WorkflowTraceLane.Current);
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, request.ParentInstanceId.ToString());

        using var scope = SubProcessWakeScope.Begin(request.ParentInstanceId);
        for (var pass = 1; pass <= MaxPasses; pass++)
        {
            if (await RunPassAsync(request, scope, cancellationToken) == PassResult.Done)
                return;
        }

        // Every pass handed a winner off and its chain ended more children: the ends it left are still owed. Fail so the
        // delivery is retried (a redelivery of an owed end runs only the wake) — returning would acknowledge it with no
        // trigger left.
        logger.SubProcessWakePassLimitReached(request.ParentInstanceId, MaxPasses);
        throw new SubProcessWakeFailedException(request.ParentInstanceId, "pass-limit", $"owed ends left after {MaxPasses} passes");
    }

    /// <inheritdoc />
    public async Task AfterRestAsync(SubProcessWakeRequest request, CancellationToken cancellationToken = default)
    {
        if (SubProcessWakeScope.IsWaking(request.ParentInstanceId))
            return;

        try
        {
            await WakeAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The chain committed; a failed re-check leaves the ends unsettled for their own redelivery.
            logger.SubProcessWakeFailed(ex, request.ParentInstanceId, ex.Message);
        }
    }

    private async Task<PassResult> RunPassAsync(
        SubProcessWakeRequest request,
        SubProcessWakeScope scope,
        CancellationToken cancellationToken)
    {
        var parentId = request.ParentInstanceId;

        var ends = await ReadOwedEndsAsync(parentId, cancellationToken);
        if (ends.Count == 0)
            return Done(parentId, "nothing-owed", 0);

        var parent = await ReadParentAsync(parentId, cancellationToken);

        if (parent is null || parent.IsEnded)
            return Done(parentId, "parent-ended", await SettleAsync(ends, cancellationToken));

        var flow = await componentCacheStore.GetFlowAsync(request.Domain, request.Flow, parent.FlowVersion, cancellationToken);
        if (!flow.IsSuccess)
            throw new SubProcessWakeFailedException(parentId, flow.Error.Code, flow.Error.Message);

        var state = parent.CurrentState is null ? null : flow.Value!.FindState(parent.CurrentState);
        var watched = ends.Where(end => state?.WakesOnSubProcessEnd(end.SubFlowName) == true).ToList();
        var settled = await SettleAsync(ends.Except(watched).ToList(), cancellationToken);

        if (watched.Count == 0)
            return Done(parentId, "not-waiting", settled);

        if (OwnerOf(parent) is { } owner)
            return Done(parentId, owner, settled);

        scope.ResetOutcome();
        Result<TransitionOutput> result;
        // The winner's chain, when there is one, is this episode: a child's end opened it.
        using (WorkflowTraceLane.UseEpisode(TelemetryConstants.ActivationTriggers.SubProcessWake, transitionKey: null))
        {
            result = await workflowExecutionService.ExecuteTransitionAsync(
                BuildEvaluation(request, parent, state!), cancellationToken);
        }

        if (!result.IsSuccess)
        {
            if (result.Error.Code == WorkflowErrorCodes.InstanceCompleted)
                return Done(parentId, "parent-ended", settled + await SettleAsync(watched, cancellationToken));

            throw new SubProcessWakeFailedException(parentId, result.Error.Code, result.Error.Message);
        }

        if (scope.Deferred)
        {
            // A deferral leaves the ends to the owner's rest re-check — unless the parent ended between the snapshot and
            // the handoff (the reserve skips a terminal row): nothing rests any more, so the ends are settled here.
            var after = await ReadParentAsync(parentId, cancellationToken);
            return after is null || after.IsEnded
                ? Done(parentId, "parent-ended", settled + await SettleAsync(watched, cancellationToken))
                : Done(parentId, "deferred", settled);
        }

        settled += await SettleAsync(watched, cancellationToken);
        if (!scope.HandedOff)
            return Done(parentId, "evaluated", settled);

        logger.SubProcessWakeOutcome(parentId, "handed-off", settled);
        return PassResult.AgainAfterHandoff;
    }

    /// <summary>One snapshot of the parent, in its own unit of work; null when the row is gone.</summary>
    private async Task<List<InstanceCorrelation>> ReadOwedEndsAsync(Guid parentId, CancellationToken cancellationToken)
    {
        await using var uow = uowManager.Begin(new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
        var ends = await correlationRepository.GetUnsettledEndedSubProcessesAsync(parentId, cancellationToken);
        await uow.CommitAsync(cancellationToken);
        return ends;
    }

    private async Task<SubProcessWakeSnapshot?> ReadParentAsync(Guid parentId, CancellationToken cancellationToken)
    {
        await using var uow = uowManager.Begin(new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
        var parent = await instanceRepository.GetSubProcessWakeSnapshotAsync(parentId, cancellationToken);
        await uow.CommitAsync(cancellationToken);
        return parent;
    }

    /// <summary>
    /// Who owns the parent, when someone does — never evaluate beside an owner. An open SubFlow (<c>S</c>) owns it (its
    /// resume re-checks); a Busy row without the parked marker is held by a running hop (its rest re-checks). Null when
    /// the wake may evaluate: Active, or Busy and parked.
    /// </summary>
    private static string? OwnerOf(SubProcessWakeSnapshot parent)
    {
        if (parent.HasOpenSubFlow)
            return "subflow-owns";

        return parent.Status == InstanceStatus.Busy && !parent.IsParked ? "owned" : null;
    }

    private PassResult Done(Guid parentId, string outcome, int settled)
    {
        logger.SubProcessWakeOutcome(parentId, outcome, settled);
        return PassResult.Done;
    }

    /// <summary>The non-owning evaluation: a resume of the parent that re-runs the automatic-transition step in <paramref name="state"/>.</summary>
    private WorkflowExecutionContext BuildEvaluation(
        SubProcessWakeRequest request,
        SubProcessWakeSnapshot parent,
        State state) => new()
    {
        Domain = request.Domain,
        WorkflowKey = request.Flow,
        WorkflowVersion = parent.FlowVersion,
        InstanceId = parent.InstanceId.ToString(),
        TransitionKey = string.Empty, // logging only — a wake has no transition of its own
        TriggerType = TriggerType.Automatic,
        Mode = ExecMode.Resume,
        CallerMode = ExecMode.Async,
        Headers = request.Headers?.ToDictionary(kvp => kvp.Key, kvp => kvp.Value) ?? new Dictionary<string, string?>(),
        Actor = ExecutionActor.System,
        RequestedAt = clock.UtcNow,
        Execution = new ExecutionInfo
        {
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            ChainDepth = 0,
            ResumeFrom = LifecycleOrder.ClearBusyOnResumeStep,
            IsSubProcessWake = true,
            SubProcessWakeState = state.Key
        }
    };

    /// <summary>Stamps <c>SettledAt</c> on <paramref name="ends"/> (their terminal outcome as recorded); returns how many.</summary>
    private async Task<int> SettleAsync(List<InstanceCorrelation> ends, CancellationToken cancellationToken)
    {
        if (ends.Count == 0)
            return 0;

        var now = clock.UtcNow;
        var settled = 0;
        await using var uow = uowManager.Begin(new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
        foreach (var end in ends)
        {
            if (await correlationRepository.TryMarkSettledAsync(
                    end.SubFlowInstanceId,
                    end.TerminalOutcome ?? SubItemTerminalOutcome.Completed,
                    now,
                    cancellationToken))
            {
                settled++;
            }
        }

        await uow.CommitAsync(cancellationToken);
        return settled;
    }
}

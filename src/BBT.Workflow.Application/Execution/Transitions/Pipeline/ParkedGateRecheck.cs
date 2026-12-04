using BBT.Aether.Clock;
using BBT.Aether.Uow;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Pipeline;

/// <summary>
/// Looks at a parked automatic-transition gate once more after a run has committed (<see cref="ParkedGateRecheck"/>)
/// and, when the gate is now satisfied, claims it and hands the winner back as the next runner stage.
/// </summary>
public interface IParkedGateRecheck
{
    /// <summary>
    /// Rechecks the gate named by <paramref name="recheck"/> against the committed instance. Returns the winner's
    /// execution context — the instance claimed and taken over, the context holding the claim — or null when there
    /// is nothing to do (the data did not move, the instance left the state, a live owner or another claimer has it,
    /// no rule is satisfied).
    /// </summary>
    /// <param name="origin">The committed run that asked; only its identity and request fields are read.</param>
    /// <param name="recheck">What to recheck.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    Task<WorkflowExecutionContext?> RecheckAsync(
        TransitionExecutionContext origin,
        ParkedGateRecheck recheck,
        CancellationToken cancellationToken);
}

/// <inheritdoc />
/// <remarks>
/// <para>
/// Runs in a fresh scope after the asking run's unit of work committed, so the instance it loads is the committed
/// one, never the asking run's tracked copy. It reuses the primitives the updateData continuation uses: the
/// live-owner probe, the continuation claim (one set-based CAS: Busy, still in the gate state, no unexpired claim)
/// and the idempotent takeover. The claim is what keeps the two sides of the race — the parking chain's recheck and
/// an updateData's recheck — and any updateData continuation from all running the winner: exactly one claim
/// succeeds, and the winner's chain releases it when it ends.
/// </para>
/// <para>
/// Cost: the parking chain's recheck makes ONE read on the common path (the latest data ETag, compared with what its
/// gate saw). Everything else — the state read, the owner probe, the reload, the rule evaluation, the claim — runs
/// only when the data really moved or an updateData found the instance in another state.
/// </para>
/// </remarks>
public sealed class ParkedGateRecheckService(
    IInstanceRepository instanceRepository,
    IInstanceJobRepository instanceJobRepository,
    ITransitionContextFactory contextFactory,
    IAutoConditionEvaluator autoConditionEvaluator,
    ITransitionAdmissionService admissionService,
    IUnitOfWorkManager uowManager,
    IClock clock,
    ILogger<ParkedGateRecheckService> logger) : IParkedGateRecheck
{
    /// <inheritdoc />
    public async Task<WorkflowExecutionContext?> RecheckAsync(
        TransitionExecutionContext origin,
        ParkedGateRecheck recheck,
        CancellationToken cancellationToken)
    {
        await using var uow = uowManager.Begin(new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });

        var winner = await TryClaimWinnerAsync(origin, recheck, cancellationToken);

        await uow.CommitAsync(cancellationToken);
        return winner;
    }

    private async Task<WorkflowExecutionContext?> TryClaimWinnerAsync(
        TransitionExecutionContext origin,
        ParkedGateRecheck recheck,
        CancellationToken cancellationToken)
    {
        var instanceId = origin.InstanceId;
        var identifier = instanceId.ToString();

        // The parking chain's common path: the data its gate saw is still the latest — nothing to do.
        if (!recheck.DataMoved)
        {
            var fingerprint = await instanceRepository.GetDataFingerprintAsync(identifier, cancellationToken);
            if (fingerprint is null || string.Equals(fingerprint.LatestDataEtag, recheck.SeenDataEtag, StringComparison.Ordinal))
                return null;
        }

        // Still parked in that gate? Anything else — moved on, released, completed, waiting on a SubFlow — is owned by
        // whoever did it, and that one evaluates what comes next.
        var snapshot = await instanceRepository.GetExecutionSnapshotAsync(identifier, cancellationToken);
        if (snapshot is not { IsBusy: true, HasActiveSubFlow: false }
            || !string.Equals(snapshot.CurrentState, recheck.StateKey, StringComparison.Ordinal))
            return null;

        // The updateData side: a chain that is still running owns the Busy (the same probe and the same exclusion as
        // the updateData continuation); it evaluates the gates it reaches itself.
        if (recheck.RequestingTransitionKey is { } requestingKey && await HasLiveOwnerAsync(instanceId, requestingKey, cancellationToken))
            return null;

        var state = origin.Workflow.States.FirstOrDefault(s => string.Equals(s.Key, recheck.StateKey, StringComparison.Ordinal));
        if (state is null || state.StateType == StateType.AiAgent || !state.AutoTransitions.Any())
            return null;

        var context = await LoadAsync(origin, state, cancellationToken);
        if (context is null)
            return null;

        var winnerKey = await EvaluateAsync(context, state, cancellationToken);
        if (winnerKey is null)
            return null;

        if (!await instanceRepository.TryClaimContinuationAsync(
                instanceId, state.Key, clock.UtcNow, InstanceContinuationClaim.DefaultTtl, cancellationToken))
            return null;

        var takeover = await admissionService.TakeOverAsync(context, cancellationToken);
        if (!takeover.IsSuccess)
        {
            await instanceRepository.ReleaseContinuationClaimAsync(instanceId, CancellationToken.None);
            return null;
        }

        logger.ParkedGateRecheckTookOver(instanceId, state.Key, winnerKey);
        return CreateWinnerContext(origin, winnerKey);
    }

    private async Task<bool> HasLiveOwnerAsync(Guid instanceId, string requestingKey, CancellationToken cancellationToken)
    {
        var activeJobs = await instanceJobRepository.GetListActiveAsync(instanceId, cancellationToken);
        var utcNow = clock.UtcNow;
        return activeJobs.Any(job => job.IsLiveTransitionOwner(requestingKey, utcNow));
    }

    /// <summary>
    /// The committed instance in the gate's state, through the same context factory every run uses; the transition
    /// named is the gate's first automatic transition (the factory resolves a transition, the evaluation reads only
    /// the instance and the workflow).
    /// </summary>
    private async Task<TransitionExecutionContext?> LoadAsync(
        TransitionExecutionContext origin,
        State state,
        CancellationToken cancellationToken)
    {
        var input = CreateWorkflowContext(origin, state.AutoTransitions.First().Key);
        var created = await contextFactory.CreateAsync(input, cancellationToken);
        if (!created.IsSuccess)
        {
            logger.ParkedGateRecheckFailed(origin.InstanceId, state.Key, created.Error.Code);
            return null;
        }

        var context = created.Value!;
        context.Target = state;
        return context;
    }

    /// <summary>The first satisfied automatic transition, in the state's evaluation order (as the Auto step).</summary>
    private async Task<string?> EvaluateAsync(
        TransitionExecutionContext context,
        State state,
        CancellationToken cancellationToken)
    {
        foreach (var transition in state.AutoTransitions)
        {
            var evaluation = await autoConditionEvaluator.EvaluateAsync(transition, context, cancellationToken);
            if (!evaluation.IsSuccess)
            {
                logger.ParkedGateRecheckFailed(context.InstanceId, state.Key, evaluation.Error.Code);
                return null;
            }

            if (evaluation.Value.IsFailed)
            {
                logger.ParkedGateRecheckFailed(context.InstanceId, state.Key, evaluation.Value.Error?.Code);
                return null;
            }

            if (evaluation.Value.IsSuccess)
                return transition.Key;
        }

        return null;
    }

    /// <summary>The winner as an automatic continuation of the parked chain: pre-reserved, owning, holding the claim.</summary>
    private static WorkflowExecutionContext CreateWinnerContext(TransitionExecutionContext origin, string winnerKey)
    {
        var context = CreateWorkflowContext(origin, winnerKey);
        context.IsPreReserved = true;
        context.OwnsStatus = true;
        context.HoldsContinuationClaim = true;
        return context;
    }

    private static WorkflowExecutionContext CreateWorkflowContext(TransitionExecutionContext origin, string transitionKey)
        => new()
        {
            Domain = origin.Domain,
            InstanceId = origin.InstanceId.ToString(),
            WorkflowKey = origin.WorkflowKey,
            WorkflowVersion = origin.Workflow.Version,
            TransitionKey = transitionKey,
            TriggerType = TriggerType.Automatic,
            Mode = ExecMode.Sync,
            CallerMode = origin.CallerMode,
            Actor = ExecutionActor.System,
            CorrelationId = origin.CorrelationId,
            CausationId = origin.ExecutionChainId,
            RequestedAt = DateTimeOffset.UtcNow,
            Headers = origin.Headers.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            RouteValues = origin.RouteValues.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            Execution = new ExecutionInfo
            {
                ExecutionChainId = origin.ExecutionChainId,
                ChainDepth = origin.ChainDepth + 1,
                ResumeFrom = null
            },
            IsReentry = true,
            EnqueueContinuations = false
        };
}

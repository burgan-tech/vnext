using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.PostCommit;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Pipeline.Steps;

/// <summary>
/// Pipeline step that handles SubFlow operations.
/// Creates correlation and enqueues a post-commit job for subflow start.
/// The actual subflow start happens after the distributed lock is released.
/// </summary>
public sealed class HandleSubFlowStep(
    IInstanceRepository instanceRepository,
    IGuidGenerator guidGenerator,
    ILogger<HandleSubFlowStep> logger,
    IInstanceDataWriteService? instanceDataWriteService = null) : ITransitionStep
{
    /// <inheritdoc />
    public int Order => LifecycleOrder.SubFlow;

    /// <inheritdoc />
    public async Task<Result<StepOutcome>> ExecuteAsync(TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // Early return if not applicable
        if (!IsApplicable(context))
        {
            return Result<StepOutcome>.Ok(StepOutcome.ContinueNoWork());
        }

        // updateData never starts, restarts or parks on a subflow: its $self transition through
        // a SubFlow state must leave the subflow machinery untouched and CONTINUE, so the
        // parent's own auto transitions (order 80) can advance with the fresh data. Covers both
        // the active-correlation re-entry and the completed-correlation window — restarting the
        // subflow from a data update would be catastrophic.
        if (context.IsUpdateDataTransition())
        {
            return Result<StepOutcome>.Ok(StepOutcome.ContinueNoWork());
        }

        // Idempotent re-entry: already in this SubFlow state with active correlation - do not start subflow again
        if (HasActiveCorrelationForSameState(context))
        {
            return Result<StepOutcome>.Ok(CreateStepOutcome(context));
        }

        // Railway chain: Validate config -> Execute operations -> Create outcome
        return await Result.Ok(context)
            .Ensure(
                ctx => ctx.Target!.SubFlow != null,
                CreateConfigInvalidError(context))
            .TapAsync(ctx => ExecuteSubFlowOperationsAsync(ctx, cancellationToken))
            .Map(CreateStepOutcome);
    }

    /// <summary>
    /// Checks if this step is applicable for the given context.
    /// </summary>
    private static bool IsApplicable(TransitionExecutionContext context)
    {
        return context is { Target.StateType: StateType.SubFlow, Transition: not null };
    }

    /// <summary>
    /// Returns true when there is already an active subflow correlation for the same target state.
    /// Used to avoid starting the subflow again on idempotent re-entry (e.g. shared transition with target $self).
    /// </summary>
    private static bool HasActiveCorrelationForSameState(TransitionExecutionContext context)
        => context.Instance.Subflow != null &&
           context.Target != null &&
           context.Instance.Subflow.ParentState == context.Target.Key;

    /// <summary>
    /// Creates configuration invalid error.
    /// </summary>
    private Error CreateConfigInvalidError(TransitionExecutionContext context)
    {
        if (context.Target?.SubFlow == null)
        {
            logger.SubFlowConfigInvalid(context.Target!.Key, context.InstanceId);    
        }
        
        return WorkflowErrors.ConfigInvalid(context.InstanceId, context.Target.Key);
    }

    /// <summary>
    /// Creates the appropriate StepOutcome based on SubFlow type.
    /// </summary>
    private static StepOutcome CreateStepOutcome(TransitionExecutionContext context)
    {
        if (context.Target!.SubFlow!.Type.Equals(SubFlowType.SubFlow))
        {
            return new StepOutcome
            {
                MutateDirectives = d =>
                {
                    d.RequestEpilogue(EpilogueMode.Skip);
                    d.MarkTerminal();
                },
                SkipToOrder = LifecycleOrder.Finalize
            };
        }

        return StepOutcome.Continue();
    }

    /// <summary>
    /// Executes the SubFlow operations: adds the correlation to the instance (the hop's flush writes it) and enqueues the post-commit job.
    /// The actual subflow start happens after the lock is released via the post-commit handler.
    /// </summary>
    private async Task ExecuteSubFlowOperationsAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        var correlation = CreateCorrelation(context);
        context.Instance.AddCorrelation(correlation);

        // history: none (vnext#1006): the handoff ends this stage, and the child's input mapping,
        // the output mapping and the resume all read the parent from the database — so the buffered
        // data is written here, in one transaction with the correlation. Otherwise the correlation
        // rides the hop's flush, which lands before the runner starts the child post-commit.
        if (context.Instance.IsDataBuffered && instanceDataWriteService is not null)
        {
            await instanceDataWriteService.FlushAsync(
                context.Instance,
                context.Workflow,
                ct => instanceRepository.UpdateAsync(context.Instance, true, ct),
                cancellationToken);
        }

        // Enqueue post-commit job - actual subflow start happens after lock release
        var behavior = context.Target!.SubFlow!.Type.Equals(SubFlowType.SubProcess)
            ? PostCommitContinuationBehavior.ContinueParent
            : PostCommitContinuationBehavior.HandoffToChild;
        context.Directives.EnqueuePostCommit(new StartSubflowJob(correlation.Id, context.Target.Key, behavior));

        logger.LogDebug(
            "Subflow job enqueued for instance {InstanceId}, correlation {CorrelationId}, target {TargetStateKey}",
            context.InstanceId,
            correlation.Id,
            context.Target.Key);
    }

    /// <summary>
    /// Creates correlation for SubFlow tracking.
    /// </summary>
    private InstanceCorrelation CreateCorrelation(TransitionExecutionContext context)
    {
        return InstanceCorrelation.Create(
            guidGenerator.Create(),
            context.InstanceId,
            context.Target!.Key,
            guidGenerator.Create(),
            context.Target!.SubFlow!.Type.Code,
            context.Target.SubFlow.Process.Domain,
            context.Target.SubFlow.Process.Key,
            context.Target.SubFlow.Process.Version);
    }
}

using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using BBT.Aether.Results;

namespace BBT.Workflow.Execution.Pipeline.Steps;

/// <summary>
/// Pipeline step that performs the core state transition.
/// This step changes the instance state in memory and updates the target state in context; the hop's
/// flush (<see cref="Persistence.IHopCommitter"/>) writes it with everything else the hop changed.
/// </summary>
public sealed class ChangeStateStep(
    ILogger<ChangeStateStep> logger) : ITransitionStep
{
    /// <inheritdoc />
    public int Order => LifecycleOrder.ChangeState;

    /// <inheritdoc />
    public async Task<Result<StepOutcome>> ExecuteAsync(TransitionExecutionContext context,
        CancellationToken cancellationToken)
     {
        // Skip for SubFlow resume - state cleared/managed by ClearBusyOnResumeStep
        if (context.Directives.IsSubFlowResume)
        {
            return Result<StepOutcome>.Ok(StepOutcome.ContinueNoWork());
        }

        // Timeout: target state was pre-resolved in ApplyTimeoutStateStep; apply it here
        // so that CancelScheduledJobs (39) and OnExit (40) ran against the correct current state first
        if (context.Directives.IsTimeoutTransition)
        {
            return ApplyTimeoutStateChange(context);
        }

        // Skip if no transition (other non-timeout resume scenarios)
        if (context.Transition == null)
        {
            return Result<StepOutcome>.Ok(StepOutcome.ContinueNoWork());
        }

        // updateData writes data without moving the instance: the step still runs — it is the only
        // place context.Target is set, and RunAutomaticTransitionsStep needs it — but reporting a
        // state change from X to X would be a false signal in metrics, logs and traces.
        //
        // Scoped to updateData deliberately, matching the pipeline profile. Another $self
        // transition (a $self shared transition) DOES run the state's OnExit/OnEntry, so it really
        // does re-enter the state and its state-change signal is not false.
        var skipsStateLifecycle = context.SkipsStateLifecycle();

        // Railway Oriented Programming: Fluent chain
        return await Result.Ok(BuildStateTransitionInfo(context))
            .Tap(info => { if (!skipsStateLifecycle) RecordTransitionMetric(context, info); })
            .BindAsync(info => Task.FromResult(PerformStateChange(context, info)))
            .ThenAsync(_ => UpdateTargetStateInContext(context))
            .OnSuccess(_ => { if (!skipsStateLifecycle) RecordStateEntryMetric(context); })
            .OnSuccess(_ => { if (!skipsStateLifecycle) LogStateChange(context); })
            .OnSuccess(_ => { if (!skipsStateLifecycle) AddTelemetryEvent(context); })
            .MapAsync(_ => StepOutcome.Continue());
    }

    /// <summary>
    /// Applies the timeout state change using the target state pre-resolved by ApplyTimeoutStateStep.
    /// Mirrors the normal PerformStateChangeAsync + UpdateTargetStateInContext flow.
    /// </summary>
    private Result<StepOutcome> ApplyTimeoutStateChange(TransitionExecutionContext context)
    {
        if (context.Target == null)
        {
            return Result<StepOutcome>.Fail(WorkflowErrors.TimeoutConfigMissing(context.Workflow.Key));
        }

        var fromState = context.Instance.GetCurrentState;

        var moved = context.Instance.ChangeState(context.Target);
        DeferModifiedAtStampIfUnmoved(context, moved);
        context.ExtractAndDeferInstanceEvents();

        // Sync context to reflect the applied state (mirrors UpdateTargetStateInContext)
        context.Current = context.Target;
        // The state has changed; re-base any cached ScriptContext snapshot so that
        // OnEntry tasks (and state-level error boundary resolution) see the new state.
        context.RefreshScriptContextInstance();

        RecordStateEntryMetric(context);

        Activity.Current?.AddEvent(new ActivityEvent("state.changed",
            tags: new ActivityTagsCollection
            {
                { TelemetryConstants.TagNames.StateFrom, fromState },
                { TelemetryConstants.TagNames.StateTo, context.Target.Key }
            }));

        return Result<StepOutcome>.Ok(StepOutcome.Continue());
    }

    /// <summary>
    /// Completes this hop's <c>Instances.ModifiedAt</c> plan after <see cref="Instance.ChangeState"/>, which
    /// stamps it when the state moved — riding the UPDATE that writes the new state. A hop that did not move
    /// (the start transition into the pre-positioned initial state, a <c>$self</c> shared transition, a timeout
    /// into the same state) changes no column of its own, so the stamp is left pending:
    /// <c>TransitionSettlement</c> (or the post-commit handoff) applies it at the end of the hop unless the
    /// write that closes the hop stamps the row itself (the Busy release, the long-poll arm). A hop that
    /// continues in-process (an inline automatic transition) never reaches either: its directives go with it,
    /// and the next hop's own outcome stamps the instance. updateData is never pending — its data rows stamp
    /// it. Status ownership is deliberately not consulted: a job re-entry is classified as the owner without
    /// having flipped anything (a parent waiting on its SubFlow), so only the hop's outcome says which write
    /// closes it.
    /// </summary>
    private static void DeferModifiedAtStampIfUnmoved(TransitionExecutionContext context, bool moved)
    {
        if (!moved && !context.SkipsStateLifecycle())
            context.Directives.DeferModifiedAtStamp();
    }

    /// <summary>
    /// Builds state transition information from context.
    /// </summary>
    private static StateTransitionInfo BuildStateTransitionInfo(TransitionExecutionContext context)
    {
        return new StateTransitionInfo(
            context.Instance.GetCurrentState,
            context.Transition!.Target,
            context.Transition);
    }

    /// <summary>
    /// Records state transition metric.
    /// </summary>
    private void RecordTransitionMetric(TransitionExecutionContext context, StateTransitionInfo info)
    {
    }

    /// <summary>
    /// Performs the actual state change on the tracked instance. Delegates well-known state key
    /// resolution to the Workflow aggregate. Uses Result Pattern for error handling without throwing
    /// exceptions. Nothing is written here: the hop's flush sends the new state.
    /// </summary>
    private static Result<StateTransitionInfo> PerformStateChange(
        TransitionExecutionContext context,
        StateTransitionInfo info)
    {
        // Resolve target state through workflow aggregate (handles $self and other well-known keys)
        var stateResult = context.Workflow.GetState(info.Transition.Target, context.Instance.GetCurrentState);
        
        if (!stateResult.IsSuccess)
        {
            return Result<StateTransitionInfo>.Fail(stateResult.Error);
        }
        
        var moved = context.Instance.ChangeState(stateResult.Value!);
        DeferModifiedAtStampIfUnmoved(context, moved);
        context.ExtractAndDeferInstanceEvents();

        return Result<StateTransitionInfo>.Ok(info);
    }

    /// <summary>
    /// Updates target state in context using Result Pattern.
    /// Synchronizes context.Current and context.Target with the instance's actual current state.
    /// This is called after state change to reflect the new state in the context.
    /// </summary>
    private Task<Result<TransitionExecutionContext>> UpdateTargetStateInContext(TransitionExecutionContext context)
    {
        // After state change, update context to reflect the actual current state
        var result = context.Workflow.GetState(context.Instance.GetCurrentState)
            .Map(state =>
            {
                context.Current = state;
                context.Target = state;
                // The state has changed; re-base any cached ScriptContext snapshot so that
                // OnEntry tasks (and state-level error boundary resolution) see the new state.
                context.RefreshScriptContextInstance();
                return context;
            });
        return Task.FromResult(result);
    }

    /// <summary>
    /// Records state entry metric.
    /// </summary>
    private void RecordStateEntryMetric(TransitionExecutionContext context)
    {
    }

    /// <summary>
    /// Logs state change with structured logging.
    /// </summary>
    private void LogStateChange(TransitionExecutionContext context)
    {
        var fromState = context.Instance.GetCurrentState;
        var toState = context.Target?.Key ?? "unknown";
        logger.StateChanged(fromState, toState, context.InstanceId);
    }

    /// <summary>
    /// Adds state changed event to telemetry span.
    /// </summary>
    private static void AddTelemetryEvent(TransitionExecutionContext context)
    {
        Activity.Current?.AddEvent(new ActivityEvent("state.changed",
            tags: new ActivityTagsCollection
            {
                { TelemetryConstants.TagNames.StateFrom, context.Instance.GetCurrentState },
                { TelemetryConstants.TagNames.StateTo, context.Target?.Key ?? "unknown" }
            }));
    }

    /// <summary>
    /// Encapsulates state transition information.
    /// </summary>
    private sealed record StateTransitionInfo(
        string FromState,
        string ToState,
        Definitions.Transition Transition);
}

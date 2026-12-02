using BBT.Aether.Results;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Scripting;

namespace BBT.Workflow.Execution.Pipeline.Steps;

/// <summary>
/// Pipeline step that finalizes the transition execution.
/// Completes the hop's transition record in memory — the hop's flush writes it, so the record reaches
/// the database once, complete, or as one UPDATE beside the instance when a task step had to write it
/// earlier — and performs cleanup operations.
/// </summary>
public sealed class FinalizeTransitionStep : ITransitionStep
{
    /// <inheritdoc />
    public int Order => LifecycleOrder.Finalize;

    /// <inheritdoc />
    public Task<Result<StepOutcome>> ExecuteAsync(TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // history: none (vnext#1006): the record is never persisted, so there is nothing to complete.
        // A SubFlow resume carries no record of its own (CreateTransitionRecordStep is skipped).
        if (!context.Workflow.SuppressesHistory &&
            context.Items.TryGetValue(WellKnownItems.InstanceTransition, out var value) &&
            value is InstanceTransition transition)
        {
            transition.Completed(
                context.Instance.GetCurrentState,
                context.Instance.EffectiveState,
                context.Instance.EffectiveStateType,
                context.Instance.EffectiveStateSubType,
                context.Instance.Stage);
        }

        ResolveIncidentOnSuccessfulErrorBoundaryTransition(context);

        PerformCleanup(context);

        return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
    }

    /// <summary>
    /// If this pipeline run was an error-boundary transition and it completed successfully
    /// (no new fault), resolve every incident the failure left open.
    /// </summary>
    /// <remarks>
    /// The in-memory resolution is enough here — and only here — because the pipeline's aggregate is
    /// change-tracked and its incidents were materialized through that same tracker
    /// (<c>TransitionContextFactory.LoadInstanceAsync</c> → <c>LoadActiveIncidentsAsync</c>), so the
    /// unit of work writes them. A caller holding a no-tracking aggregate must resolve through
    /// <c>IInstanceIncidentRepository.ResolveAllAsync</c> instead; if the pipeline ever switches to a
    /// no-tracking load, this becomes a silent no-op.
    /// </remarks>
    private static void ResolveIncidentOnSuccessfulErrorBoundaryTransition(TransitionExecutionContext context)
    {
        if (!context.IsErrorBoundaryTransition)
            return;

        if (context.Instance.Status.Equals(Instances.InstanceStatus.Faulted))
            return;

        context.Instance.ResolveOpenIncidents();
    }

    /// <summary>
    /// Performs cleanup operations.
    /// </summary>
    private static void PerformCleanup(TransitionExecutionContext context)
    {
        if (context.Cache.TryGetValue("ScriptContext", out var scriptContextObj) &&
            scriptContextObj is ScriptContext scriptContext)
        {
            scriptContext.Dispose();
        }

        context.ClearCacheForFinalize();
    }
}

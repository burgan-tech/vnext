using BBT.Aether.Results;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.SubFlow;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.PostCommit.Handlers;

/// <summary>
/// Post-commit handler for starting subflow instances.
/// Executes after the distributed lock is released to avoid deadlocks.
/// </summary>
public sealed class StartSubflowJobHandler(
    IInstanceRepository instanceRepository,
    IInstanceCorrelationRepository correlationRepository,
    ISubflowStarter subflowStarter,
    IScriptContextFactory scriptContextFactory,
    IRuntimeInfoProvider runtimeInfoProvider,
    ILogger<StartSubflowJobHandler> logger) : IPostCommitHandler<StartSubflowJob>
{
    /// <inheritdoc />
    public async Task<Result> HandleAsync(
        StartSubflowJob job,
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        var rootId = context.Instance.GetRootInstanceId();
        var scopeProps = new Dictionary<string, object>
        {
            [TelemetryConstants.TagNames.InstanceId] = context.InstanceId
        };
        if (rootId != context.InstanceId)
        {
            scopeProps[TelemetryConstants.TagNames.RootInstanceId] = rootId;
        }
        using (logger.BeginScope(scopeProps))
        {
            // Refresh instance to get the correlation that was added during the step
            var instance = await instanceRepository.FindForSubflowStartAsync(
                context.InstanceId,
                job.CorrelationId,
                cancellationToken);
            if (instance is null)
            {
                logger.SubFlowInstanceNotFound(context.InstanceId, job.CorrelationId);
                return Result.Fail(WorkflowErrors.InstanceNotFound(context.InstanceId.ToString()));
            }

            // Find the correlation that was created during the step
            var correlation = instance.ChildCorrelations.SingleOrDefault(x => x.Id == job.CorrelationId);
            if (correlation is null)
            {
                logger.SubFlowCorrelationNotFoundForStart(job.CorrelationId, context.InstanceId);
                return Result.Fail(WorkflowErrors.SubFlowCorrelationNotFound(job.CorrelationId, context.InstanceId));
            }

            // Resolve target state from job's target state key
            var target = context.Workflow.States.SingleOrDefault(s => s.Key == job.TargetStateKey);
            if (target?.SubFlow is null)
            {
                logger.SubFlowTargetStateNotFound(job.TargetStateKey, context.InstanceId);
                return Result.Fail(WorkflowErrors.SubFlowTargetStateNotFound(job.TargetStateKey, context.InstanceId));
            }

            // Build script context for subflow mapping
            await using var scriptContext = await CreateScriptContextAsync(context, instance, cancellationToken);

            // Open the subflow's own trace lane, anchored on the enclosing
            // PostCommit.StartSubflowJob span — same reasoning as the forward handler: the child
            // instance's hops go flat underneath this span, and ParentLane records where the
            // resume belongs. Covers the sync case too, where StartAsync runs the subflow to
            // completion inline.
            using var childLane = WorkflowTraceLane.EnterChildLane();

            // Start the subflow (Result pattern - no try-catch needed)
            var startResult = await subflowStarter.StartAsync(
                context.Workflow,
                instance,
                target,
                context.Transition!,
                correlation,
                scriptContext,
                context.CallerMode,
                context.Actor,
                cancellationToken);

            if (startResult.IsSuccess)
            {
                // Pin the correlation to the version the child actually runs (an authored "1.0" or
                // "latest" would otherwise be re-resolved on every later read). Null = an older
                // remote runtime did not report one: the authored reference stays. The write is a
                // single column, because a sync child has already settled this correlation in its own
                // scope; the tracked copy is pinned too so a later graph save cannot put the
                // authored value back. A child that runs exactly the authored version (a full version
                // reference) has nothing to pin: no write.
                var resolvedVersion = startResult.Value;
                if (!string.IsNullOrWhiteSpace(resolvedVersion)
                    && !string.Equals(correlation.SubFlowVersion, resolvedVersion, StringComparison.Ordinal))
                {
                    // Best-effort: the child already started, so a failed pin must never fail the
                    // start. The authored version stays, exactly as if none had been reported.
                    try
                    {
                        correlation.PinSubFlowVersion(resolvedVersion);
                        var pinned = await correlationRepository.TryPinSubFlowVersionAsync(
                            correlation.Id, resolvedVersion, cancellationToken);
                        if (!pinned)
                        {
                            logger.SubFlowVersionPinFailed(
                                correlation.Id, context.InstanceId, resolvedVersion, "no row updated");
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.SubFlowVersionPinFailed(
                            correlation.Id, context.InstanceId, resolvedVersion, ex.Message);
                    }
                }

                if (scriptContext.Mutations.HasChanges)
                {
                    scriptContext.Mutations.ApplyTo(instance);
                    await instanceRepository.UpdateAsync(instance, true, cancellationToken);
                }

                // A sync subflow completes inside StartAsync and resumes/finalizes the parent in its
                // own scope, so the entity tracked here still reads Busy. This handler used to re-read
                // the parent (no-tracking, 2 SELECTs in their own unit of work) into ClientResponse so
                // the sync response would carry the settled status — but nothing reads ClientResponse
                // after the post-commit barrier: the response the runner returns is either the
                // settlement's own authoritative reload (client-facing caller) or the identity-only
                // Busy short-circuit (TransitionRunner.IsSettleFreeStartSubflowHandoff). Measured on
                // morph-idm zeebe-approval (test, 2026-11-03): one such read per SubFlow level, ~100 ms
                // each, all discarded.

                logger.SubFlowStarted(job.TargetStateKey, context.InstanceId);
            }

            return startResult.IsSuccess ? Result.Ok() : Result.Fail(startResult.Error);
        }
    }

    /// <summary>
    /// Creates a script context for SubFlow operations.
    /// </summary>
    private async Task<ScriptContext> CreateScriptContextAsync(
        TransitionExecutionContext context,
        Instance instance,
        CancellationToken cancellationToken)
    {
        return await scriptContextFactory.NewBuilder(instanceRepository)
            .WithWorkflow(context.Workflow)
            .WithInstance(instance)
            .WithTransition(context.Transition!)
            .WithRuntime(runtimeInfoProvider)
            .WithBody(context.Data)
            .WithHeaders(context.Headers.ToDictionary(kvp => kvp.Key, kvp => kvp.Value))
            .BuildAsync(cancellationToken)
            // A SubFlow input block reads `input` as the request of the hop that entered the SubFlow state (null on an
            // automatic chain). C# mapping scripts do not see it (they keep Body / CurrentTransition).
            .WithHopInputAsync(context.HopInput);
    }
}

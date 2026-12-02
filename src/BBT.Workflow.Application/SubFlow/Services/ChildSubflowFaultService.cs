using BBT.Aether.Results;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.SubFlow;

/// <summary>
/// Default <see cref="IChildSubflowFaultService"/>. Mirrors the load + terminal-guard + fault
/// logic that previously lived inline in the Inbox <c>ChildSubflowFaultRequestedEventHandler</c>,
/// relocated to Orchestration so the Inbox stays a thin forwarder. The unit of work and current
/// schema are supplied by the calling endpoint's host middleware + the X-Workflow header.
/// </summary>
public sealed class ChildSubflowFaultService(
    IInstanceRepository instanceRepository,
    ILogger<ChildSubflowFaultService> logger,
    ISubItemEventDataResolver? subItemDataResolver = null) : IChildSubflowFaultService
{
    /// <inheritdoc />
    public async Task<Result> FaultChildAsync(
        Guid instanceId,
        string domain,
        string flow,
        Guid parentInstanceId,
        TerminationContext termination,
        CancellationToken cancellationToken = default)
    {
        // The cancel twin (ChildSubflowCancellationService) has always opened a span here and this
        // one never did, so a downward fault cascade — the leg that actually terminates children
        // when a parent faults — was the one child-termination path invisible in a trace. Same
        // source and same shape as the twin, so the two legs read alike.
        using var activity = SubFlowActivityHelper.StartActivity($"SubFlow.ChildFault/{domain}/{flow}");
        SubFlowActivityHelper.EnrichWithChildFault(activity, instanceId, parentInstanceId, domain, flow);

        var childInstance = await instanceRepository.FindAsync(instanceId, true, cancellationToken);

        if (childInstance is null)
        {
            logger.InstanceNotFound(instanceId, flow);
            SubFlowActivityHelper.SetOutcome(activity, "not_found");
            return Result.Ok();
        }

        // Idempotency: skip if child is already in a terminal state.
        if (childInstance.Status.Equals(InstanceStatus.Faulted) ||
            childInstance.Status.Equals(InstanceStatus.Completed))
        {
            SubFlowActivityHelper.SetOutcome(activity, "already_terminal");
            return Result.Ok();
        }

        // The cleanup event stays unconditional here: no definition is loaded and no status lock is
        // held, so a hop admitted on the child concurrently can arm a job row after any probe —
        // the cleanup, processed later, is what cancels it.
        childInstance.Fault(domain, termination: termination,
            subItemData: await subItemDataResolver.ResolveOrStoredAsync(childInstance, cancellationToken));
        await instanceRepository.UpdateAsync(childInstance, true, cancellationToken);

        logger.ChildSubflowFaultApplied(instanceId, parentInstanceId);
        SubFlowActivityHelper.SetOutcome(activity, "faulted");
        SubFlowActivityHelper.SetSuccess(activity);
        return Result.Ok();
    }
}

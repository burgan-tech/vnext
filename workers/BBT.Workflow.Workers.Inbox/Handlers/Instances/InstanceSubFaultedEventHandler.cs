using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Workers.Inbox.Forwarding;
using BBT.Aether.Tracing;
using BBT.Workflow.Workers.Inbox.Tracing;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Workers.Inbox.Handlers;

/// <summary>
/// Forwards <see cref="InstanceSubFaultedEvent"/> to this domain's Orchestration via Dapr service
/// invocation. Thin relay, two routes:
/// <list type="bullet">
/// <item>The parent is hosted here: the <c>sub/fault</c> internal endpoint, where
/// <c>ISubflowFaultService</c> propagates the fault to the parent. This is that parent's only
/// delivery (the post-commit relay skips a parent hosted here).</item>
/// <item>The parent lives in another domain: the <c>internal/sub-relay/fault</c> endpoint of the
/// SUB item, where <c>ICrossDomainFaultBackupService</c> delivers the fault to the parent's domain
/// again. This is the durable backup of the cross-domain post-commit relay (vnext#1256): before
/// it, the event was dropped here and a lost relay left the parent Busy.</item>
/// </list>
/// </summary>
internal sealed class InstanceSubFaultedEventHandler(
    IRuntimeInfoProvider runtimeInfoProvider,
    IOrchestrationForwarder forwarder,
    ICorrelationIdProvider correlationIdProvider,
    ILogger<InstanceSubFaultedEventHandler> logger) : IEventHandler<InstanceSubFaultedEvent>
{
    public async Task HandleAsync(CloudEventEnvelope<InstanceSubFaultedEvent> envelope,
        CancellationToken cancellationToken)
    {
        var eventData = envelope.Data;

        using var traceScope = EventTraceScope.Start(
            "InstanceSubFaulted.Handle", eventData, correlationIdProvider,
            EventTraceMode.IsolatedDelivery, envelope.Id, eventData.RearmAttempt);

        // Exception filter that never catches: records the failure on the consumer span while
        // it is still open (an isolated delivery is its own trace, so the error Aether records on
        // Inbox.Process never reaches it) and lets the exception propagate untouched.
        try
        {
            // This delivery is the durable BACKUP of the post-commit terminal relay: in the normal case the
            // relay already settled the parent and the settlement path answers AlreadySettled via the
            // pre-lock probe. Dashboards separate primary vs backup deliveries on this tag.
            Activity.Current?.SetTag(TelemetryConstants.TagNames.DeliveryRole, "backup");

            var scopeProps = new Dictionary<string, object>
            {
                [TelemetryConstants.TagNames.Domain] = eventData.Domain,
                [TelemetryConstants.TagNames.Flow] = eventData.Flow,
                [TelemetryConstants.TagNames.FlowVersion] = eventData.Version ?? "N/A",
                [TelemetryConstants.TagNames.InstanceId] = eventData.InstanceId,
                [TelemetryConstants.TagNames.RootInstanceId] = eventData.RootInstanceId?.ToString() ?? "N/A",
                [TelemetryConstants.TagNames.ParentInstanceId] = eventData.InstanceId,
                [TelemetryConstants.TagNames.SubflowInstanceId] = eventData.SubInstanceId,
                [TelemetryConstants.TagNames.SubItemType] = (eventData.SubItemType ?? SubItemType.SubFlow).ToString(),
                [TelemetryConstants.TagNames.SubItemOutcome] = "Faulted",
                [TelemetryConstants.TagNames.TerminationOrigin] = eventData.TerminationOrigin?.ToString() ?? "legacy",
                [TelemetryConstants.TagNames.TerminationInitiator] = eventData.InitiatorInstanceId?.ToString() ?? "N/A",
                [TelemetryConstants.TagNames.TerminationCascadeId] = eventData.CascadeId?.ToString() ?? "N/A"
            };
            if (eventData.RootInstanceId.HasValue)
            {
                Activity.Current?.SetBaggage(TelemetryConstants.TagNames.RootInstanceId,
                    eventData.RootInstanceId.Value.ToString());
            }
            using (logger.BeginScope(scopeProps))
            {
                logger.SubFlowFaultReceived(
                    eventData.SubInstanceId,
                    eventData.InstanceId,
                    eventData.Domain,
                    eventData.Flow);

                var body = new SubFlowFaultedInput
                {
                    SubInstanceId = eventData.SubInstanceId,
                    InstanceId = eventData.InstanceId,
                    Domain = eventData.Domain,
                    Flow = eventData.Flow,
                    Version = eventData.Version,
                    FaultedState = eventData.FaultedState,
                    FaultedStateType = eventData.FaultedStateType,
                    FaultedStateSubType = eventData.FaultedStateSubType,
                    InstanceData = eventData.InstanceData,
                    FaultedAt = eventData.FaultedAt,
                    SubFlowName = eventData.SubFlowName,
                    IncidentMessage = eventData.IncidentMessage,
                    IncidentErrorCode = eventData.IncidentErrorCode,
                    IncidentErrorLayer = eventData.IncidentErrorLayer,
                    IncidentStackTrace = eventData.IncidentStackTrace,
                    IncidentStatusCode = eventData.IncidentStatusCode,
                    IncidentTraceId = eventData.IncidentTraceId,
                    IncidentTaskKey = eventData.IncidentTaskKey,
                    IncidentTransition = eventData.IncidentTransition,
                    IncidentState = eventData.IncidentState,
                    IncidentBoundaryAction = eventData.IncidentBoundaryAction,
                    IncidentBoundaryLevel = eventData.IncidentBoundaryLevel,
                    RootInstanceId = eventData.RootInstanceId,
                    SubItemType = eventData.SubItemType ?? SubItemType.SubFlow,
                    Termination = eventData.CascadeId.HasValue && eventData.InitiatorInstanceId.HasValue
                        ? new TerminationContext(
                            eventData.TerminationOrigin ?? TerminationOrigin.Direct,
                            eventData.InitiatorInstanceId.Value,
                            eventData.CascadeId.Value)
                        : null,
                    // At-least-once async retry path: the sync caller (if any) was already answered
                    // by the synchronous hook. Force async here so a retried resume never blocks the
                    // worker with an inline sync chain; idempotent guards make duplicates no-ops.
                    Sync = false,
                    TraceRoot = eventData.TraceRoot,
                    ParentTraceRoot = eventData.ParentTraceRoot,
                    EpisodeStartedAt = eventData.EpisodeStartedAt,
                    EpisodeTrigger = eventData.EpisodeTrigger,
                    EpisodeTransitionKey = eventData.EpisodeTransitionKey,
                    EpisodeTraceRoot = eventData.EpisodeTraceRoot,
                    CarriedHeaders = eventData.CarriedHeaders,
                    RearmAttempt = eventData.RearmAttempt
                };

                if (runtimeInfoProvider.IsDomainMatch(eventData.Domain))
                {
                    var route = $"api/v1/{eventData.Domain}/workflows/{eventData.Flow}/instances/{eventData.InstanceId}/sub/fault";
                    await forwarder.ForwardAsync(HttpMethod.Post, route, body,
                        eventData.Domain, eventData.Flow, eventData.Version, eventData.InstanceId, cancellationToken);
                    return;
                }

                await ForwardToCrossDomainBackupAsync(eventData, body, cancellationToken);
            }
        }
        catch (Exception ex) when (traceScope.RecordFailure(ex))
        {
            throw;
        }
    }

    /// <summary>
    /// The parent lives in another domain, which this worker cannot reach: it hands the fault to its
    /// OWN Orchestration, addressed by the SUB item (hosted here, so the domain scope and the flow
    /// schema open as for any local request). That endpoint checks the fault is still the sub item's
    /// current one and makes the single cross-domain call. It answers 2xx for every outcome that
    /// ends the delivery, so any other answer is re-delivered — an older Orchestration's 404 too.
    /// </summary>
    private Task ForwardToCrossDomainBackupAsync(
        InstanceSubFaultedEvent eventData,
        SubFlowFaultedInput body,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(eventData.SubFlowName))
        {
            // Every runtime that raises this event names the sub item's flow; without it the sub item
            // cannot be addressed. Fail the delivery so it ends as a dead letter, not as a silent drop.
            throw new InvalidOperationException(
                $"instance.sub.faulted for sub {eventData.SubInstanceId} carries no sub flow name; " +
                "the cross-domain fault backup cannot address the sub item.");
        }

        // An event raised by an older runtime carries no sub domain: it was raised by this runtime's
        // primary domain or by one co-hosted with it, and the primary is the best address there is.
        var subDomain = string.IsNullOrWhiteSpace(eventData.SubDomain)
            ? runtimeInfoProvider.Domain
            : eventData.SubDomain;

        Activity.Current?.SetTag(TelemetryConstants.TagNames.RelayRoute, "remote");

        var route = $"api/v1/{subDomain}/workflows/{eventData.SubFlowName}/instances/{eventData.SubInstanceId}/internal/sub-relay/fault";
        return forwarder.ForwardAsync(HttpMethod.Post, route, body,
            subDomain, eventData.SubFlowName, null, eventData.SubInstanceId, cancellationToken,
            redeliverOnAnyFailure: true);
    }
}

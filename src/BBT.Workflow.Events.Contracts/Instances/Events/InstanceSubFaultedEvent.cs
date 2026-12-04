using System.Text.Json;
using BBT.Aether.Events;
using BBT.Workflow.Events;

namespace BBT.Workflow.Instances.Events;

/// <summary>
/// Event published when a SubFlow instance faults, notifying the parent instance.
/// Contains incident information from the faulted SubFlow for parent-level recording.
/// </summary>
[EventName("instance.sub.faulted")]
public class InstanceSubFaultedEvent : IDistributedEvent, ILaneAwareDistributedEvent, ISubflowTerminalEvent
{
    /// <summary>
    /// The ID of the Parent instance
    /// </summary>
    [EventSubject]
    public required Guid InstanceId { get; init; }

    /// <summary>
    /// The domain of the parent workflow
    /// </summary>
    public required string Domain { get; init; }

    /// <summary>
    /// The workflow name of the parent
    /// </summary>
    public required string Flow { get; init; }

    /// <summary>
    /// The version of the parent workflow
    /// </summary>
    public required string? Version { get; init; }

    /// <summary>
    /// The ID of the faulted SubFlow instance
    /// </summary>
    public required Guid SubInstanceId { get; init; }

    /// <summary>
    /// The state the SubFlow was in when it faulted
    /// </summary>
    public required string FaultedState { get; init; }

    /// <summary>
    /// The state type the SubFlow was in when it faulted.
    /// </summary>
    public int? FaultedStateType { get; init; }

    /// <summary>
    /// The state subtype the SubFlow was in when it faulted.
    /// </summary>
    public int? FaultedStateSubType { get; init; }

    /// <summary>
    /// The latest instance data of the faulted SubFlow.
    /// </summary>
    public JsonElement? InstanceData { get; init; }

    /// <summary>
    /// When the SubFlow faulted
    /// </summary>
    public required DateTime FaultedAt { get; init; }

    /// <summary>
    /// The SubFlow's workflow name (for incident message context)
    /// </summary>
    public string? SubFlowName { get; init; }

    /// <summary>
    /// The domain that hosts the faulted sub item itself (<see cref="Domain"/> is the PARENT's).
    /// The sub item's own runtime uses it to address the sub item when it delivers this event a
    /// second time to a parent in another domain (vnext#1256). <c>null</c> on an event raised by
    /// an older runtime; the receiver then assumes its own primary domain.
    /// </summary>
    public string? SubDomain { get; init; }

    /// <summary>
    /// Error message from the SubFlow's active incident
    /// </summary>
    public string? IncidentMessage { get; init; }

    /// <summary>
    /// Error code from the SubFlow's active incident
    /// </summary>
    public string? IncidentErrorCode { get; init; }

    /// <summary>
    /// Error layer from the SubFlow's active incident
    /// </summary>
    public string? IncidentErrorLayer { get; init; }

    /// <summary>
    /// Exception stack trace from the SubFlow's active incident, when available.
    /// </summary>
    public string? IncidentStackTrace { get; init; }

    /// <summary>
    /// HTTP status code from the SubFlow's active incident, when available.
    /// </summary>
    public int? IncidentStatusCode { get; init; }

    /// <summary>
    /// OpenTelemetry trace ID from the SubFlow's active incident
    /// </summary>
    public string? IncidentTraceId { get; init; }

    /// <summary>
    /// Task key from the SubFlow's active incident
    /// </summary>
    public string? IncidentTaskKey { get; init; }

    /// <summary>
    /// Transition where the error occurred in the SubFlow
    /// </summary>
    public string? IncidentTransition { get; init; }

    /// <summary>
    /// State where the error occurred in the SubFlow
    /// </summary>
    public string? IncidentState { get; init; }

    /// <summary>
    /// Boundary action taken in the SubFlow (if any)
    /// </summary>
    public string? IncidentBoundaryAction { get; init; }

    /// <summary>
    /// Boundary level that matched in the SubFlow (if any)
    /// </summary>
    public string? IncidentBoundaryLevel { get; init; }

    /// <summary>
    /// The root ancestor instance ID for nested subflow chains.
    /// <c>null</c> when this is a root (non-subflow) instance.
    /// </summary>
    public Guid? RootInstanceId { get; init; }

    /// <summary>
    /// Whether the faulting pipeline chain was executed with a synchronous caller
    /// (sync=true). Carried to the parent so its error-boundary resume keeps the chain synchronous.
    /// </summary>
    public bool Sync { get; init; }

    /// <summary>
    /// The kind of faulted SubItem. A missing value represents a legacy SubFlow event.
    /// </summary>
    public SubItemType? SubItemType { get; init; }

    /// <summary>The origin of this terminal operation, when provided by the publisher.</summary>
    public TerminationOrigin? TerminationOrigin { get; init; }

    /// <summary>The instance that initiated the terminal cascade, when available.</summary>
    public Guid? InitiatorInstanceId { get; init; }

    /// <summary>The identifier shared by the terminal cascade, when available.</summary>
    public Guid? CascadeId { get; init; }


    /// <summary>W3C traceparent captured at publish time (stamped centrally by the event bus).</summary>
    public string? TraceParent { get; set; }

    /// <summary>W3C tracestate accompanying <see cref="TraceParent"/>.</summary>
    public string? TraceState { get; set; }

    /// <summary>Originating request id (X-Request-Id value) for log correlation.</summary>
    public string? RequestId { get; set; }

    public override string ToString()
    {
        return $"{nameof(InstanceSubFaultedEvent)}: InstanceId={InstanceId} Domain={Domain} Flow={Flow} Version={Version} SubInstanceId={SubInstanceId} FaultedState={FaultedState}";
    }

    /// <summary>
    /// Trace lane anchor of the publishing instance — the PARENT for the parent resume this fault will trigger, so it sits at the
    /// right depth instead of nesting under its predecessor. See <c>WorkflowTraceLane</c>.
    /// </summary>
    public string? TraceRoot { get; set; }

    /// <summary>W3C traceparent of the enclosing lane, so a subflow resume returns to the parent instance's lane.</summary>
    public string? ParentTraceRoot { get; set; }

    /// <inheritdoc />
    public DateTimeOffset? EpisodeStartedAt { get; set; }

    /// <inheritdoc />
    public string? EpisodeTrigger { get; set; }

    /// <inheritdoc />
    public string? EpisodeTransitionKey { get; set; }

    /// <inheritdoc />
    public string? EpisodeTraceRoot { get; set; }

    /// <summary>
    /// How many times a terminal-revert has re-published this event as a durable-delivery rearm.
    /// <c>null</c>/<c>0</c> for an original delivery. See <c>InstanceSubCompletedEvent.RearmAttempt</c>.
    /// </summary>
    public int? RearmAttempt { get; init; }

    /// <summary>
    /// Headers of the request that settled the sub-item, already filtered by the carried-header policy,
    /// to be applied to the parent's resume. <c>null</c> means an older producer or nothing to carry.
    /// <para>
    /// Carried in this internal-only body rather than a header, exactly like <c>TraceRoot</c>: a public
    /// endpoint must not be able to inject them.
    /// </para>
    /// </summary>
    public Dictionary<string, string?>? CarriedHeaders { get; init; }
}

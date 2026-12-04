using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Shared;

namespace BBT.Workflow.Instances;

public sealed class TransitionInput(
    string domain,
    string workflow,
    TransitionDataInput? data = null,
    bool sync = false)
{
    public string Domain { get; set; } = domain;

    /// <summary>
    /// Workflow key. Kept for backward compatibility (e.g. schema). For transition execution, workflow is resolved from the instance.
    /// </summary>
    public string Workflow { get; set; } = workflow;
    
    public TransitionDataInput? Data { get; set; } = data;
    public Dictionary<string, string?> Headers { get; set; } = new();
    public Dictionary<string, string?> RouteValues { get; set; } = new();
    public bool Sync { get; set; } = sync;

    /// <summary>Typed terminal-cascade context supplied by an internal terminal operation.</summary>
    public TerminationContext? Termination { get; set; }

    /// <summary>
    /// Who is triggering the transition. Defaults to <see cref="ExecutionActor.User"/> for the normal
    /// API path. The event subsystem sets <see cref="ExecutionActor.System"/> so the transition runs
    /// under the Event pipeline profile and event-actor validation.
    /// </summary>
    public ExecutionActor Actor { get; set; } = ExecutionActor.User;

    /// <summary>
    /// Business correlation id carried over from the originating execution (e.g. restored from a
    /// background-job payload) so an async hop continues the SAME correlation instead of minting
    /// a new one. Null on fresh client requests — a new id is minted in ToExecutionContext.
    /// </summary>
    public string? CorrelationId { get; set; }

    /// <summary>
    /// Claim proving an ancestor already reserved this instance's Busy flag as part of an
    /// accept-time subflow-chain reserve, so the admission layer must treat the request as an
    /// owner re-entry instead of rejecting the Busy instance with a 409.
    /// <para>
    /// SERVER-ONLY. Never bound from a client request: the public transition endpoint constructs
    /// <see cref="TransitionInput"/> itself and binds the request body to
    /// <see cref="TransitionDataInput"/> only, and this flag is deliberately NOT carried on any
    /// header (headers are copied from the caller unfiltered, so a header-borne claim would be
    /// forgeable and would defeat the Busy-as-mutex guarantee). Cross-domain forwards carry it in
    /// the body of the internal-only subflow-forward endpoint instead.
    /// </para>
    /// <para>
    /// LEGACY: this runtime's accepts no longer reserve the chain (a parent proxies the transition to
    /// its active SubFlow, whose own admission runs). The claim is still ACCEPTED from older-version
    /// parents and still sent for a job an older accept enqueued (vnext-meta deprecation
    /// <c>subflow-chain-reserve-claim</c>). A relay carrying it is not proxied, and its body is still
    /// run through the x-storage swap at the leaf (<c>WorkflowExecutionContext.ChainReservedRelay</c>).
    /// </para>
    /// </summary>
    public bool ChainReserved { get; set; }

    /// <summary>
    /// When true, a <see cref="Sync"/> transition still awaits the pipeline but returns an
    /// identity-only response (<c>Id</c>, <c>Key</c>, <c>Status</c>): no read-only reload, no schema
    /// field filter, no script context, no extension pass.
    /// <para>
    /// SERVER-ONLY, same posture as <see cref="ChainReserved"/>: the public transition endpoint never
    /// binds it. Set by the runtime's subflow-forward surfaces (<c>ForwardToSubflowJobHandler</c>
    /// locally, the internal <c>subflow-forward</c> endpoint cross-domain). The relay reads only
    /// <c>Status</c> from the child's response — <c>ClientResponse</c> carries Id/Status/Error — and
    /// the attributes/extensions the client receives come from the PARENT's own enrichment, so the
    /// child's projection was discarded work on every forward, sync or async.
    /// </para>
    /// </summary>
    public bool SuppressResponseEnrichment { get; set; }

    /// <summary>
    /// The payload was produced by the runtime (subflow input mapping, trigger task), not by a client.
    /// <c>x-storage</c> references in it are kept as is instead of being checked against the instance's data.
    /// SERVER-ONLY: the public endpoints build the input themselves and never set it.
    /// </summary>
    public bool TrustedPayload { get; set; }

    /// <summary>
    /// The body is a JSON array sent as the whole request body of the public transition endpoint, read as a standard
    /// payload (vnext#1233): the one shape a JSON Patch document is accepted in. Set ONLY by that action
    /// (<c>InstanceController.TransitionAsync</c>); never bound from a request, never carried on a header, never
    /// persisted. An envelope, a raw-mode body and every runtime relay arrive without it and are refused by a transition
    /// that takes JSON Patch.
    /// </summary>
    public bool JsonPatchBody { get; set; }

    /// <summary>
    /// The request declared <c>Content-Type: application/json-patch+json</c> (vnext#1233). Accepted, not required, by a
    /// transition that takes JSON Patch; refused (415) by every other. SERVER-ONLY, set by the public transition action.
    /// </summary>
    public bool JsonPatchMedia { get; set; }

    /// <summary>
    /// Creates a WorkflowExecutionContext from this TransitionInput for manual transition execution.
    /// </summary>
    /// <param name="instanceId">The workflow instance identifier</param>
    /// <param name="flowVersion">The workflow version</param>
    /// <param name="transitionKey">The transition key to execute</param>
    /// <returns>A new WorkflowExecutionContext instance</returns>
    public WorkflowExecutionContext ToExecutionContext(string instanceId, string flowVersion, string transitionKey)
    {
        return new WorkflowExecutionContext
        {
            Domain = Domain,
            InstanceId = instanceId,
            WorkflowKey = Workflow,
            WorkflowVersion = flowVersion,
            TransitionKey = transitionKey,
            TriggerType = TriggerType.Manual, // TransitionInput always represents manual triggers
            Mode = Sync ? ExecMode.Sync : ExecMode.Async,
            CallerMode = Sync ? ExecMode.Sync : ExecMode.Async,
            CorrelationId = CorrelationId ?? Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Headers = Headers,
            RouteValues = RouteValues,
            Termination = Termination,
            Data = new TransitionDataInfo(Data?.Key, Data?.Attributes)
            {
                Tags = Data?.Tags,
                Stage = Data?.Stage,
            },
            IsReentry = false, // Manual transitions are never re-entry
            IsPreReserved = ChainReserved,
            TrustedPayload = TrustedPayload
        };
    }
}

public sealed class TransitionDataInput
{
    public TransitionDataInput()
    {
        
    }

    public TransitionDataInput(JsonElement? attributes)
    {
        Attributes = attributes;
    }
    
    public string? Key { get; set; }
    public string[]? Tags { get; set; }
    public JsonElement? Attributes { get; set; }

    /// <summary>
    /// Optional stage label for the instance (max 120 characters).
    /// </summary>
    [StringLength(InstanceConstants.MaxStageLength)]
    public string? Stage { get; set; }
}

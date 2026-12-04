using System.Text.Json;
using BBT.Aether.Aspects;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Shared;

namespace BBT.Workflow.Execution;

/// <summary>
/// Input data for workflow execution operations.
/// Contains all necessary information to execute a transition.
/// </summary>
public sealed class WorkflowExecutionContext
{
    /// <summary>Gets or sets the domain/tenant identifier.</summary>
    [Enrich(Name = "vnext.domain")]
    public string Domain { get; set; } = default!;
    
    /// <summary>Gets or sets the workflow instance identifier.</summary>
    [Enrich(Name = "vnext.instance.id")]
    public string InstanceId { get; set; }
    
    /// <summary>Gets or sets the workflow key.</summary>
    [Enrich(Name = "vnext.flow.key")]
    public string WorkflowKey { get; set; } = default!;
    
    /// <summary>Gets or sets the workflow version (optional, uses latest if not specified).</summary>
    [Enrich(Name = "vnext.flow.version")]
    public string? WorkflowVersion { get; set; }

    /// <summary>
    /// The definition already resolved for THIS context's own coordinates
    /// (<see cref="Domain"/> / <see cref="WorkflowKey"/> / <see cref="WorkflowVersion"/>), carried so
    /// the layers below do not resolve it again.
    /// <para>
    /// A request resolves its flow at intake and the runner resolves it again to open the workflow
    /// scope, and the context factory a third time — each paying a generation-token round trip and a
    /// full deserialize of the definition. Because the value is only ever set from a resolution made
    /// with these same three fields, a consumer asking with them cannot get a different definition
    /// than it would have loaded itself; no version-spelling comparison is needed.
    /// </para>
    /// <para>
    /// Transport-only: never serialized and never mapped into <c>TransitionJobPayload</c>, so a job
    /// re-entry resolves the definition fresh rather than inheriting a stale one across a hop.
    /// </para>
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Definitions.Workflow? ResolvedWorkflow { get; set; }

    /// <summary>
    /// Set by a caller that already validated this request's payload against the transition's
    /// schema, so the execution entry below runs policy validation only instead of resolving the
    /// schema and re-validating the same bytes.
    /// <para>
    /// Only the START path sets it: it must validate before the instance row is persisted, which is
    /// earlier than any execution entry runs. A plain transition request leaves it false and is
    /// validated once, by whichever execution entry it reaches (the async strategy before it
    /// enqueues, the pipeline on the sync path).
    /// </para>
    /// <para>
    /// Transport-only, like <see cref="ResolvedWorkflow"/>: never serialized, never mapped into
    /// <c>TransitionJobPayload</c>. A hop must never inherit another hop's claim to have validated.
    /// </para>
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PayloadSchemaValidated { get; set; }

    /// <summary>
    /// Set by the START path when creating the instance already stored this request's payload as the
    /// initial data version, unchanged: the start transition maps nothing (no script, no output block),
    /// so the payload it carries is byte for byte the delta that was just appended. The start hop then
    /// skips its own append, which could only ever find "no change" — after a transaction, the
    /// per-instance row lock, a head read and a commit.
    /// <para>
    /// A mapped start transition never sets it: its script runs again in the pipeline and may produce
    /// something else (it sees the initial data the first run did not), so that append stays.
    /// Transport-only, like <see cref="PayloadSchemaValidated"/>: never serialized, never mapped into
    /// <c>TransitionJobPayload</c> (an async start's job re-entry appends as before) and never copied
    /// onto a continuation hop.
    /// </para>
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool InitialDataPersisted { get; set; }

    /// <summary>
    /// The instance this request has just created and committed, handed to its own start — the sync start
    /// hop, or the async start's accept — so it does not read the row back. The context factory attaches it
    /// Unchanged to the unit of work (<c>IInstanceRepository.TryAttachHandedOverAsync</c>) and clears this field,
    /// so it is used once; when it cannot be attached the row is loaded as before. An async accept that
    /// receives it also skips the duplicate-job probe: no job can exist for an instance this request created.
    /// <para>
    /// Set only by the start path, and only where nothing outside the mapped columns differs between
    /// the created and a loaded instance: not for a <c>history: none</c> flow (its creation leaves the
    /// payload in an in-memory buffer a load would not have). Transport-only like
    /// <see cref="ResolvedWorkflow"/>: never serialized, never mapped into <c>TransitionJobPayload</c>
    /// (an async start's job loads), never copied onto a continuation hop.
    /// </para>
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Instances.Instance? CreatedInstance { get; set; }

    /// <summary>
    /// The instance a transition request's intake read no-tracking (<c>IInstanceRepository.LoadForIntakeAsync</c>),
    /// handed to the execution entry — the sync pipeline's context, or the async accept's — so it does not read the
    /// row a second time. The context factory attaches it Unchanged (<c>IInstanceRepository.TryAttachHandedOverAsync</c>)
    /// and clears this field, so it is used once; a terminal instance, or one that cannot be attached, is loaded as
    /// before. Unlike <see cref="CreatedInstance"/> it does not prove that no job exists: the async accept keeps its
    /// duplicate-job probe. Transport-only like <see cref="CreatedInstance"/>: never serialized, never mapped into
    /// <c>TransitionJobPayload</c>, never copied onto a continuation hop.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Instances.Instance? IntakeInstance { get; set; }

    /// <summary>
    /// The payload was produced by the runtime itself (subflow input mapping, trigger task), not by a
    /// client; <c>x-storage</c> references in it are kept as is. Copied from the input's server-only
    /// <c>TrustedPayload</c> flag. Transport-only, never serialized: a hop must not inherit another's trust.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TrustedPayload { get; set; }

    /// <summary>
    /// The request is a relay an OLDER-version parent sent with the chain-reserve claim
    /// (<c>TransitionInput.ChainReserved</c>): it enters pre-reserved (<see cref="IsPreReserved"/>),
    /// yet its body is a client payload that no level has run the x-storage file swap on — the older
    /// parent's accept skipped the swap because it relays, and a pre-reserved request reads as
    /// "already validated" everywhere else. The sync pipeline runs the swap for it regardless of
    /// <see cref="IsPreReserved"/>; at a level that relays it further the swap is still left to the leaf.
    /// <para>
    /// Set ONLY by the transition intake (<c>InstanceCommandAppService</c>) from the input's claim.
    /// A background-job re-entry (<c>TransitionJobHandler</c>) is pre-reserved too but never sets
    /// this: its payload was swapped at the accept that enqueued it. Transport-only, never
    /// serialized, never copied onto a continuation hop. Removed with the
    /// <c>subflow-chain-reserve-claim</c> deprecation.
    /// </para>
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ChainReservedRelay { get; set; }

    /// <summary>
    /// Set by the transition pipeline when this instance did not admit the request payload: the condition
    /// under which the file admission skips the <c>x-storage</c> swap (<c>SubflowForwardRule.WillForward</c>,
    /// whatever the pipeline profile — the payload belongs to the active SubFlow, which swaps it against its
    /// own master schema). <see cref="Data"/> then keeps the unswapped request payload and is not this
    /// instance's hop input, so the sync response's declarative output block reads <c>input</c> as null.
    /// Read only by <c>InstanceCommandAppService</c>. Transport-only, never serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HopPayloadNotAdmitted { get; set; }

    /// <summary>Gets or sets the transition key to execute.</summary>
    [Enrich(Name = "vnext.transition.key")]
    public string TransitionKey { get; set; } = default!;
    
    /// <summary>Gets or sets the trigger type for this execution.</summary>
    public TriggerType TriggerType { get; set; }
    
    /// <summary>Gets or sets the execution mode (sync/async).</summary>
    public ExecMode Mode { get; set; } = ExecMode.Sync;

    /// <summary>Gets or sets the original caller's execution mode intent. Used for subflow propagation; defaults to Mode.</summary>
    public ExecMode CallerMode { get; set; } = ExecMode.Sync;
    
    /// <summary> Get or sets the execution actor (default: User) </summary>
    public ExecutionActor Actor { get; set; } = ExecutionActor.User;
    
    /// <summary>Gets or sets the correlation identifier.</summary>
    public string? CorrelationId { get; set; }
    
    /// <summary>Gets or sets the causation identifier.</summary>
    public string? CausationId { get; set; }
    
    /// <summary>Gets or sets the timestamp when this execution was requested.</summary>
    public DateTimeOffset? RequestedAt { get; set; }
    
    /// <summary>Gets or sets the request headers.</summary>
    public Dictionary<string, string?> Headers { get; set; } = new();
    
    /// <summary>Gets or sets the execution context information for re-entry scenarios.</summary>
    public ExecutionInfo? Execution { get; set; }
    
    /// <summary>Gets or sets whether this is a re-entry execution.</summary>
    public bool IsReentry { get; set; }

    /// <summary>
    /// Gets or sets whether auto-chain continuations should be enqueued as separate background
    /// jobs (transition-per-job) rather than executed in-process. Set by the job handler when
    /// the TransitionPerJob feature is enabled. Propagated to <see cref="TransitionExecutionContext"/>.
    /// </summary>
    public bool EnqueueContinuations { get; set; }

    /// <summary>
    /// Gets or sets whether the instance was already reserved (flipped to Busy) for this
    /// execution before the pipeline runs — set by the transition job handler for async-accept
    /// re-entries and chain continuation jobs. Pre-reserved executions skip the Busy admission
    /// check and the reserve.
    /// </summary>
    public bool IsPreReserved { get; set; }

    /// <summary>
    /// Gets or sets whether the accept that produced this execution reserved the instance's whole
    /// active SubFlow chain down to the leaf. Read by <c>ForwardToActiveSubflowStep</c> to stamp
    /// the claim onto the forward so the leaf admits it as an owner re-entry rather than 409-ing
    /// on the Busy the accept pre-set. Distinct from <see cref="IsPreReserved"/>, which every job
    /// re-entry sets: only a genuine chain reserve may be claimed.
    /// </summary>
    public bool SubflowChainReserved { get; set; }

    /// <summary>
    /// Gets or sets whether the caller takes the identity-only response (<c>Id</c>, <c>Key</c>,
    /// <c>Status</c>) — a runtime-internal relay such as a SubFlow forward, which sets
    /// <c>SuppressResponseEnrichment</c> on its input. Server-only, never read from a request body.
    /// Read by <c>TransitionRunner</c>: such a caller projects nothing from the settled aggregate,
    /// so an intermediate level of a forward chain whose child is still running skips the
    /// post-commit settlement reload.
    /// </summary>
    public bool IdentityOnlyResponse { get; set; }

    /// <summary>
    /// Gets or sets whether the caller builds its response from its own re-read of the instance — a
    /// client-facing sync start or transition, whose enrichment reloads the row unless the run hands it a
    /// non-Busy instance. Server-only, set by <c>InstanceCommandAppService</c>; false for jobs, runtime
    /// relays and async accepts. Read by <c>TransitionRunner.IsSettleFreeClientHandoff</c>: only such a
    /// caller may take the status from that re-read instead of from a settlement.
    /// </summary>
    public bool ResponseRereadsInstance { get; set; }

    /// <summary>
    /// Gets or sets whether this execution owns the instance's Busy lifecycle. Set by the
    /// pipeline admission (reserve/takeover/owner re-entry ⇒ true; subflow forward ⇒ false;
    /// updateData ⇒ opportunistic). Only status owners may resolve/settle the instance status —
    /// a non-owning updateData running beside an in-flight chain must never flip the owner's
    /// Busy. Propagated across inline continuation hops.
    /// </summary>
    public bool OwnsStatus { get; set; }

    /// <summary>
    /// Gets or sets whether this execution starts holding the instance's continuation claim (set by
    /// <c>IParkedGateRecheck</c> for the gate winner it hands over). Server-only.
    /// </summary>
    public bool HoldsContinuationClaim { get; set; }

    /// <summary>Gets or sets typed terminal-cascade context for this execution.</summary>
    public TerminationContext? Termination { get; set; }

    /// <summary>Gets or sets whether this transition was requested by an error boundary (e.g. Rollback/Notify). When true, state policy checks are bypassed so the transition can run from any state.</summary>
    public bool IsErrorBoundaryTransition { get; set; }
    
    /// <summary>Gets or sets the transition data payload.</summary>
    public TransitionDataInfo? Data { get; set; }
    
    /// <summary>Gets or sets the route values from the HTTP request.</summary>
    public Dictionary<string, string?> RouteValues { get; set; } = new();
    
    /// <summary>Gets or sets retry information for retry operations.</summary>
    public RetryInfo? Retry { get; set; }
}

/// <summary>
/// Contains information about a retry operation.
/// </summary>
public sealed class RetryInfo
{
    /// <summary>Gets or sets the ID of the transition being retried.</summary>
    public Guid TransitionId { get; set; }
}

public sealed class TransitionDataInfo 
{
    public TransitionDataInfo()
    {
        
    }
    
    public TransitionDataInfo(JsonElement? attributes)
    {
        Attributes = attributes;
    }

    public TransitionDataInfo(string? key, JsonElement? attributes) : this(attributes)
    {
        Key = key;
    }
    
    public string? Key { get; set; }
    public JsonElement? Attributes  { get; set; }
    public string[]? Tags { get; set; }
    public string? Stage { get; set; }
}

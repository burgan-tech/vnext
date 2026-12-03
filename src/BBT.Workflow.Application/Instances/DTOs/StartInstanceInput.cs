using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using BBT.Aether;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;

namespace BBT.Workflow.Instances;

public sealed class StartInstanceInput(
    string domain,
    string workflow,
    string? version = null,
    bool sync = false) : IHasDomain
{
    public string Domain { get; set; } = domain;
    public string Workflow { get; set; } = workflow;
    public string? Version { get; set; } = version;
    public bool Sync { get; set; } = sync;
    public CreateInstanceInput Instance { get; set; }
    public Dictionary<string, string?> Headers { get; set; } = new();
    public Dictionary<string, string?> RouteValues { get; set; } = new();

    /// <summary>
    /// When true, returns 409 Conflict if an active instance with same key exists.
    /// Used for service-to-service calls to prevent false positive correlations.
    /// Default false preserves idempotent behavior for client calls.
    /// </summary>
    public bool StrictIdempotency { get; set; } = false;

    /// <summary>
    /// When true, a <see cref="Sync"/> start still awaits the pipeline but returns an identity-only
    /// response (<c>Id</c>, <c>Key</c>, <c>Status</c>): no read-only reload, no schema field filter,
    /// no script context, no extension pass.
    /// <para>
    /// SERVER-ONLY. Never bound from a client request — the public start endpoint constructs
    /// <see cref="StartInstanceInput"/> itself. Set by the runtime's own child-start surfaces
    /// (<c>SubflowStarter</c> locally, the <c>sub/instances/start</c> endpoint cross-domain), which
    /// read <c>IsSuccess</c> from the response and nothing else; projecting attributes, ETag and
    /// extensions there was discarded work on every subflow start.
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
    /// The start transition's <c>transientInput</c> values (vnext#1237), taken out of <see cref="CreateInstanceInput.Attributes"/>
    /// by the start validation before anything is persisted. In memory only: the start mapping and the start hop read it,
    /// nothing serializes it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TransientInputValues? TransientInput { get; set; }

    /// <summary>
    /// Creates a WorkflowExecutionContext from this StartInstanceInput for starting a new workflow instance.
    /// </summary>
    /// <param name="instanceId">The workflow instance identifier</param>
    /// <param name="startTransitionKey">The start transition key to execute</param>
    /// <returns>A new WorkflowExecutionContext instance</returns>
    public WorkflowExecutionContext ToExecutionContext(Guid instanceId, string startTransitionKey)
    {
        return new WorkflowExecutionContext
        {
            Domain = Domain,
            InstanceId = instanceId.ToString(),
            WorkflowKey = Workflow,
            WorkflowVersion = Version,
            TransitionKey = startTransitionKey,
            TriggerType = TriggerType.Manual, // Start transitions are always manual,
            Mode = Sync ? ExecMode.Sync : ExecMode.Async,
            CallerMode = Sync ? ExecMode.Sync : ExecMode.Async,
            CorrelationId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Headers = Headers,
            RouteValues = RouteValues,
            Data = new TransitionDataInfo(Instance.Attributes)
            {
                Tags = Instance.Tags,
                Stage = Instance.Stage
            },
            IsReentry = false, // Start transitions are never re-entry
            TrustedPayload = TrustedPayload,
            TransientInput = TransientInput,
            // A runtime-internal child start (SubflowStarter, cross-domain sub-start) reads only the
            // resolved version back: the runner may answer identity-only and skip the no-op
            // settlement at that level (TransitionRunner.IsSettleFreeStartSubflowHandoff). The
            // transition path has carried this flag since the forward relay's settle elision; the
            // start path never did, so every intermediate level of a nested start chain settled.
            IdentityOnlyResponse = SuppressResponseEnrichment
        };
    }
}

public sealed class CreateInstanceInput: IHasExtraProperties
{
    public Guid? Id { get; set; }
    
    [StringLength(InstanceConstants.MaxKeyLength)]
    public string? Key { get; set; }

    public string[]? Tags { get; set; }
    public JsonElement? Attributes { get; set; }
    public string? Callback { get; set; }

    /// <summary>
    /// Optional stage label for the instance (max 120 characters).
    /// </summary>
    [StringLength(InstanceConstants.MaxStageLength)]
    public string? Stage { get; set; }

    public ExtraPropertyDictionary ExtraProperties { get; set; } = new();
}

public sealed class StartInstanceOutput : InstanceOutputBase
{
    /// <summary>
    /// The full flow version the runtime resolved for this instance — a floating request ("1.0")
    /// answers with the concrete version it landed on. Null from a runtime that predates the field.
    /// </summary>
    public string? FlowVersion { get; set; }

    /// <summary>
    /// The SubFlow child's latest <c>sub:state-changed</c> notification, as of this response. Set only on
    /// a runtime-internal sync child start (<c>sub/instances/start</c>) of a SubFlow child that has
    /// published one; null everywhere else, so a client start never carries it. Lets a parent in
    /// another domain record the state its child rests in when the outbox copy cannot reach it — the
    /// child domain's Inbox drops a notification whose parent lives elsewhere. Null from a runtime that
    /// predates the field: the parent then behaves as before.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SubStateSnapshot? SubState { get; set; }
}

/// <summary>
/// The values of a SubFlow child's <c>InstanceSubStateChangedEvent</c>, carried on its runtime start
/// response. Same meaning field for field as the event.
/// </summary>
public sealed class SubStateSnapshot
{
    /// <summary>The child's effective state.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Type of <see cref="State"/>.</summary>
    public StateType StateType { get; set; }

    /// <summary>Subtype of <see cref="State"/>.</summary>
    public StateSubType StateSubType { get; set; }

    /// <summary>The child's effective status code at rest.</summary>
    public string? Status { get; set; }

    /// <summary>The child's notification counter for this notification (the ordering authority).</summary>
    public long NotificationSeq { get; set; }

    /// <summary>When the child last changed.</summary>
    public DateTime ChangedAt { get; set; }

    /// <summary>
    /// The child's latest notification, or null when it is not a SubFlow child or has published none.
    /// </summary>
    public static SubStateSnapshot? From(Instance? instance)
    {
        if (instance is not { IsSubFlow: true, SubStateNotificationSeq: > 0 } || instance.EffectiveState is null)
            return null;

        return new SubStateSnapshot
        {
            State = instance.EffectiveState,
            // Same fallbacks as Instance.PublishSubStateChangedEvent.
            StateType = instance.EffectiveStateType ?? StateType.Intermediate,
            StateSubType = instance.EffectiveStateSubType ?? StateSubType.None,
            Status = instance.EffectiveStatus.Code,
            NotificationSeq = instance.SubStateNotificationSeq,
            ChangedAt = instance.ModifiedAt ?? instance.CreatedAt
        };
    }
}

/// <summary>
/// Information about active SubFlow/SubProcess correlations
/// </summary>
public sealed class InstanceCorrelationInfo
{
    public Guid CorrelationId { get; set; }
    public string ParentState { get; set; } = string.Empty;
    public Guid SubFlowInstanceId { get; set; }
    public SubFlowType SubFlowType { get; set; }
    public string SubFlowDomain { get; set; } = string.Empty;
    public string SubFlowName { get; set; } = string.Empty;
    public string? SubFlowVersion { get; set; }
    public bool IsCompleted { get; set; }
}
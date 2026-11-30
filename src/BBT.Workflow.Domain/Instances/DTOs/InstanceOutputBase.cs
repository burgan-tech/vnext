using System.Text.Json;
using System.Text.Json.Serialization;

namespace BBT.Workflow.Instances;

/// <summary>
/// Base output shared by instance operation responses (Start, Transition, etc.).
/// </summary>
public abstract class InstanceOutputBase
{
    /// <summary>
    /// The workflow instance identifier.
    /// </summary>
    public Guid Id { get; set; }

    public string? Key { get; set; }

    /// <summary>
    /// Instance status (Active, Busy, Completed, etc.)
    /// </summary>
    public InstanceStatus? Status { get; set; }

    /// <summary>
    /// The status a client observes for this instance: the deepest active SubFlow's status when one
    /// is running, otherwise <see cref="Status"/>. Same value as <c>metadata.effectiveStatus</c> on
    /// the instance GET and as the state function's <c>status</c>. Populated only when sync=true —
    /// an async accept answers from the admission decision with no instance projection in hand.
    /// </summary>
    public InstanceStatus? EffectiveStatus { get; set; }

    /// <summary>
    /// The state this instance itself rests in after the sync run — same value and same name as
    /// <c>currentState</c> on the instance GET. Deliberately NOT called <c>state</c>: the state
    /// function's <c>state</c> is the active SubFlow leaf's (it descends), this one never descends.
    /// Populated only when sync=true, including the identity-only answer a runtime-internal child
    /// start or relay gets (vnext#1182) — read from the instance already in hand, never a DB read.
    /// </summary>
    public string? CurrentState { get; set; }

    /// <summary>
    /// The state a client observes for this instance: the active SubFlow's state when one is
    /// running, otherwise <see cref="CurrentState"/>. Same value as <c>effectiveState</c> on the
    /// instance GET (the persisted column, no descent). Populated only when sync=true, like
    /// <see cref="CurrentState"/>.
    /// </summary>
    public string? EffectiveState { get; set; }

    /// <summary>
    /// Instance attributes filtered by master-schema role grants. Populated only when sync=true.
    /// </summary>
    public JsonElement? Attributes { get; set; }

    /// <summary>
    /// Representation ETag (SHA256 of canonical response JSON), returned with quotes per RFC 7232. Populated only when sync=true.
    /// </summary>
    public string? ETag
    {
        get => _etag is null ? null : $"\"{_etag.Replace("\"", "")}\"";
        set => _etag = value;
    }
    private string? _etag;

    /// <summary>
    /// Entity (DB row) version for concurrency, returned with quotes per RFC 7232. Populated only when sync=true.
    /// </summary>
    public string? EntityEtag
    {
        get => _entityEtag is null ? null : $"\"{_entityEtag.Replace("\"", "")}\"";
        set => _entityEtag = value;
    }
    private string? _entityEtag;

    /// <summary>
    /// Always an EMPTY map on a sync response, and absent on an async one. Start and transition
    /// stopped evaluating extensions in 0.0.93 — they are enrichment no client reads off a write
    /// response — but the key is kept so the response shape does not change. Ask a read surface
    /// for extension values: <c>GET .../functions/data?extensions=</c>, the instance GET/list, or
    /// the extensions endpoint.
    /// </summary>
    public Dictionary<string, object>? Extensions { get; set; }

    /// <summary>
    /// Whether the transition was executed ASYNCHRONOUSLY (accepted + enqueued) rather than run inline
    /// (vnext#1003). Reflects the EFFECTIVE mode — after the flow/transition <c>executionType</c> definition
    /// may have overridden the caller's <c>sync</c> query parameter — so the controller shapes the response
    /// (200 vs 202) by what actually ran. <c>null</c> means the execution path did not determine it (e.g. an
    /// idempotent early return that ran no pipeline); the controller then falls back to the caller's
    /// <c>sync</c> query parameter. Not serialized — internal transport to the controller mapper.
    /// </summary>
    [JsonIgnore]
    public bool? ExecutedAsync { get; set; }

    /// <summary>
    /// Carries the pipeline's committed instance for sync enrichment.
    /// Avoids an additional DB round-trip when building the sync response.
    /// Not serialized — internal transport between pipeline and AppService only.
    /// </summary>
    [JsonIgnore]
    public Instance? PipelineInstance { get; set; }

    /// <summary>
    /// True when the run skipped the post-commit settlement of a SubFlow handoff that could not write, so
    /// <see cref="Status"/> is a placeholder and the sync enrichment takes the status from its re-read of
    /// the instance. Scoped to that one case: every other output keeps the enrichment's usual status rule.
    /// Not serialized — internal transport between pipeline and AppService only.
    /// </summary>
    [JsonIgnore]
    public bool StatusFromResponseRead { get; set; }

    /// <summary>
    /// True when a workflow output script ran (sync=true, non-subflow, script configured).
    /// Signals the mapper to bypass the standard envelope and return the mapped payload
    /// directly — even when <see cref="OutputData"/> is null (intentional empty response).
    /// Not serialized — internal transport between AppService and the controller mapper only.
    /// </summary>
    [JsonIgnore]
    public bool HasOutputResponse { get; set; }

    /// <summary>Mapped payload returned as the raw response body. May be null. Not serialized.</summary>
    [JsonIgnore]
    public object? OutputData { get; set; }

    /// <summary>Optional HTTP status code from the output script. Not serialized.</summary>
    [JsonIgnore]
    public int? OutputStatusCode { get; set; }

    /// <summary>Optional response headers from the output script. Not serialized.</summary>
    [JsonIgnore]
    public Dictionary<string, string>? OutputHeaders { get; set; }
}

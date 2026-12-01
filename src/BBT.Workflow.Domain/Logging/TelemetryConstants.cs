using System;
using System.Collections.Generic;
namespace BBT.Workflow.Logging;

/// <summary>
/// Constants for OpenTelemetry span attributes used throughout the vNext workflow system.
/// Centralizes all telemetry-related string constants for maintainability.
/// </summary>
public static class TelemetryConstants
{
    /// <summary>
    /// Tag names for OpenTelemetry span attributes.
    /// </summary>
    public static class TagNames
    {
        public const string Domain = "vnext.domain";
        public const string Flow = "vnext.flow.key";
        public const string FlowVersion = "vnext.flow.version";
        /// <summary>The flow version as requested (<c>latest</c>, MAJOR, MAJOR.MINOR, artifact or full).</summary>
        public const string FlowVersionRequested = "vnext.flow.version.requested";
        /// <summary>The flow's default-version pointer that took part in the resolution, when one is set.</summary>
        public const string FlowVersionPointer = "vnext.flow.version.pointer";
        /// <summary>The rule that resolved the flow version: <c>automatic</c>, <c>explicit</c>, <c>default</c> or <c>ceiling</c>.</summary>
        public const string FlowVersionSource = "vnext.flow.version.source";
        public const string InstanceId = "vnext.instance.id";
        /// <summary>
        /// Vendor-neutral workflow instance identifier used to correlate telemetry
        /// emitted by dependencies that are not part of vNext.
        /// </summary>
        public const string WorkflowInstanceId = "workflow.instance.id";
        /// <summary>
        /// Business-operation correlation identifier. This is intentionally separate
        /// from the per-request X-Request-Id and the W3C trace identifier.
        /// </summary>
        public const string CorrelationId = "correlation.id";
        /// <summary>
        /// <c>true</c> when the HTTP client disconnected before a start/transition run finished; the
        /// run continued on its own run token instead of the cancelled request token (vnext#1258).
        /// </summary>
        public const string ClientAborted = "vnext.client.aborted";
        /// <summary>
        /// Primary subject exposed by the gateway authentication chain.
        /// It is propagated as correlation metadata only.
        /// </summary>
        public const string Sub = "sub";
        /// <summary>
        /// Actor subject exposed by the gateway authentication chain.
        /// </summary>
        public const string ActSub = "act.sub";
        public const string InstanceKey = "vnext.instance.key";
        public const string TransitionKey = "vnext.transition.key";
        public const string TriggerType = "vnext.trigger.type";
        public const string HandlerName = "vnext.handler.name";
        public const string TaskKey = "vnext.task.key";
        public const string TaskType = "vnext.task.type";

        /// <summary>Task trigger origin (OnExecute/OnEntry/OnExit/Extension/…): <c>vnext.task.trigger</c>.</summary>
        public const string TaskTrigger = "vnext.task.trigger";

        /// <summary>Stable identity of one fan-out item within its batch.</summary>
        public const string FanOutItemKey = "vnext.fanout.item.key";

        /// <summary>Zero-based position of a fan-out item in its batch.</summary>
        public const string FanOutItemIndex = "vnext.fanout.item.index";

        /// <summary>
        /// The batch's readability label for one item (<c>FanOutTask.ItemAlias</c>), or a neutral
        /// substitute when the task declares none. Always present, so a trace query can group on it
        /// without having to handle a missing attribute.
        /// </summary>
        public const string FanOutItemAlias = "vnext.fanout.item.alias";

        /// <summary>
        /// Milliseconds a fan-out item spent queueing for its concurrency slots before execution
        /// began. Separates "the batch is slow because it is throttled" from "the batch is slow
        /// because one item is slow" without correlating two spans.
        /// </summary>
        public const string FanOutItemQueueWaitMs = "vnext.fanout.item.queue_wait_ms";
        public const string Layer = "vnext.layer";
        public const string SpanCategory = "vnext.span.category";

        /// <summary>Caller-role provider that answered: <c>default</c> or <c>morph-idm</c>.</summary>
        public const string AuthProvider = "vnext.auth.provider";
        /// <summary>
        /// True when the request-scope memo answered and no provider call was made. Counting spans
        /// with this false against the provider's HTTP client spans is how the one-call-per-request
        /// guarantee is verified in production.
        /// </summary>
        public const string AuthMemoHit = "vnext.auth.memo.hit";
        /// <summary>How many roles the caller holds. Zero denies every allowlist grant downstream.</summary>
        public const string AuthRoleCount = "vnext.auth.roles.count";
        /// <summary><c>resolved</c> | <c>empty</c> | <c>failed</c>.</summary>
        public const string AuthOutcome = "vnext.auth.outcome";
        /// <summary>
        /// The authorization verdict itself: true when the caller was allowed. Deliberately just the
        /// bit plus the role COUNT — never grant expressions, role names or caller identity, which
        /// would move an access decision's inputs into a telemetry system with a different access
        /// boundary.
        /// </summary>
        public const string AuthDecision = "vnext.auth.decision";

        /// <summary>
        /// Set on a decision that was NOT taken at the instance the request descended to. Today only
        /// <c>leaf-missing</c>: the active SubFlow's child could not be loaded yet, so the deepest existing
        /// instance decided (vnext#1181). Absent on every ordinary decision.
        /// </summary>
        public const string AuthFallback = "vnext.auth.fallback";

        /// <summary>How many transition keys a filtering pass was asked about.</summary>
        public const string AuthKeysEvaluated = "vnext.auth.keys.evaluated";

        /// <summary>How many of them survived the filter.</summary>
        public const string AuthKeysAllowed = "vnext.auth.keys.allowed";

        /// <summary>
        /// How many role-grant evaluators the pass constructed. One is the healthy shape; a number
        /// tracking the key count is the N+1 — and building an evaluator serializes the instance's
        /// full latest data, so it is not a cheap allocation.
        /// </summary>
        public const string AuthEvaluatorCreations = "vnext.auth.evaluator.creations";

        /// <summary>How many view rules were evaluated before one matched.</summary>
        public const string ViewRulesEvaluated = "vnext.view.rules.evaluated";

        /// <summary>The key of the view that won, or absent when none matched.</summary>
        public const string ViewSelected = "vnext.view.selected";

        /// <summary>
        /// How an Inbox forward ended: <c>ok</c>, <c>transient</c> (will be re-delivered),
        /// <c>gate_refused</c> (the sub-endpoint gate refused it; will be re-delivered),
        /// <c>non_transient</c> (dropped on purpose), <c>timeout</c> or <c>unreachable</c>. All of
        /// them would otherwise collapse into a generic HTTP client span, which is why a delayed
        /// delivery cannot be told from a dropped one.
        /// </summary>
        public const string ForwardOutcome = "vnext.forward.outcome";

        /// <summary>HTTP status of a forward that got a response, for the two failing outcomes.</summary>
        public const string ForwardStatusCode = "vnext.forward.status_code";

        /// <summary>
        /// The sub-endpoint gate's decision on a runtime-internal call (vnext#1265):
        /// <c>admitted_runtime</c>, <c>admitted_grant</c>, <c>would_refuse</c>, <c>refused</c> or
        /// <c>unavailable</c>.
        /// </summary>
        public const string GateDecision = "vnext.gate.decision";

        /// <summary>
        /// Why the grants did not admit the caller: <c>grant_denied</c> or <c>roles_unavailable</c>. Set only on
        /// <c>would_refuse</c>, <c>refused</c> and <c>unavailable</c>; the token verdict is <see cref="RuntimeCallerVerdict"/>.
        /// </summary>
        public const string GateReason = "vnext.gate.reason";

        /// <summary>
        /// The runtime-caller token verdict on a gated call: <c>valid</c>, <c>missing</c>, <c>malformed</c>,
        /// <c>unknown_key</c>, <c>bad_signature</c> or <c>clock_skew</c>.
        /// </summary>
        public const string RuntimeCallerVerdict = "vnext.runtime_caller.verdict";

        /// <summary>The runtime path a runtime-caller token claims: <c>subflow</c>, <c>subprocess</c>, <c>relay</c>, <c>inbox</c>.</summary>
        public const string RuntimeCallerClass = "vnext.runtime_caller.class";

        /// <summary>The domain a runtime-caller token claims to come from.</summary>
        public const string RuntimeCallerDomain = "vnext.runtime_caller.domain";

        /// <summary>The key id a runtime-caller token names (never the key).</summary>
        public const string RuntimeCallerKeyId = "vnext.runtime_caller.kid";

        /// <summary>Receiver clock minus token timestamp, in seconds, for a genuine token.</summary>
        public const string RuntimeCallerSkewSeconds = "vnext.runtime_caller.skew_s";

        /// <summary>Which event action an intake handled: <c>start</c> or <c>transition</c>.</summary>
        public const string EventAction = "vnext.event.action";

        /// <summary>
        /// How an incoming event was correlated to an instance: <c>mappingKey</c> (the mapping
        /// returned an InstanceKey), <c>selector</c> (a query resolved one), <c>none</c> (no active
        /// instance matched — a normal answer, acked on purpose) or <c>dropped</c>.
        /// </summary>
        public const string EventCorrelation = "vnext.event.correlation";
        /// <summary>
        /// The caller's organizational posting. Part of the identity the provider keys its answer on
        /// (with sub and act_sub), so a wrong or missing role set is unexplainable without it.
        /// </summary>
        public const string AuthPosition = "vnext.auth.position";
        /// <summary>Provider HTTP status when the call failed with a response rather than an exception.</summary>
        public const string AuthProviderStatusCode = "vnext.auth.provider.status_code";
        /// <summary>
        /// Why a <c>failed</c> resolution failed — one of <see cref="AuthFailureKinds"/>. A failure
        /// resolves to an empty role set, so this is what tells an outage (<c>timeout</c>,
        /// <c>transport</c>, <c>http_status</c>) apart from a provider defect (<c>parse</c>) in a trace
        /// where every one of them looks like a caller who holds nothing.
        /// </summary>
        public const string AuthFailureKind = "vnext.auth.failure_kind";
        /// <summary>
        /// Which shape an <c>empty</c> answer took — one of <see cref="AuthEmptyReasons"/>.
        /// </summary>
        public const string AuthEmptyReason = "vnext.auth.empty_reason";

        /// <summary>
        /// 1-based level of a built-in function's descent into an active subflow. Depth 1 is the
        /// first child; the caller's own level has no descent span and is therefore not numbered.
        /// </summary>
        public const string SubflowDepth = "vnext.subflow.depth";
        /// <summary>
        /// <c>local</c> (in-process re-entry) or <c>remote</c> (HTTP to another domain). The two
        /// transports have very different costs and, before this span existed, only the remote one
        /// was visible at all.
        /// </summary>
        public const string DescentTransport = "vnext.descent.transport";
        /// <summary>Which built-in function descended: <c>state</c>, <c>data</c>, <c>schema</c>, <c>master</c>, <c>view</c>, <c>extensions</c>, <c>authorize</c>.</summary>
        public const string DescentFunction = "vnext.descent.function";

        /// <summary>
        /// Which built-in read a request performed, stamped on the TRANSACTION. Built-in and custom
        /// functions share one route template, so without this the APM transaction name is identical
        /// for a state poll, a view read and a custom-function call. Costs zero span documents.
        /// </summary>
        public const string FunctionKey = "vnext.function.key";

        /// <summary>
        /// How a state/data read was answered: <c>notModified</c> (304 from the fingerprint),
        /// <c>cacheHit</c> (cached body), <c>build</c> (full build after a miss) or <c>disabled</c>
        /// (the response cache is off, so it always builds).
        /// <para>
        /// Written on every branch, not only the fast ones. Tagging the fast path alone would leave
        /// the two outcomes on different document types, so every query would need an OR across a
        /// transaction tag and a span tag for one question.
        /// </para>
        /// </summary>
        public const string ReadFastPath = "vnext.read.fastpath";

        /// <summary>
        /// Row security (vnext#1107) was evaluated for this read. Written only for a flow that declares
        /// <c>rowSecurity</c>: a flow without it carries no row-security tag at all.
        /// </summary>
        public const string RowSecurityApplied = "vnext.rowsecurity.applied";

        /// <summary>
        /// Row-security outcome: <c>unrestricted</c>, <c>filtered</c>, <c>excluded</c>, <c>denied-no-match</c>,
        /// <c>denied-no-contribution</c>, <c>denied-resolution-failed</c> or <c>denied-flow-load</c>.
        /// </summary>
        public const string RowSecurityOutcome = "vnext.rowsecurity.outcome";

        /// <summary>Indexes of the matched row-security rules, comma separated (<c>0,2</c>). Never values.</summary>
        public const string RowSecurityRules = "vnext.rowsecurity.rules";

        /// <summary>Names (never values) of the row-security parameters that did not resolve.</summary>
        public const string RowSecurityMissingParams = "vnext.rowsecurity.missing_params";

        /// <summary>The flow version whose row-security rules applied (the default-version pointer's choice, K2).</summary>
        public const string RowSecurityFlowVersion = "vnext.rowsecurity.flow_version";
        /// <summary>
        /// How the wait on the per-key build gate ended: <c>build</c> (this request owns the build)
        /// or <c>coalesced</c> (while it waited, the request that held the gate populated the short
        /// active-subflow cache, so this one served that instead of building).
        /// <para>
        /// The ratio of the two is the only measure of whether the gate earns its place: all
        /// <c>build</c> means it is serialising requests for nothing, and a healthy <c>coalesced</c>
        /// share is the duplicate work it prevented.
        /// </para>
        /// </summary>
        public const string BuildGateOutcome = "vnext.buildgate.outcome";

        /// <summary>
        /// True when the gate was already held on arrival, so this request actually waited. A gate
        /// span with <c>false</c> cost nothing but a span; the span's duration is only a wait when
        /// this is true.
        /// </summary>
        public const string BuildGateContended = "vnext.buildgate.contended";

        /// <summary>
        /// Set only when a descent did NOT yield a usable answer, naming why. Absent on the normal
        /// path — a fallback that leaves no mark is indistinguishable from a successful descent.
        /// </summary>
        public const string DescentOutcome = "vnext.descent.outcome";
        public const string StateFrom = "vnext.state.from";
        public const string StateTo = "vnext.state.to";
        public const string JobName = "vnext.job.name";
        public const string JobType = "vnext.job.type";
        /// <summary>
        /// Parent instance ID for subflow/subprocess correlation in traces and logs.
        /// </summary>
        public const string ParentInstanceId = "vnext.parent.instance.id";
        /// <summary>
        /// Subflow instance ID for subflow/subprocess correlation in traces and logs.
        /// </summary>
        public const string SubflowInstanceId = "vnext.subflow.instance.id";

        /// <summary>
        /// The sub-item's notification counter carried by a <c>sub:state-changed</c> delivery
        /// (<c>SubFlow.StateChange</c>); 0 means the publisher did not report one. The creation-time
        /// notification is the sub-item's first.
        /// </summary>
        public const string SubflowNotificationSeq = "vnext.subflow.notification_seq";

        /// <summary>
        /// How a <c>sub:state-changed</c> reached <c>SubflowStateService</c>: <c>relay</c> (post-commit,
        /// in-process), <c>inbox</c> (outbox → broker → Inbox handler) or <c>start-response</c> (a
        /// cross-domain child's creation state read off its start response by the parent).
        /// </summary>
        public const string SubflowDelivery = "vnext.subflow.delivery";

        /// <summary>
        /// Set on <c>SubFlow.Start</c> when the parent applies the creation state its cross-domain child
        /// reported on the start response — the child published nothing after it, so nothing else reaches
        /// this parent.
        /// </summary>
        public const string SubflowCreationStateFromResponse = "vnext.subflow.creation_state_from_response";

        /// <summary>
        /// When the child published the <c>sub:state-changed</c> (its <c>ChangedAt</c>, ISO 8601 UTC):
        /// the span start minus this is the delivery latency.
        /// </summary>
        public const string SubflowChangedAt = "vnext.subflow.changed_at";
        /// <summary>
        /// Number of request headers carried from the settled SubFlow child that the parent resume
        /// context received (count only, never names or values).
        /// </summary>
        public const string SubflowCarriedHeaderCount = "vnext.subflow.carried_header_count";
        /// <summary>
        /// Root (ancestor) instance ID — the top-level flow in a nested subflow chain (A→B→C→D always carries A's ID).
        /// </summary>
        public const string RootInstanceId = "vnext.root.instance.id";
        /// <summary>
        /// Originating request id (X-Request-Id value) — joins spans/logs across the async
        /// job, Execution and worker hops back to the client request that started them.
        /// <para>
        /// The value is the normalized form of the <c>X-Request-Id</c> header (lowercase, '-'
        /// replaced by '_') so log backends surface it under exactly the name the platform uses
        /// for the header. It carries no dot on purpose: backends that flatten dotted keys
        /// (OpenObserve, Elasticsearch) leave this one untouched, so the queried field is
        /// <c>x_request_id</c> everywhere.
        /// </para>
        /// <para>
        /// Because this key is identical to what Aether's header enricher would produce for
        /// <c>X-Request-Id</c>, that header must NEVER be listed in
        /// <c>Telemetry:Logging:Enrichers:Headers</c> — the enricher writes first and reports a
        /// value fabricated from <c>HttpContext.TraceIdentifier</c> on platform-originated
        /// requests (Dapr job callbacks, pub/sub deliveries), which would then suppress the
        /// correct value stamped from the correlation provider.
        /// </para>
        /// </summary>
        public const string RequestId = "x_request_id";
        public const string SubItemType = "vnext.subitem.type";
        public const string SubItemOutcome = "vnext.subitem.outcome";
        public const string TerminationOrigin = "vnext.termination.origin";
        public const string TerminationInitiator = "vnext.termination.initiator";
        public const string TerminationCascadeId = "vnext.termination.cascade_id";

        /// <summary>
        /// True when the span was parented to its trace lane anchor (see
        /// <c>WorkflowTraceLane</c>), false when it fell back to the ambient/predecessor parent.
        /// Lets a query separate flat-laned traces from legacy ones during a rolling deploy.
        /// </summary>
        public const string TraceLane = "vnext.trace.lane";

        /// <summary>The lane anchor's span id — groups a trace's lanes when it has more than one.</summary>
        public const string TraceLaneAnchor = "vnext.trace.lane.anchor";

        /// <summary>
        /// Set when an anchor was rejected for belonging to a different trace. The span keeps its
        /// predecessor/ambient parent, so a stale or forged anchor cannot teleport it into a
        /// foreign trace.
        /// </summary>
        public const string TraceLaneMismatch = "vnext.trace.lane.mismatch";

        /// <summary>
        /// Span id of the immediate logical predecessor (hop N for hop N+1). Primary causality tag:
        /// the chain can be reconstructed by self-join even in a UI that hides ActivityLinks.
        /// </summary>
        public const string HopPredecessor = "vnext.hop.predecessor";

        /// <summary>
        /// Monotonic ordinal of a hop within its lane. Needed because <c>ChainDepth</c> resets to 0
        /// at subflow resume, long-poll resume, timeout and retry boundaries, so it cannot order a
        /// lane on its own.
        /// </summary>
        public const string LaneSeq = "vnext.lane.seq";

        /// <summary>Chain depth of the transition hop, promoted onto the lane span.</summary>
        public const string ChainDepth = "vnext.chain.depth";

        /// <summary>
        /// Set when the ambient Dapr scheduler-callback span belongs to a different trace from the
        /// business span. The callback is correlated by id tags rather than an ActivityLink so
        /// Elastic does not splice its transport trace into the business waterfall.
        /// </summary>
        public const string DaprCallback = "vnext.dapr.callback";

        /// <summary>Trace id of an originating context retained for searchable correlation.</summary>
        public const string OriginTraceId = "vnext.origin.trace_id";

        /// <summary>Span id of an originating context retained for searchable correlation.</summary>
        public const string OriginSpanId = "vnext.origin.span_id";

        /// <summary>Trace id of the ambient Dapr callback/delivery transport context.</summary>
        public const string DaprCallbackTraceId = "vnext.dapr.callback.trace_id";

        /// <summary>Span id of the ambient Dapr callback/delivery transport context.</summary>
        public const string DaprCallbackSpanId = "vnext.dapr.callback.span_id";

        /// <summary>
        /// Number of script compilations (hits + misses) that ran while this span was current.
        /// Accumulated onto the nearest task span (the span carrying <see cref="TaskKey"/>) so the
        /// compiler cost of a task is queryable without a dedicated compile span.
        /// </summary>
        public const string ScriptCompileCount = "vnext.script.compile.count";

        /// <summary>Number of those compilations that were cache misses (actually compiled).</summary>
        public const string ScriptCompileMissCount = "vnext.script.compile.miss.count";

        /// <summary>Total wall-clock milliseconds spent inside script compilation calls.</summary>
        public const string ScriptCompileTotalMs = "vnext.script.compile.total_ms";

        /// <summary>Continuation mode realized after a hop: Inline (in-process chain) or Enqueue (job).</summary>
        public const string ContinuationMode = "vnext.continuation.mode";

        /// <summary>True when the continuation produced another in-process hop.</summary>
        public const string ContinuationHasNext = "vnext.continuation.has_next";

        /// <summary>Resting status a transition settled the instance into.</summary>
        public const string SettledStatus = "vnext.settle.status";

        /// <summary>
        /// Where <c>Instance.EnrichResponse</c> took the instance it projected: <c>pipeline</c> (the
        /// committed aggregate the execution handed back) or <c>reload</c> (a read-only re-read —
        /// always on the start path, and on a transition whenever the pipeline instance still read
        /// Busy or was not carried).
        /// </summary>
        public const string EnrichSource = "vnext.enrich.source";

        /// <summary>
        /// What the Busy→Active compare-and-set at settlement actually did: <c>flipped</c> (this
        /// hop made the instance Active), <c>lost</c> (the row was no longer Busy — somebody else
        /// settled it), or <c>skipped</c> (the settlement guard did not apply: non-owner, terminal,
        /// Busy-subtype target, open SubFlow correlation). <c>vnext.settle.status</c> alone cannot
        /// tell these apart.
        /// </summary>
        public const string SettleCas = "vnext.settle.cas";

        /// <summary>
        /// Stamped (<c>true</c>) on the span awaiting the relay (the level above's <c>SubFlow.Forward</c>) when an intermediate level of a
        /// SubFlow forward chain returned without its post-commit settlement: an identity-only relay
        /// whose child is still non-terminal, so the parent's blocking correlation is open and the
        /// settle reload could change nothing. Absent on every other settle.
        /// </summary>
        public const string SettleSkipped = "vnext.settle.skipped";

        /// <summary>
        /// How the activation episode ended — see <see cref="ActivationOutcomes"/>. Stamped on
        /// <c>Instance.Activation/{key}</c>.
        /// </summary>
        public const string ActivationOutcome = "vnext.activation.outcome";

        /// <summary>What started the activation episode — see <see cref="ActivationTriggers"/>.</summary>
        public const string ActivationTrigger = "vnext.activation.trigger";

        /// <summary>Number of lane hops the episode spanned (the settling hop's <c>vnext.lane.seq</c>).</summary>
        public const string ActivationHops = "vnext.activation.hops";

        /// <summary>Trigger → rest-point duration in milliseconds, as the client experienced it.</summary>
        public const string ActivationDurationMs = "vnext.activation.duration_ms";

        /// <summary>
        /// True when the episode start was not carried to the settling hop (payload from an older
        /// build, or an entry point that seeded no episode) and the span therefore covers only the
        /// settling hop. Exclude from latency aggregates.
        /// </summary>
        public const string ActivationPartial = "vnext.activation.partial";

        /// <summary>
        /// True when the carried episode start lay in the future of the settling replica's clock;
        /// the span was clamped to zero length rather than reported negative.
        /// </summary>
        public const string ActivationClockSkew = "vnext.activation.clock_skew";

        /// <summary>The transition the episode was triggered with (the first hop's key).</summary>
        public const string ActivationTransitionKey = "vnext.activation.transition.key";

        /// <summary>
        /// On <c>Transition.Settle</c>: true when this settlement closed the activation episode and
        /// an <c>Instance.Activation</c> span will be emitted after commit.
        /// </summary>
        public const string ActivationEmitted = "vnext.activation.emitted";

        /// <summary>On <c>Instance.Create</c>: whether the start request carried attributes, i.e. an initial data version was appended.</summary>
        public const string InstanceDataAppended = "vnext.instance.data.appended";

        /// <summary>On <c>Transition.Intake</c>: the Busy flag the fast-fail projection read.</summary>
        public const string InstanceBusy = "vnext.instance.busy";

        /// <summary>On <c>Transition.Enqueue</c>: which delivery path the enqueue gateway took (<c>Direct</c> or <c>Outbox</c>).</summary>
        public const string EnqueuePath = "vnext.enqueue.path";

        /// <summary>
        /// The execution mode the CALLER requested (from the <c>sync</c> query parameter): <c>SYNC</c>/<c>ASYNC</c>.
        /// vnext#1003. Compare with <see cref="ExecutionEffective"/> to find requests whose definition
        /// overrode the caller (query for <c>requested != effective</c>).
        /// </summary>
        public const string ExecutionRequested = "vnext.execution.requested";

        /// <summary>
        /// The EFFECTIVE execution mode after applying the flow/transition <c>executionType</c> definition
        /// (vnext#1003): <c>SYNC</c>/<c>ASYNC</c>. Equals <see cref="ExecutionRequested"/> unless a
        /// definition overrode the caller's <c>sync</c> query parameter.
        /// </summary>
        public const string ExecutionEffective = "vnext.execution.effective";

        /// <summary>
        /// <c>true</c> when a flow/transition <c>executionType</c> definition overrode the caller's requested
        /// mode (vnext#1003) — the flag to filter on to see "definition said X, caller sent Y".
        /// </summary>
        public const string ExecutionOverridden = "vnext.execution.overridden";

        /// <summary>Number of items in a fan-out batch.</summary>
        public const string FanOutItemCount = "vnext.fanout.item.count";

        /// <summary>Number of fan-out items that succeeded.</summary>
        public const string FanOutSucceededCount = "vnext.fanout.succeeded.count";

        /// <summary>Number of fan-out items that failed.</summary>
        public const string FanOutFailedCount = "vnext.fanout.failed.count";

        /// <summary>True when the batch hit its deadline before every item settled.</summary>
        public const string FanOutTimedOut = "vnext.fanout.timed_out";

        /// <summary>Target domain of a trigger-family task's local (in-process) invocation.</summary>
        public const string TriggerTargetDomain = "vnext.trigger.target.domain";

        /// <summary>Target flow of a trigger-family task's local (in-process) invocation.</summary>
        public const string TriggerTargetFlow = "vnext.trigger.target.flow";

        /// <summary>Target instance of a trigger-family task's local (in-process) invocation.</summary>
        public const string TriggerTargetInstance = "vnext.trigger.target.instance";

        /// <summary>Lifecycle order of a pipeline step span (see LifecycleOrder).</summary>
        public const string StepOrder = "vnext.step.order";

        /// <summary>Flow-control outcome of a pipeline step: continue | stop | skipTo:{order}.</summary>
        public const string StepOutcome = "vnext.step.outcome";

        /// <summary>Distributed status-lock key (vnext:{domain}:{flow}:{id}).</summary>
        public const string LockKey = "vnext.lock.key";

        /// <summary>Whether the single-attempt status-lock acquire succeeded.</summary>
        public const string LockAcquired = "vnext.lock.acquired";

        /// <summary>
        /// A bounded wait gave up early because the caller's <c>LockAcquireWait.KeepWaiting</c> check
        /// said the work was no longer needed (the holder — the other delivery — had committed).
        /// Only ever <c>true</c>; absent on every other acquisition.
        /// </summary>
        public const string LockWaitAbandoned = "vnext.lock.wait_abandoned";

        /// <summary>
        /// Attempts a bounded-wait chain-lock acquire made (1 = first try). Stamped on every
        /// <c>Lock.Acquire</c> of <c>TransitionLockScopeFactory</c>, acquired or not; an attempt count equal
        /// to the configured maximum with <see cref="LockAcquired"/> false is a retry exhaustion.
        /// </summary>
        public const string LockAttempts = "vnext.lock.attempts";

        /// <summary>Lease seconds requested for the status lock.</summary>
        public const string LockLeaseSeconds = "vnext.lock.lease_seconds";

        /// <summary>
        /// Which lock funnel a <c>Lock.Acquire</c>/<c>Lock.Release</c> span belongs to: <c>status</c>
        /// (the short-lease status check-and-set, <c>InstanceStatusLock</c>) or <c>chain</c> (the
        /// auto-chain-budget lock, <c>TransitionLockScopeFactory</c>). Without this tag the two
        /// funnels' spans are indistinguishable by name alone.
        /// </summary>
        public const string LockKind = "vnext.lock.kind";

        /// <summary>What a script span was executing: lockKey | subflowInputMapping | subflowOutputMapping | compilation.</summary>
        public const string ScriptKind = "vnext.script.kind";

        /// <summary>True when the compile was served from the type cache (no Roslyn work).</summary>
        public const string ScriptCacheHit = "vnext.script.cache.hit";

        /// <summary>Number of helper components resolved into a compile's helper set.</summary>
        public const string ScriptHelperCount = "vnext.script.helper.count";

        /// <summary>
        /// Short identity of the compiled script: the evaluator cache key when the caller
        /// precomputed one, else a SHA-256 prefix of the source. Tagged on <c>Script.Compile</c>
        /// only when compilation actually ran (cache miss) — a cache hit never computes or sets
        /// this tag, keeping the hot path allocation-free.
        /// </summary>
        public const string ScriptKey = "vnext.script.key";

        /// <summary>
        /// How many times a transition reused its already-built <c>ScriptContext</c> instead of building
        /// one. Set on the enclosing span. A miss produces the <c>ScriptContext.Build</c> span tree; a hit
        /// produced nothing at all before this counter, so the tree could not distinguish "reused" from
        /// "never needed".
        /// </summary>
        public const string ScriptContextMemoHits = "vnext.script.context.memo.hits";

        /// <summary>
        /// How many times a task execution reused an already-compiled mapping factory. Set on the
        /// enclosing span. On a hit the script engine is never called, so no <c>Script.Compile</c> span
        /// exists — this counter is the only evidence the compile was avoided.
        /// </summary>
        public const string MappingFactoryMemoHits = "vnext.script.mapping.memo.hits";

        /// <summary>SemVer version of the instance-data row being appended.</summary>
        public const string DataVersion = "vnext.data.version";

        /// <summary>Serialized byte size of the instance-data payload being appended.</summary>
        public const string DataSizeBytes = "vnext.data.size_bytes";

        /// <summary>Short CLR name of the event being relayed (e.g. <c>InstanceSubFaultedEvent</c>).</summary>
        public const string EventName = "vnext.event.name";

        /// <summary>Outcome of a subflow-terminal relay attempt: <c>relayed</c> | <c>failed</c> | <c>skipped</c>.</summary>
        public const string RelayOutcome = "vnext.relay.outcome";

        /// <summary>
        /// Routing lane a subflow-terminal relay took: <c>local</c> (same-domain, in-process) or
        /// <c>remote</c> (cross-domain, one Dapr service invocation). Sourced from the same
        /// <c>IRuntimeInfoProvider.IsDomainMatch</c> check the gateway routes by, so the tag can
        /// never disagree with the actual route.
        /// </summary>
        public const string RelayRoute = "vnext.relay.route";

        /// <summary>True when the relayed terminal event's originating chain executed synchronously end-to-end.</summary>
        public const string RelaySync = "vnext.relay.sync";

        /// <summary>Which delivery path produced a subflow settlement: relay (immediate) or inbox (durable backup).</summary>
        public const string DeliveryRole = "vnext.delivery.role";

        /// <summary>Domain whose endpoint is being resolved from service discovery. Set on every Discovery.Resolve span.</summary>
        public const string DiscoveryDomain = "vnext.discovery.domain";

        /// <summary>Endpoint kind requested from service discovery (Url or AppId). Set on every Discovery.Resolve span.</summary>
        public const string DiscoveryEndpointKind = "vnext.discovery.endpoint_kind";

        /// <summary>
        /// Which discovery provider answered: <c>http</c> (registry base URL) or <c>dapr</c>
        /// (convention app-id + Name Resolution). Set on every Discovery.Resolve span — the
        /// primary signal for watching a per-domain rollout, since both providers can be live
        /// at once via <c>ServiceDiscovery:Dapr:DomainOverrides</c>.
        /// </summary>
        public const string DiscoveryProvider = "vnext.discovery.provider";

        /// <summary>
        /// How the endpoint was obtained: <c>convention</c>, <c>registry</c> or <c>cache</c>.
        /// Distinguishes "resolved without touching the network" from a registry round trip.
        /// See <see cref="DiscoveryResolutions"/>.
        /// </summary>
        public const string DiscoveryResolution = "vnext.discovery.resolution";

        /// <summary>
        /// Age, in seconds, of the cached registration a resolution was served from. Present only
        /// when <see cref="DiscoveryResolution"/> is <c>cache</c>.
        /// </summary>
        /// <remarks>
        /// The tag that makes a discovery cache defensible in an incident: it is the only way to
        /// tell a resolution that used a fresh entry from one that used an entry old enough to name
        /// an endpoint that has since moved.
        /// </remarks>
        public const string DiscoveryCacheAgeSeconds = "vnext.discovery.cache.age_seconds";

        /// <summary>Resolved target Dapr app-id. Set only on the dapr provider's spans.</summary>
        public const string DaprAppId = "vnext.dapr.app_id";

        /// <summary>
        /// Which wire an outbound cross-domain call took: <c>dapr</c> or <c>http</c>. Read from the
        /// endpoint kind the discovery provider decided, so it can never disagree with the transport
        /// actually used. Distinct from <see cref="DescentTransport"/>, which describes LOCALITY
        /// (in-process vs not) rather than the wire.
        /// </summary>
        public const string RemoteTransport = "vnext.remote.transport";

        /// <summary>
        /// Host of the resolved endpoint. Bounded by the domain catalogue; the relative path is
        /// deliberately never tagged, because it carries instance ids.
        /// </summary>
        public const string RemoteHost = "vnext.remote.host";

        /// <summary>
        /// Target Kubernetes namespace appended to the app-id for cross-namespace invocation.
        /// Absent when resolution stays in the caller's own namespace.
        /// </summary>
        public const string DaprNamespace = "vnext.dapr.namespace";

        /// <summary>Execution chain id correlating hops within one auto-chain/subflow run.</summary>
        public const string ChainId = "vnext.chain.id";

        /// <summary>Name of the pipeline execution profile resolved for the transition (e.g. Manual, AutoChain).</summary>
        public const string PipelineProfile = "vnext.pipeline.profile";

        /// <summary>Workflow schemas the human-task fan-out visited.</summary>
        public const string HumanTaskSchemasScanned = "vnext.humantask.schemas_scanned";

        /// <summary>Candidate rows the fan-out selected, before authorization filtering.</summary>
        public const string HumanTaskCandidates = "vnext.humantask.candidates";

        /// <summary>Rows that survived authorization and were returned.</summary>
        public const string HumanTaskReturned = "vnext.humantask.returned";

        /// <summary>
        /// Rows dropped for a reason that is not "the caller may not act on it" — an unresolvable
        /// definition or state. A non-zero value means the list is incomplete.
        /// </summary>
        public const string HumanTaskDropped = "vnext.humantask.dropped";

        /// <summary>Whole workflows whose contribution was discarded because the flow would not resolve.</summary>
        public const string HumanTaskWorkflowsDropped = "vnext.humantask.workflows_dropped";

        /// <summary>True when a per-schema limit or the merged cap cut the result.</summary>
        public const string HumanTaskTruncated = "vnext.humantask.truncated";

        /// <summary>Instances resolved by one descent hop — the hop is per (domain, flow), not per instance.</summary>
        public const string HumanTaskHopSize = "vnext.humantask.hop_size";

        /// <summary>Leaves authorized at one level of one flow's descent.</summary>
        public const string HumanTaskLeaves = "vnext.humantask.leaves";

        /// <summary>Roots handed to one flow's descent.</summary>
        public const string HumanTaskRoots = "vnext.humantask.roots";

        /// <summary>Roots whose descent produced a usable leaf.</summary>
        public const string HumanTaskResolved = "vnext.humantask.resolved";

        /// <summary>Rows the caller may act on.</summary>
        public const string HumanTaskAuthorized = "vnext.humantask.authorized";

        /// <summary>Causation id linking a hop to the execution chain that produced it.</summary>
        public const string CausationId = "vnext.causation.id";

        /// <summary>Vendor-neutral messaging message id, following OpenTelemetry semantic conventions.</summary>
        public const string MessagingMessageId = "messaging.message.id";

        /// <summary>Delivery attempt count for a redelivered message or job.</summary>
        public const string DeliveryAttempt = "vnext.delivery.attempt";

        /// <summary>Standard OpenTelemetry error.type attribute.</summary>
        public const string ErrorType = "error.type";

        /// <summary>Standard OpenTelemetry error.code attribute.</summary>
        public const string ErrorCode = "error.code";

        /// <summary>
        /// Set to <c>true</c> on every in-process span above a pipeline failure that faulted the
        /// instance. The request still answers 200 with <c>Status=F</c>, so without it the
        /// transaction reads as a success and the fault is visible only on the child
        /// <c>Instance.Fault</c> span.
        /// </summary>
        public const string InstanceFaulted = "vnext.instance.faulted";

        /// <summary>
        /// Outcome of an admission status flip on an <c>Admission.*</c> span:
        /// <c>marked</c> | <c>already_busy</c> | <c>skipped</c> | <c>lock_conflict</c>. The sync-path
        /// 409 <c>Instance:100031</c> is the <c>already_busy</c> case.
        /// </summary>
        public const string AdmissionOutcome = "vnext.admission.outcome";

        /// <summary>
        /// Outcome on a <c>LongPoll.AckResume</c> span: <c>resumed</c> | <c>not_awaiting</c>
        /// (the other trigger already resumed it) | <c>instance_not_found</c>.
        /// </summary>
        public const string LongPollAckResumeOutcome = "vnext.longpoll.ack_resume.outcome";

        /// <summary>Standard OpenTelemetry db.system.name attribute (SemConv v1.25+).</summary>
        public const string DbSystemName = "db.system.name";

        /// <summary>Standard OpenTelemetry db.operation.name attribute (SemConv v1.25+).</summary>
        public const string DbOperationName = "db.operation.name";

        /// <summary>Standard OpenTelemetry rpc.system attribute.</summary>
        public const string RpcSystem = "rpc.system";

        /// <summary>Standard OpenTelemetry messaging.system attribute.</summary>
        public const string MessagingSystem = "messaging.system";
    }

    /// <summary>
    /// Well-known OpenTelemetry ActivitySource names used across vNext services and libraries.
    /// Centralized to keep instrumentation, tests, and configuration (Telemetry:Tracing:AdditionalSources)
    /// in sync without magic strings.
    /// </summary>
    public static class ActivitySources
    {
        public const string Pipeline = "BBT.Workflow.Pipeline";
        public const string BackgroundJobs = "BBT.Workflow.BackgroundJobs";
        public const string SubFlow = "BBT.Workflow.SubFlow";
        public const string Tasks = "BBT.Workflow.Tasks";
        public const string Cache = "BBT.Workflow.Cache";
        public const string Scripting = "BBT.Workflow.Scripting";
        public const string Authorization = "BBT.Workflow.Authorization";
        public const string InstancesRead = "BBT.Workflow.Instances.Read";
        public const string Functions = "BBT.Workflow.Functions";
        public const string Extensions = "BBT.Workflow.Extensions";
        public const string ExecutionInvokers = "BBT.Workflow.Execution.Invokers";
        public const string Execution = "BBT.Workflow.Execution";
        public const string WorkersInbox = "BBT.Workflow.Workers.Inbox";

        /// <summary>
        /// Cross-domain transport (<c>Remote.Send</c>). Its own source because the family crosses a
        /// network boundary and carries both command and query traffic — folding it into
        /// <c>Pipeline</c> would skew every pipeline duration aggregation built on that name.
        /// </summary>
        public const string Gateway = "BBT.Workflow.Gateway";

        /// <summary>
        /// AI agent model calls (issue #1105): one <c>gen_ai</c> span per provider call, emitted by the
        /// Microsoft.Extensions.AI OpenTelemetry client in the agents module.
        /// </summary>
        public const string Agents = "BBT.Workflow.Agents";

        /// <summary>The <c>Agent.Run/{state}</c> span of an AiAgent state entry (issue #1105).</summary>
        public const string AgentsRun = "BBT.Workflow.Agents.Run";

        /// <summary>
        /// All ActivitySource names registered by the vNext engine.
        /// </summary>
        public static readonly string[] All =
        [
            Pipeline,
            BackgroundJobs,
            SubFlow,
            Tasks,
            Cache,
            Scripting,
            Authorization,
            InstancesRead,
            Functions,
            Extensions,
            ExecutionInvokers,
            Execution,
            WorkersInbox,
            Gateway,
            Agents,
            AgentsRun
        ];

        /// <summary>
        /// Sources a given host deliberately does NOT register, because nothing in that host can
        /// emit them.
        /// <para>
        /// Registration is per-host, not global, and that is the whole reason this map exists: a
        /// guard that asserted "every source in every host" would be asserting a rule the codebase
        /// does not follow, and would have to be silenced the first time it fired — which is worse
        /// than no guard. Registering a source a host cannot emit is not harmful at runtime, but it
        /// sends the next reader hunting for spans that can never appear.
        /// </para>
        /// <para>
        /// Adding a source with no entry here means "every host registers it". That is the safe
        /// default: the failure this guards is a source going dark in ONE host, silently —
        /// <c>StartActivity</c> returns null, the span is never created, and its children flatten
        /// onto the nearest ancestor with no error anywhere.
        /// </para>
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string[]> DeliberatelyUnregistered =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                // The Execution service's own handler span. Only the Execution host runs it; its
                // wildcard entry covers it there.
                [Execution] = ["orchestration", "workers-inbox", "workers-outbox"],

                // EventTraceScope's source; only the Inbox worker consumes events, and its own
                // wildcard covers it there.
                [WorkersInbox] = ["orchestration", "execution", "workers-outbox"],

                // AI agent states run only on the orchestration host (the agents module is referenced
                // nowhere else).
                [Agents] = ["execution", "workers-inbox", "workers-outbox"],
                [AgentsRun] = ["execution", "workers-inbox", "workers-outbox"]
            };
    }

    /// <summary>
    /// Well-known values used to group workflow spans into a compact business view
    /// or the full diagnostic view.
    /// </summary>
    public static class Layers
    {
        public const string Orchestration = "orchestration";
        public const string Execution = "execution";
    }

    public static class SpanCategories
    {
        public const string Business = "business";
        public const string Diagnostic = "diagnostic";
    }

    /// <summary>
    /// Values for <see cref="TagNames.ActivationTrigger"/>: what opened an activation episode.
    /// </summary>
    public static class ActivationTriggers
    {
        /// <summary>Seeded at request entry before the endpoint has classified itself.</summary>
        public const string Http = "http";
        public const string Start = "start";
        public const string Manual = "manual";
        public const string Event = "event";
        public const string Retry = "retry";
        /// <summary>A long-poll acknowledgement resumed the instance.</summary>
        public const string Ack = "ack";
        public const string Scheduled = "scheduled";
        public const string Timeout = "timeout";
        public const string AckTimeout = "ack-timeout";
        /// <summary>A trigger-family task started or advanced another instance.</summary>
        public const string Trigger = "trigger";
        /// <summary>A job hop whose payload carried no episode (older build) — the span is partial.</summary>
        public const string Job = "job";
        /// <summary>A SubProcess child's end woke its parent's fan-in gate (vnext#1259).</summary>
        public const string SubProcessWake = "subprocess-wake";
    }

    /// <summary>
    /// Values for <see cref="TagNames.ActivationOutcome"/>: the rest point an activation episode
    /// reached. Every value is a state a client can observe through the state function.
    /// </summary>
    public static class ActivationOutcomes
    {
        /// <summary>The Busy→Active flip committed — the instance is available.</summary>
        public const string Active = "active";
        public const string Completed = "completed";
        public const string Canceled = "canceled";
        public const string Faulted = "faulted";
        /// <summary>The instance handed off to a SubFlow and rests Busy while the child runs.</summary>
        public const string BusySubflow = "busy.subflow";
        /// <summary>The instance parked Busy at a state whose automatic transitions did not fire.</summary>
        public const string BusyParked = "busy.parked";
        /// <summary>The instance came to rest in a Busy-subtype state, awaiting an external signal.</summary>
        public const string BusySubtype = "busy.subtype";
    }

    /// <summary>
    /// Values for <see cref="TelemetryConstants.TagNames.AuthOutcome"/>.
    /// </summary>
    /// <summary>
    /// Values for <see cref="TelemetryConstants.TagNames.DescentTransport"/>.
    /// </summary>
    public static class DescentTransports
    {
        /// <summary>Same domain: the gateway re-enters the query service in-process.</summary>
        public const string Local = "local";

        /// <summary>
        /// Another domain: the gateway calls out over the network.
        /// <para>
        /// Deliberately stays <c>remote</c> now that the wire may be either plain HTTP or Dapr
        /// service invocation. The attribute describes LOCALITY (in-process vs. not), not the
        /// transport — adding a third <c>dapr</c> value would silently break every dashboard and
        /// query that partitions on <c>local</c> / <c>remote</c>. Which transport carried the
        /// call is available separately as
        /// <see cref="TelemetryConstants.TagNames.DiscoveryProvider"/>.
        /// </para>
        /// </summary>
        public const string Remote = "remote";
    }

    /// <summary>
    /// Values for <see cref="TelemetryConstants.TagNames.DiscoveryResolution"/>.
    /// </summary>
    public static class DiscoveryResolutions
    {
        /// <summary>Derived from the app-id convention — no registry call was made.</summary>
        public const string Convention = "convention";

        /// <summary>Read from the discovery registry over HTTP.</summary>
        public const string Registry = "registry";

        /// <summary>Served from the provider's positive-result cache.</summary>
        public const string Cache = "cache";
    }

    /// <summary>
    /// Values for <see cref="TelemetryConstants.TagNames.DescentFunction"/>.
    /// </summary>
    public static class DescentFunctions
    {
        public const string State = "state";
        public const string Master = "master";
        public const string Schema = "schema";
        public const string View = "view";
        public const string Extensions = "extensions";

        /// <summary>The data function reading the active SubFlow child's data (its extensions and ETag).</summary>
        public const string Data = "data";
        public const string Authorize = "authorize";

        /// <summary>The authorization matrix forward — the sibling of <see cref="Authorize"/>.</summary>
        public const string Matrix = "matrix";

        /// <summary>A long-poll acknowledgement descending the chain to find the level that is waiting.</summary>
        public const string Ack = "ack";
    }

    public static class AuthOutcomes
    {
        /// <summary>The provider returned a non-empty role set.</summary>
        public const string Resolved = "resolved";
        /// <summary>
        /// The provider answered that this caller holds no roles. A valid answer, not a failure —
        /// but a distinct one: it denies every allowlist grant, and a 403 caused by it looks nothing
        /// like a 403 caused by a caller whose roles simply did not match.
        /// </summary>
        public const string Empty = "empty";
        /// <summary>
        /// The provider could not be reached or did not answer usably. The role set resolves to empty
        /// and the request continues; <see cref="TagNames.AuthFailureKind"/> says why.
        /// </summary>
        public const string Failed = "failed";
        /// <summary>
        /// No provider call was made because the request carried a <c>role</c> header: those roles are
        /// the caller's set (2026-09-25 committee decision). Not an error.
        /// </summary>
        public const string Header = "header";
        /// <summary>
        /// No provider call was made: the caller carried neither <c>act_sub</c> nor <c>client_id</c>
        /// (an anonymous or device token), so there was nobody to ask about. Resolves to empty.
        /// </summary>
        public const string Skipped = "skipped";
    }

    /// <summary>
    /// Values for <see cref="TelemetryConstants.TagNames.AuthFailureKind"/>.
    /// </summary>
    public static class AuthFailureKinds
    {
        /// <summary>The provider answered with a non-success HTTP status.</summary>
        public const string HttpStatus = "http_status";
        /// <summary>The call did not complete within the HttpClient timeout.</summary>
        public const string Timeout = "timeout";
        /// <summary>The call failed below HTTP — connection refused, DNS, TLS.</summary>
        public const string Transport = "transport";
        /// <summary>A success status whose body carried no recognizable roles array.</summary>
        public const string Parse = "parse";
    }

    /// <summary>
    /// Values for <see cref="TelemetryConstants.TagNames.AuthEmptyReason"/>.
    /// </summary>
    public static class AuthEmptyReasons
    {
        /// <summary><c>204 No Content</c>.</summary>
        public const string NoContent = "no_content";
        /// <summary>A success status with a blank body.</summary>
        public const string EmptyBody = "empty_body";
        /// <summary>A recognizable roles array with no non-blank entry.</summary>
        public const string EmptyArray = "empty_array";
    }

    /// <summary>
    /// HTTP header names used for cross-domain correlation.
    /// </summary>
    public static class HeaderNames
    {
        /// <summary>
        /// Canonical workflow instance identifier propagated to trusted HTTP dependencies.
        /// </summary>
        public const string WorkflowInstanceId = "X-Workflow-Instance-Id";
        /// <summary>
        /// Canonical business correlation identifier propagated to trusted HTTP dependencies.
        /// </summary>
        public const string CorrelationId = "X-Correlation-Id";
        /// <summary>
        /// Primary subject emitted by the gateway after authentication.
        /// </summary>
        public const string Sub = "sub";
        /// <summary>
        /// Actor subject emitted by the gateway after authentication.
        /// </summary>
        public const string ActSub = "act_sub";
        /// <summary>
        /// Request header carrying the parent instance ID when invoking subflow/subprocess remotely.
        /// </summary>
        public const string ParentInstanceId = "X-Parent-Instance-Id";
        /// <summary>
        /// Descent depth of a built-in function's walk into a subflow, carried across a domain
        /// boundary so a mixed local/remote chain numbers its levels 1,2,3 rather than restarting at
        /// each hop. Absent or unparseable ⇒ 0, so an older peer degrades to the previous behaviour
        /// instead of failing.
        /// </summary>
        public const string SubflowDepth = "X-Subflow-Depth";
        /// <summary>
        /// Request header carrying the root (ancestor) instance ID across the full subflow chain.
        /// Remains constant at A's ID regardless of nesting depth.
        /// </summary>
        public const string RootInstanceId = "X-Root-Instance-Id";
        /// <summary>
        /// Request header carrying the originating request id. Read/generated at the edge by
        /// the gateway and by Aether's correlation middleware; forwarded on every internal hop.
        /// </summary>
        public const string RequestId = "X-Request-Id";
        /// <summary>
        /// Request header carrying the caller's W3C trace id (the 32-hex <c>trace.id</c> of the
        /// ambient <see cref="System.Diagnostics.Activity"/>) as a flat value.
        /// <para>
        /// This is NOT a replacement for <c>traceparent</c>: the runtime already propagates the
        /// full W3C trace context on outbound HTTP, and stamping <c>traceparent</c> by hand would
        /// duplicate the header. This one exists so a dependency can log and query the caller's
        /// <c>trace.id</c> through a plain header enricher, without having to parse traceparent.
        /// </para>
        /// </summary>
        public const string TraceId = "X-Trace-Id";

        /// <summary>
        /// The W3C Trace Context headers. Never copied from a captured request onto an outbound one:
        /// <c>HttpClient</c>'s <c>DiagnosticsHandler</c> injects <c>traceparent</c> fill-if-absent,
        /// so a stale copy taken from the inbound request (or from a persisted job payload) would win
        /// over the live <see cref="System.Diagnostics.Activity"/> and parent the callee to a span that
        /// is not the caller's. The task-invoker path keeps its own, wider list in
        /// <c>HttpTaskInvocation.ReservedTraceHeaders</c> (it also drops the workflow-context headers
        /// the binding must not override); this one is deliberately only the W3C trio, because the
        /// remote app-service path legitimately forwards <c>X-Request-Id</c> and the correlation headers.
        /// </summary>
        public static readonly string[] W3CTraceContext = ["traceparent", "tracestate", "baggage"];

        /// <summary>True for <c>traceparent</c>, <c>tracestate</c> and <c>baggage</c> (case-insensitive).</summary>
        public static bool IsW3CTraceContextHeader(string? headerName) =>
            headerName is not null &&
            Array.Exists(W3CTraceContext, h => h.Equals(headerName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Accepts a constrained actor claim emitted by the gateway authentication chain.
    /// The exact value is retained; unsafe or unexpectedly large values are omitted.
    /// </summary>
    public static bool TryNormalizeIdentityClaim(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(value) || value.Length > 128)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not '_' and not '-')
            {
                return false;
            }
        }

        normalized = value;
        return true;
    }
}

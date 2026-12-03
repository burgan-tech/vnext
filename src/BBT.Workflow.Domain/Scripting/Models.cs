using System.Dynamic;
using System.Text.Json;
using System.Text.Json.Serialization;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting.Caller;
using BBT.Workflow.Scripting.Related;
using BBT.Workflow.Shared.Merging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Scripting;

/// <summary>
/// Represents the response model returned by mapping interfaces for workflow script execution.
/// This model is used to capture data modifications, audit information, and metadata during task processing,
/// subflow operations, and instance data transformations.
/// </summary>
/// <remarks>
/// ScriptResponse serves multiple purposes:
/// <list type="bullet">
/// <item><description>For IMapping: Captures task audit data and provides output data for instance merging</description></item>
/// <item><description>For ISubFlowMapping/ISubProcessMapping: Provides input data for subflow/subprocess creation</description></item>
/// <item><description>For ISubFlowMapping OutputHandler: Transforms completed subflow data for parent instance merging</description></item>
/// </list>
/// </remarks>
public sealed class ScriptResponse
{
    /// <summary>
    /// Unique identifier or key associated with the script response.
    /// Can be used for correlation, caching, or referencing purposes in workflow execution.
    /// </summary>
    /// <value>A string key that identifies this response, or null if no specific identification is needed.</value>
    public string? Key { get; set; }

    /// <summary>
    /// The primary data payload returned by the script execution.
    /// This data will be used differently based on the mapping interface context:
    /// - IMapping InputHandler: Task audit data for logging
    /// - IMapping OutputHandler: Instance data to be merged with current instance
    /// - ISubFlowMapping/ISubProcessMapping: Input parameters for subflow/subprocess creation
    /// - ISubFlowMapping OutputHandler: Transformed data from completed subflow to merge with parent instance
    /// </summary>
    /// <value>Dynamic data object containing the script execution results, or null if no data is produced.</value>
    public dynamic? Data { get; set; }

    /// <summary>
    /// HTTP headers or metadata headers associated with the response.
    /// Useful for passing additional context information, authentication tokens, or custom metadata.
    /// </summary>
    /// <value>Dynamic object containing header information, or null if no headers are needed.</value>
    public dynamic? Headers { get; set; }

    /// <summary>
    /// Optional HTTP status code to apply to the function response.
    /// Allows multi-task output handlers to override the default 200 status (e.g. 400/404/410).
    /// When null, the engine falls back to single-task metadata or the default status code.
    /// </summary>
    /// <value>An HTTP status code, or null to use the default behavior.</value>
    public int? StatusCode { get; set; }

    /// <summary>
    /// Route values or routing parameters associated with the response.
    /// Can be used for workflow routing decisions, URL generation, or parameter passing between workflow components.
    /// </summary>
    /// <value>Dynamic object containing route values, or null if no routing information is provided.</value>
    public dynamic? RouteValues { get; set; }

    /// <summary>
    /// Collection of tags for categorizing, filtering, or marking the response.
    /// Tags can be used for workflow analytics, debugging, conditional processing, or organizational purposes.
    /// </summary>
    /// <value>Array of string tags. Initialize as empty array if no tags are needed.</value>
    public string[] Tags { get; set; } = Array.Empty<string>();
}

/// <summary>
/// Standardized task execution response that provides consistent structure for all task types.
/// This model includes execution status, data, metadata, and error information.
/// </summary>
public sealed class StandardTaskResponse
{
    /// <summary>
    /// The actual response data from the task execution.
    /// </summary>
    public dynamic? Data { get; set; }

    /// <summary>
    /// HTTP status code for HTTP-based tasks (HttpTask, DaprServiceTask).
    /// </summary>
    public int? StatusCode { get; set; }

    /// <summary>
    /// Indicates whether the task execution was successful.
    /// </summary>
    public bool IsSuccess { get; set; } = true;

    /// <summary>
    /// Error message if task execution failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Response headers for HTTP-based tasks.
    /// </summary>
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>
    /// Additional metadata about the task execution.
    /// </summary>
    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>
    /// Task execution duration in milliseconds.
    /// </summary>
    public long? ExecutionDurationMs { get; set; }

    /// <summary>
    /// Task type identifier.
    /// </summary>
    public string? TaskType { get; set; }

    /// <summary>
    /// Raw response body as a string. For SOAP/XML tasks this is the unparsed XML string;
    /// for HTTP tasks it is the raw JSON/text payload. Use <c>ParseXml(Body)</c> in scripts
    /// to convert to an <c>XmlDocument</c>.
    /// </summary>
    public string? Body { get; set; }
}

/// <summary>
/// Represents the original transition request data and headers persisted at transition record creation.
/// Exposed on <see cref="ScriptContext.CurrentTransition"/> so mapping scripts can access the initial
/// request payload regardless of later Body merges from task responses.
/// </summary>
/// <remarks>
/// Header keys are normalized to lowercase for consistent access (e.g. context.CurrentTransition.Header.authorization).
/// </remarks>
public sealed class ScriptTransitionRequest
{
    private readonly Lazy<dynamic?> _data;
    private readonly Lazy<dynamic?> _header;

    /// <summary>
    /// Original transition request body (dynamic, typically ExpandoObject from JSON).
    /// Materialized on first access (B10c) — see the lazy constructor.
    /// </summary>
    public dynamic? Data => _data.Value;

    /// <summary>
    /// Original transition request headers with all keys normalized to lowercase.
    /// Materialized on first access (B10c) — see the lazy constructor.
    /// </summary>
    public dynamic? Header => _header.Value;

    /// <summary>
    /// Creates a new instance with already-materialized data and header.
    /// </summary>
    public ScriptTransitionRequest(dynamic? data, dynamic? header)
    {
        _data = new Lazy<dynamic?>(() => data);
        _header = new Lazy<dynamic?>(() => header);
    }

    /// <summary>
    /// B10c: creates a new instance that defers materializing Data/Header until first accessed.
    /// <see cref="ScriptContextBuilder"/> uses this to avoid parsing the persisted transition
    /// body/header <see cref="JsonElement"/>s into dynamic <c>ExpandoObject</c> graphs on every
    /// <c>ScriptContext</c> build — most builds never read <see cref="ScriptContext.CurrentTransition"/>.
    /// Thread-safe: <see cref="Lazy{T}"/>'s default execution mode ensures a factory runs at most
    /// once even when accessed concurrently from parallel branches sharing this instance.
    /// </summary>
    public ScriptTransitionRequest(Func<dynamic?> dataFactory, Func<dynamic?> headerFactory)
    {
        ArgumentNullException.ThrowIfNull(dataFactory);
        ArgumentNullException.ThrowIfNull(headerFactory);
        _data = new Lazy<dynamic?>(dataFactory);
        _header = new Lazy<dynamic?>(headerFactory);
    }
}

/// <summary>
/// Lightweight projection of incident information exposed to workflow scripts.
/// Provides awareness of active error incidents without exposing the full incident history.
/// </summary>
/// <remarks>
/// Incidents live in their own table and are loaded onto the instance only when
/// <see cref="HasActiveIncident"/> is set (unresolved rows only). <see cref="HasActiveIncident"/> is
/// therefore always exact; <see cref="ActiveIncident"/> is exact whenever the runtime built this
/// context (it loads the unresolved incidents first); <see cref="TotalIncidentCount"/> counts the
/// incidents materialized on the instance — the unresolved ones plus any recorded in the current
/// transition — not the full persisted history. Full history: <c>GET .../instances/{id}/incidents</c>.
/// </remarks>
public sealed class ScriptIncidentInfo
{
    /// <summary>Whether the instance has at least one unresolved incident.</summary>
    public bool HasActiveIncident { get; init; }

    /// <summary>The most recent unresolved incident (null if all resolved).</summary>
    public InstanceIncident? ActiveIncident { get; init; }

    /// <summary>Number of incidents materialized on the instance for this context (see remarks).</summary>
    public int TotalIncidentCount { get; init; }

    /// <summary>
    /// True when the unresolved incidents were loaded onto the instance before this context was built,
    /// i.e. <see cref="ActiveIncident"/> can be trusted. False only for contexts built from an aggregate
    /// that skipped the load.
    /// </summary>
    public bool IncidentsLoaded { get; init; }

    /// <summary>
    /// Projects the incidents loaded on <paramref name="instance"/>. Reads
    /// <see cref="Instance.GetLoadedIncidents"/>, never the EF navigation: a script context always
    /// holds a <see cref="Instance.CreateSnapshot"/>, and a snapshot carries every loaded incident in
    /// its detached list, so the navigation is empty there and <see cref="ActiveIncident"/> would be
    /// null while <see cref="HasActiveIncident"/> says true.
    /// </summary>
    internal static ScriptIncidentInfo From(Instance instance)
    {
        var loaded = instance.GetLoadedIncidents();
        return new ScriptIncidentInfo
        {
            HasActiveIncident = instance.HasActiveIncident,
            ActiveIncident = loaded.LastOrDefault(i => !i.IsResolved),
            TotalIncidentCount = loaded.Count,
            IncidentsLoaded = instance.IncidentsLoaded
        };
    }
}

public class ScriptContext(ILogger<ScriptContext> logger) : IDisposable, IAsyncDisposable
{
    public static readonly JsonSerializerOptions JsonScriptBodyOptions = new()
    {
        Converters = { new ExpandoObjectJsonConverter() },
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private bool _disposed;

    /// <summary>COW branch parts: what the branch has copied for itself on first write.</summary>
    [Flags]
    private enum OwnedParts
    {
        None = 0,
        Body = 1
    }

    /// <summary>
    /// Null ⇒ this context is not a COW branch (root or legacy-built). On a branch it points at
    /// the parent; it is held ONLY for ownership/dispose decisions — there is never a write back
    /// to the parent through it. The dictionaries (TaskResponse/OutputResponse/MetaData/
    /// Definitions) are container-copied at branch creation (values shared by reference), so the
    /// single COW-guarded part is <see cref="Body"/>.
    /// </summary>
    private ScriptContext? _cowParent;

    private OwnedParts _owned;

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            try
            {
                // On a COW branch these are the branch's OWN container copies (made at
                // CreateParallelBranch), so clearing them never touches the parent. The field
                // assignments below only drop this context's references — a shared (not owned)
                // Body object itself is left alone, the parent keeps its reference.
                TaskResponse.Clear();
                OutputResponse.Clear();
                MetaData.Clear();
                Definitions.Clear();

                Body = null;
                Headers = null;
                RouteValues = null;
                CurrentTransition = null;
                HopInput = null;
                Incident = null;
                _transientInput = null;

                // Backing field, not the property: the property getter throws once disposed, and
                // Dispose must stay callable twice. Branch-gated: RelatedInstanceAccessor.ForBranch
                // SHARES the memo with the parent context, so a branch clearing it would evict the
                // parent's memo — only a non-branch context owns (and may clear) it.
                if (_cowParent is null && _related is RelatedInstanceAccessor accessor)
                    accessor.ClearMemo();

                _related = NullRelatedInstanceAccessor.Instance;
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Error clearing collections during disposal");
            }
        }

        _disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Throws ObjectDisposedException if the context has been disposed.
    /// </summary>
    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ScriptContext));
    }

    /// <summary>
    /// Contains the request payload data from workflow transitions or task execution responses,
    /// with all property names automatically converted to camelCase format for consistency.
    /// This dynamic object can hold either the incoming transition request data or the processed
    /// <see cref="StandardTaskResponse"/> data from completed tasks.
    /// </summary>
    /// <value>
    /// A dynamic object containing:
    /// - For transition requests: The payload data sent with the transition (converted to camelCase)
    /// - For task responses: The processed <see cref="StandardTaskResponse"/> containing execution results
    /// - Can be null if no body data is available
    /// 
    /// When containing <see cref="StandardTaskResponse"/> data, includes:
    /// - data: The actual response data from task execution
    /// - statusCode: HTTP status code for HTTP-based tasks
    /// - isSuccess: Boolean indicating execution success
    /// - errorMessage: Error details if task execution failed
    /// - headers: Response headers for HTTP-based tasks
    /// - metadata: Additional execution metadata
    /// - executionDurationMs: Task execution time in milliseconds
    /// - taskType: Task type identifier
    /// </value>
    /// <remarks>
    /// The Body property serves as the primary data container in script contexts. It's automatically
    /// populated with request data during transitions and updated with task results during execution.
    /// All data is processed through JSON serialization with camelCase property naming policy to ensure
    /// consistent naming conventions across the entire workflow execution context.
    /// Use SetBody() or SetStandardResponse() methods to modify this property safely.
    /// </remarks>
    public dynamic? Body { get; private set; }

    /// <summary>
    /// Cancellation signal of the operation this context was built for (the request, transition job or
    /// event delivery). Scripts that do their own I/O — e.g. a database call through a plugin driver —
    /// pass it on so an abandoned operation stops the call instead of leaving it running.
    /// <see cref="CancellationToken.None"/> when the context was built without one.
    /// </summary>
    public CancellationToken CancellationToken { get; private set; }

    /// <summary>
    /// Contains HTTP headers from transition requests with all header keys normalized to lowercase.
    /// This includes both standard HTTP headers and custom application-specific headers.
    /// </summary>
    /// <value>
    /// A dynamic object containing header key-value pairs where:
    /// - All header keys are automatically converted to lowercase for consistency
    /// - Values preserve their original casing and format
    /// - Can be null if no headers are present
    /// </value>
    /// <remarks>
    /// Common headers include authentication tokens, content-type information, correlation IDs,
    /// and custom business headers. The lowercase normalization ensures consistent header access
    /// across different HTTP clients and frameworks.
    /// </remarks>
    public dynamic? Headers { get; private set; }

    /// <summary>
    /// The request headers as they arrived, for the runtime's own reads (the instance-call credential it forwards, the
    /// identity it propagates to a remote task). Never exposed to scripts: <see cref="Headers"/> is the script view and
    /// omits the <c>Workflow:HeaderExposure:Deny</c> names. The same object as <see cref="Headers"/> when nothing is
    /// denied; <c>null</c> falls back to <see cref="Headers"/>.
    /// </summary>
    internal dynamic? TransportHeaders { get; private set; }

    /// <summary>
    /// Contains route values and URL parameters extracted from the transition request.
    /// These values are typically derived from URL path segments and query parameters.
    /// </summary>
    /// <value>
    /// A dynamic object containing routing parameter key-value pairs:
    /// - Path segment values (e.g., /workflow/{workflowId}/instance/{instanceId})
    /// - Query string parameters
    /// - Custom routing values set by the application
    /// - Can be null if no route values are available
    /// </value>
    /// <remarks>
    /// Route values are essential for workflows that need to access URL-based parameters,
    /// such as entity IDs, filter criteria, or navigation context. They provide a way
    /// to pass structured data through the URL routing mechanism.
    /// </remarks>
    public dynamic? RouteValues { get; private set; }

    /// <summary>
    /// Contains query string parameters extracted from the HTTP request.
    /// These values are derived from URL query string parameters.
    /// </summary>
    /// <value>
    /// A dynamic object containing query parameter key-value pairs:
    /// - Query string parameters (e.g., ?filter=value&sort=asc)
    /// - Can be null if no query parameters are available
    /// </value>
    /// <remarks>
    /// Query parameters provide a way to pass filtering, sorting, pagination,
    /// and other request-specific data through the URL query string.
    /// </remarks>
    public dynamic? QueryParameters { get; private set; }

    /// <summary>
    /// The raw inbound external event payload (pub/sub message / input-binding body) made available to
    /// <see cref="IEventMapping"/> during event-driven start/transition. Null outside event-driven executions.
    /// </summary>
    public dynamic? EventPayload { get; private set; }

    /// <summary>
    /// The original, unmodified request body exactly as received (a literal string, NOT camelCased or
    /// re-serialized like <see cref="Body"/>). Intended for signature verification (JWS / mTLS) where the
    /// payload must match the bytes that were signed. Null when no raw body is available for the current
    /// execution (e.g. internal executions with neither an HTTP request nor a job scope).
    /// </summary>
    public string? RawBody { get; private set; }

    /// <summary>
    /// The values the transition declared as <c>transientInput</c> (vnext#1237): request fields used once and never stored.
    /// Readable only in the transition's own data mapping and in the input mappings of its onExecute tasks, during that
    /// hop; everywhere else this is <see cref="TransientInputValues.Empty"/>. <see cref="Body"/>, <see cref="RawBody"/>,
    /// <see cref="CurrentTransition"/> and the <c>input</c> expression variable never hold these fields.
    /// <para>
    /// Whatever a script does with a value (puts it into instance data, a log line, a task URL or header) is the script's
    /// responsibility: the runtime guarantees only its own records. Read it as <c>context.TransientInput.GetString("password")</c>.
    /// </para>
    /// </summary>
    public TransientInputValues TransientInput => _transientInput ?? TransientInputValues.Empty;

    private TransientInputValues? _transientInput;

    /// <summary>Makes <paramref name="values"/> readable through <see cref="TransientInput"/>; null hides them again.</summary>
    internal void BindTransientInput(TransientInputValues? values) => _transientInput = values;

    /// <summary>
    /// The active workflow instance that is currently being processed or executed.
    /// This represents the live instance with its current state, data, and execution history.
    /// </summary>
    /// <value>
    /// An <see cref="Instance"/> object containing:
    /// - Current state information and workflow position
    /// - Instance data accumulated throughout execution
    /// - Execution history and audit trail
    /// - Correlation information and metadata
    /// </value>
    /// <remarks>
    /// The Instance property provides access to the complete workflow instance context,
    /// including its current state, accumulated data, and execution history. This is
    /// essential for making context-aware decisions in mapping implementations.
    /// </remarks>
    public Instance? Instance { get; private set; }

    /// <summary>
    /// Accumulates controlled mutations for <see cref="Instance"/> properties
    /// that scripts are allowed to change (e.g. Stage). Mutations are applied
    /// atomically by <c>ApplyScriptContextChanges</c> after script execution.
    /// </summary>
    public InstanceMutations Mutations { get; } = new();

    /// <summary>
    /// Error boundary incident information for the current instance.
    /// Provides awareness of active incidents so scripts can implement
    /// compensating logic or display error context to users.
    /// </summary>
    /// <value>
    /// A <see cref="ScriptIncidentInfo"/> containing:
    /// - HasActiveIncident: whether any unresolved incident exists
    /// - ActiveIncident: the most recent unresolved incident (with error details)
    /// - TotalIncidentCount: total incidents retained on the instance
    /// Null when no instance is loaded in the script context.
    /// </value>
    public ScriptIncidentInfo? Incident { get; private set; }

    /// <summary>
    /// Access to instances related to <see cref="Instance"/> — one hop up (the parent that started this
    /// instance as a SubFlow/SubProcess) or one hop down (this instance's own correlations).
    /// Nothing is pre-fetched; the first call that needs data performs the read, and results are
    /// memoized until this context is disposed.
    /// </summary>
    /// <remarks>
    /// Reads are unfiltered by design (no query-role check, no x-roles field filtering, no extensions).
    /// Copying a related instance's field into this instance's data therefore makes that field reachable
    /// by any client entitled to read this instance — x-roles protection does not follow the copy, so
    /// copy only the fields you intend to expose. Every cross-domain read is logged
    /// (<c>RelatedInstanceCrossDomainRead</c>, event id 20432) by the infrastructure-layer routed
    /// reader, identifying the target instance being read — not this instance — since the router only
    /// ever sees the target's reference, never the caller's.
    /// Never null: defaults to <see cref="NullRelatedInstanceAccessor"/> when no reader is wired.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    public IRelatedInstanceAccessor Related
    {
        get
        {
            // Deliberately guarded, unlike Body/Incident which merely go null. Those are nullable
            // values; this is an accessor whose contract is "null means no parent". Handing back the
            // null accessor after disposal would answer HasParent == false — a definite claim, not an
            // absence.
            ThrowIfDisposed();
            return _related;
        }
        private set => _related = value;
    }

    private IRelatedInstanceAccessor _related = NullRelatedInstanceAccessor.Instance;

    /// <summary>
    /// The caller's role set as the runtime resolved it (provider <c>default</c> or <c>morph-idm</c>), for
    /// rules that select a schema or a view by role: <c>await context.Caller.HasRoleAsync("x")</c>.
    /// Resolved on the first read only, at most once per request.
    /// </summary>
    /// <remarks>
    /// Available to rule-based selection on a caller's request (transition <c>schemas</c>, function
    /// contract slots, state/transition <c>views</c>). Elsewhere — tasks, automatic rules, timers, event
    /// handlers — <see cref="ICallerAccessor.IsAvailable"/> is false and a read throws
    /// <see cref="CallerRolesUnavailableException"/>. Never null. That includes script (Roslyn) task mappings; a
    /// declarative task mapping (the binding's <c>input</c>/<c>output</c> blocks) reads the hop's caller through its own
    /// <c>user</c> variable (<c>TaskExecutorContext.Caller</c>), never through this property.
    /// </remarks>
    public ICallerAccessor Caller { get; private set; } = NullCallerAccessor.Instance;

    /// <summary>
    /// Exposes <paramref name="caller"/> on this context for one evaluation and restores the previous accessor
    /// on dispose, closing <paramref name="caller"/> when it is a <see cref="CallerAccessor"/>.
    /// </summary>
    /// <remarks>
    /// For contexts shared by several scripts of one hop (the transition pipeline's cached context serves
    /// automatic-transition rules AND the OnEntry/OnExit/OnExecute/ResourceLock task mappings): the caller is
    /// visible to the rule being evaluated only, never to the task mappings that reuse the context.
    /// Internal so a script cannot swap in an accessor of its own.
    /// </remarks>
    internal IDisposable ExposeCaller(ICallerAccessor caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var previous = Caller;
        Caller = caller;
        return new CallerExposure(this, previous, caller);
    }

    private sealed class CallerExposure(ScriptContext owner, ICallerAccessor previous, ICallerAccessor exposed)
        : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            (exposed as CallerAccessor)?.Close();
            owner.Caller = previous;
        }
    }

    /// <summary>
    /// The exception of a script that failed on this context, kept for the incident's stack trace
    /// (vnext#1268). The <c>Error</c> the failure is reported as cannot carry it: its detail is written
    /// into HTTP error bodies. Whoever ran the script takes it with <see cref="TakeFailureCause"/>
    /// right after the run, so it never outlives that run. Internal so a script cannot see it, and not
    /// copied by <see cref="CreateParallelBranch"/>: each branch keeps its own.
    /// </summary>
    internal Exception? FailureCause { get; set; }

    /// <summary>Returns <see cref="FailureCause"/> and clears it.</summary>
    internal Exception? TakeFailureCause()
    {
        var cause = FailureCause;
        FailureCause = null;
        return cause;
    }

    /// <summary>
    /// The workflow definition that describes the structure, states, transitions, and tasks
    /// for the current workflow execution context.
    /// </summary>
    /// <value>
    /// A <see cref="Definitions.Workflow"/> object containing:
    /// - Workflow structure and state definitions
    /// - Available transitions and their conditions
    /// - Task definitions and configurations
    /// - Workflow metadata and properties
    /// </value>
    /// <remarks>
    /// The Workflow property provides access to the complete workflow blueprint,
    /// enabling mapping implementations to understand the workflow structure,
    /// available transitions, and task configurations for informed decision making.
    /// </remarks>
    public Definitions.Workflow? Workflow { get; private set; }

    /// <summary>
    /// Provides runtime information and services for the current execution context,
    /// including environment details, configuration, and operational capabilities.
    /// </summary>
    /// <value>
    /// An <see cref="IRuntimeInfoProvider"/> interface providing:
    /// - Current execution environment information
    /// - Runtime configuration and settings
    /// - Service discovery and dependency access
    /// - Operational context and capabilities
    /// </value>
    /// <remarks>
    /// The Runtime property enables mapping implementations to access environment-specific
    /// information, configuration settings, and runtime services needed for context-aware
    /// processing and integration with external systems.
    /// </remarks>
    public IRuntimeInfoProvider Runtime { get; private set; }

    /// <summary>
    /// The current transition being processed, containing information about the state change,
    /// triggers, conditions, and associated tasks.
    /// </summary>
    /// <value>
    /// A <see cref="Transition"/> object containing:
    /// - Source and target state information
    /// - Transition triggers and conditions
    /// - Associated tasks and their configurations
    /// - Transition metadata and properties
    /// </value>
    /// <remarks>
    /// The Transition property provides detailed information about the current state change
    /// being executed, including its configuration, conditions, and associated tasks.
    /// This is particularly useful for transition-specific logic and task processing.
    /// </remarks>
    public Transition Transition { get; private set; }

    /// <summary>
    /// The original transition request data and headers that initiated this transition.
    /// Populated from the persisted <see cref="Instances.InstanceTransition"/> when ScriptContext is built
    /// during the transition pipeline (OnExecute, OnExit, OnEntry). Null when no transition record exists
    /// (e.g. initial creation, queries, scheduled/auto transitions).
    /// </summary>
    /// <value>
    /// - Data: Original request body (dynamic)
    /// - Header: Original request headers with lowercase keys (dynamic)
    /// - Null when ScriptContext is built outside transition task steps
    /// </value>
    public ScriptTransitionRequest? CurrentTransition { get; private set; }

    /// <summary>
    /// The raw request payload that triggered the current hop — the value declarative expressions read as
    /// <c>input</c>. Fixed for the whole hop: the pipeline binds it once (<see cref="BindHopInput"/>, through
    /// <c>TransitionExecutionContext.GetOrBuildScriptContextAsync</c> or the builder's <c>WithHopInputAsync</c>), and
    /// every step's expressions read the same value. <c>null</c> on hops with no request payload (timer, automatic
    /// continuation, SubFlow resume) and on read paths. Not <see cref="Body"/>, which task responses merge into.
    /// Internal: C# scripts keep <see cref="CurrentTransition"/> and <see cref="Body"/>; this only backs <c>input</c>.
    /// </summary>
    internal object? HopInput { get; private set; }

    /// <summary>
    /// True once a hop input was bound (<see cref="BindHopInput"/>), even when it is <c>null</c>. A context built
    /// outside any hop leaves it false, and <c>input</c> then falls back to <see cref="CurrentTransition"/>'s data.
    /// </summary>
    internal bool HasHopInput { get; private set; }

    /// <summary>Binds the hop's raw request payload (see <see cref="HopInput"/>); <c>null</c> is a valid value.</summary>
    internal void BindHopInput(object? hopInput)
    {
        HopInput = hopInput;
        HasHopInput = true;
    }

    /// <summary>
    /// Contains workflow and component definitions available in the current execution context.
    /// This includes reusable definitions, templates, and configuration objects.
    /// </summary>
    /// <value>
    /// A dictionary containing definition key-value pairs where:
    /// - Keys are definition identifiers or names
    /// - Values are definition objects or configuration data
    /// - Provides access to reusable workflow components and templates
    /// </value>
    /// <remarks>
    /// The Definitions property enables access to shared workflow components, templates,
    /// and configuration objects that can be reused across different workflow instances
    /// and execution contexts.
    /// </remarks>
    public Dictionary<string, dynamic> Definitions { get; private set; } = new();

    /// <summary>
    /// Contains the execution results and responses from completed workflow tasks,
    /// with task keys converted to follow variable naming standards and values containing
    /// <see cref="ScriptResponse"/> objects as data payload.
    /// This collection is populated as tasks complete and is used by output handlers
    /// to process and transform task results.
    /// </summary>
    /// <value>
    /// A dictionary containing task response data where:
    /// - Keys are task identifiers converted to proper variable naming standards (camelCase, alphanumeric)
    /// - Values are <see cref="ScriptResponse"/> objects containing:
    ///   * Key: Unique identifier for the task response
    ///   * Data: The actual task execution results and response data
    ///   * Headers: HTTP headers or metadata headers from task execution
    ///   * RouteValues: Routing parameters or configuration values
    ///   * Tags: Categorization tags for monitoring and auditing
    /// - Updated automatically as tasks complete execution
    /// - Can contain null values for tasks that produce no output
    /// </value>
    /// <remarks>
    /// The TaskResponse collection is essential for output handlers in IMapping implementations,
    /// providing access to task execution results that need to be processed, transformed,
    /// and integrated into the workflow instance data. Task keys are normalized to ensure
    /// consistent variable naming conventions, making them safe to use in script contexts
    /// and dynamic property access scenarios.
    /// </remarks>
    public Dictionary<string, dynamic?> TaskResponse { get; private set; } = new();

    public Dictionary<string, dynamic?> OutputResponse { get; private set; } = new();

    /// <summary>
    /// Contains execution metadata, performance metrics, and contextual information
    /// about the current task, transition, or workflow execution.
    /// </summary>
    /// <value>
    /// A dictionary containing metadata key-value pairs such as:
    /// - Execution timing and performance metrics
    /// - Processing context and environment information
    /// - Audit and tracking data
    /// - Custom metadata set by mapping implementations
    /// </value>
    /// <remarks>
    /// The MetaData collection provides a flexible way to store and access execution
    /// context information, performance metrics, and custom data that supports
    /// monitoring, auditing, and debugging of workflow executions.
    /// </remarks>
    public Dictionary<string, dynamic> MetaData { get; private set; } = new();

    /// <summary>
    /// Sets the body of the script context. This method is thread-safe and can be used
    /// for context synchronization in distributed scenarios.
    /// </summary>
    /// <param name="body">The new body content.</param>
    public void SetBody(object? body)
    {
        ThrowIfDisposed();
        MergeToBody(body, JsonSerializerConstants.JsonOptions);
    }

    /// <summary>
    /// Re-bases the frozen <see cref="Instance"/> snapshot onto the supplied live instance.
    /// Used after a state change within the same transition so that downstream steps
    /// (e.g. OnEntry tasks and state-level error boundary resolution) observe the new
    /// <c>CurrentState</c> instead of the stale snapshot captured before the change.
    /// Mirrors <c>Builder.SetInstance</c>: takes a fresh snapshot and recomputes the
    /// <see cref="Incident"/> projection. Accumulated <see cref="TaskResponse"/>,
    /// <see cref="OutputResponse"/> and <see cref="MetaData"/> are intentionally preserved.
    /// </summary>
    /// <param name="instance">The live instance whose current state should be reflected.</param>
    public void RefreshInstance(Instance instance)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(instance);

        using var activity = ScriptContextActivity.Start("ScriptContext.RefreshInstance");
        ScriptContextActivity.TagInstanceShape(activity, instance);
        var snapshot = instance.CreateSnapshot();
        // The live instance carries no decryptor; keep the one the builder bound to the snapshot being replaced.
        Instance?.CopyDecryptionTo(snapshot);
        Instance = snapshot;
        Incident = ScriptIncidentInfo.From(snapshot);
    }

    /// <summary>
    /// Sets the standardized response body for the script context.
    /// </summary>
    /// <param name="response">The standardized task response.</param>
    /// <param name="taskKey">The standardized task variable name.</param>
    public void SetStandardResponse(StandardTaskResponse response, string? taskKey = null)
    {
        ThrowIfDisposed();
        var value = MergeToBody(response, JsonScriptBodyOptions);
        if (!string.IsNullOrWhiteSpace(taskKey) && value != null)
        {
            // The merge above aliases this tree into Body (a null Body IS it; a non-null Body
            // absorbs its subtrees by reference), and ExpandoObjectMergeStrategy mutates its merge
            // target in place — so a slot sharing that structure is rewritten by the NEXT task's
            // merge, and every slot ends up carrying the last task's payload (the two-tasks-in-one-
            // function collision). The slot must own an isolated copy, in both directions: later
            // Body merges cannot reach it, and a script mutating it cannot write through into Body.
            TaskResponse[taskKey!] = DynamicCloner.DeepClone(value);
        }
    }

    /// <summary>
    /// Sets the output response data directly without merging to Body.
    /// If <paramref name="taskKey"/> is null or whitespace, the method has no effect.
    /// </summary>
    /// <param name="output">The output data.</param>
    /// <param name="taskKey">The standardized task variable name. If null or whitespace, no action is taken.</param>
    public void SetOutputResponse(object? output, string? taskKey = null)
    {
        ThrowIfDisposed();

        // Only set output if taskKey is provided
        if (!string.IsNullOrWhiteSpace(taskKey))
        {
            var value = ToDynamic(output, JsonScriptBodyOptions);
            if (value != null)
            {
                OutputResponse[taskKey] = value;
            }
        }
    }

    /// <summary>
    /// Converts an object to dynamic without merging to Body.
    /// Avoids double serialization when data doesn't need to be merged.
    /// </summary>
    /// <param name="content">The content to convert.</param>
    /// <param name="jsonOptions">The JSON serialization options to use.</param>
    /// <returns>The dynamic representation of the content, or null if content is null.</returns>
    private static dynamic? ToDynamic(object? content, JsonSerializerOptions jsonOptions)
    {
        if (content == null)
        {
            return null;
        }

        // SerializeToElement instead of Serialize + Parse: same tree, minus a full string
        // allocation and a re-parse per response/output/body write.
        var element = JsonSerializer.SerializeToElement(content, jsonOptions);
        return element.ToDynamic();
    }

    /// <summary>
    /// Merges the provided object into the existing Body using the specified JSON options.
    /// If Body is null, it initializes it with the new content.
    /// Supports both JSON objects and JSON arrays with full merge capabilities.
    /// </summary>
    /// <param name="content">The content to merge into Body.</param>
    /// <param name="jsonOptions">The JSON serialization options to use.</param>
    private dynamic? MergeToBody(object? content, JsonSerializerOptions jsonOptions)
    {
        using var activity = ScriptContextActivity.Start("ScriptContext.MergeBody");
        activity?.SetTag("vnext.script.context.body_had_value", Body is not null);
        activity?.SetTag("vnext.script.context.content_shape", content switch
        {
            null => "null",
            ExpandoObject => "expando",
            List<object?> => "list",
            JsonElement => "json-element",
            _ => "object"
        });

        // If the content is already ToDynamic-shaped (Expando/List/leaf) the serialize+parse
        // round-trip adds nothing — but it must NEVER be aliased into Body either: the input may
        // be the memoized Instance.Data tree, and ExpandoObjectMergeStrategy mutates its merge
        // target in place, so an alias would corrupt instance data. A structural clone gives the
        // round-trip's isolation without its cost (B10d, the safe variant): later mutations of
        // the source never reach Body, and Body merges never reach the source.
        var newValue = content is ExpandoObject or List<object?>
            ? DynamicCloner.DeepClone(content)
            : ToDynamic(content, jsonOptions);

        if (newValue == null)
        {
            return null;
        }

        // COW branch: the first Body write copies the parent-shared tree so the in-place merge
        // below stays private to this branch.
        EnsureBodyOwned();

        // Use ObjectMerger for all merge operations - handles arrays, objects, and mixed types
        Body = ObjectMerger.MergeValues(Body, newValue);
        return newValue;
    }

    /// <summary>
    /// Copy-on-write guard for <see cref="Body"/>: on a branch whose Body is still the
    /// parent-shared reference, replaces it with a structural deep clone before the first write.
    /// No-op on non-branch contexts and on branches that already own their Body.
    /// </summary>
    private void EnsureBodyOwned()
    {
        if (_cowParent is null || _owned.HasFlag(OwnedParts.Body))
            return;

        using var activity = ScriptContextActivity.Start("ScriptContext.CloneBranchBody");
        Body = DynamicCloner.DeepClone(Body);
        _owned |= OwnedParts.Body;
    }

    /// <summary>
    /// Creates a private execution copy for a parallel task branch, copy-on-write style (B6):
    /// <see cref="Body"/> is SHARED by reference until the branch's first Body write copies it
    /// (<see cref="EnsureBodyOwned"/> inside the MergeToBody funnel); the response dictionaries
    /// are container-copied (branch adds/overwrites stay private) with their VALUES shared by
    /// reference — an accepted visibility trade-off recorded in vnext-meta migrations: in-place
    /// mutation of a pre-existing response value inside a branch is visible to the parent.
    /// Concurrent mappings still never write into a parent-shared structure.
    /// </summary>
    public ScriptContext CreateParallelBranch()
    {
        ThrowIfDisposed();

        using var activity = ScriptContextActivity.Start("ScriptContext.CreateParallelBranch");
        ScriptContextActivity.TagInstanceShape(activity, Instance);
        activity?.SetTag("vnext.script.context.has_body", Body is not null);

        var branchHeaders = CloneTransportMetadata(Headers);
        var branch = new ScriptContext(logger)
        {
            // Shared until first write — MergeToBody's EnsureBodyOwned copies it on the branch.
            Body = Body,
            // Headers/RouteValues/QueryParameters are transport metadata, NOT user payload — they
            // are cloned type-preservingly, deliberately not through CloneDynamic. See
            // CloneTransportMetadata for why collapsing these back into CloneDynamic breaks scripts.
            Headers = branchHeaders,
            TransportHeaders = TransportHeaders is null || ReferenceEquals(TransportHeaders, Headers)
                ? branchHeaders
                : CloneTransportMetadata(TransportHeaders),
            RouteValues = CloneTransportMetadata(RouteValues),
            QueryParameters = CloneTransportMetadata(QueryParameters),
            // Read-only for mappings (no writer funnel besides the Builder) — safe to share.
            EventPayload = EventPayload,
            RawBody = RawBody,
            Instance = Instance?.CreateSnapshot(),
            Workflow = Workflow,
            Runtime = Runtime,
            Transition = Transition,
            CurrentTransition = CurrentTransition,
            HopInput = HopInput,
            HasHopInput = HasHopInput,
            _transientInput = _transientInput,
            CancellationToken = CancellationToken,
            // Container copies, values shared; ComparerOf keeps a non-default key comparer alive
            // (today these are plain default-comparer dictionaries — behavior unchanged).
            Definitions = new Dictionary<string, dynamic>(Definitions, ComparerOf(Definitions)),
            TaskResponse = new Dictionary<string, dynamic?>(TaskResponse, ComparerOf(TaskResponse)),
            OutputResponse = new Dictionary<string, dynamic?>(OutputResponse, ComparerOf(OutputResponse)),
            MetaData = new Dictionary<string, dynamic>(MetaData, ComparerOf(MetaData)),
            _cowParent = this,
            _owned = OwnedParts.None
        };

        if (branch.Instance != null)
        {
            branch.Incident = ScriptIncidentInfo.From(branch.Instance);
        }

        if (Mutations.HasStageChange)
            branch.Mutations.SetStage(Mutations.Stage);

        // A real accessor is bound to a specific instance, so a branch without one must not inherit
        // it — that would answer the branch's questions from the coordinator's instance.
        if (Related is RelatedInstanceAccessor branchSource && branch.Instance != null)
            branch.Related = branchSource.ForBranch(branch.Instance);
        else if (Related is RelatedInstanceAccessor && branch.Instance == null)
            branch.Related = NullRelatedInstanceAccessor.Instance;
        else
            branch.Related = Related;

        // The caller is the request's, not the branch's: branches share it (and its resolution).
        branch.Caller = Caller;

        return branch;
    }

    /// <summary>
    /// A <see cref="CreateParallelBranch"/> whose <see cref="Transition"/> is retargeted to the
    /// supplied transition. Exists for callers that evaluate several transition-scoped scripts
    /// against ONE built context (e.g. a state's scheduled-transition timers): the expensive
    /// context build happens once and each evaluation gets a cheap copy-on-write branch that sees
    /// its own transition. Same COW semantics as the parallel branch it wraps.
    /// </summary>
    public ScriptContext CreateBranchFor(Transition transition)
    {
        var branch = CreateParallelBranch();
        branch.Transition = transition;
        return branch;
    }

    /// <summary>
    /// Merges one completed parallel branch — a round of one. See <see cref="MergeParallelBranches"/>.
    /// Calling this once per branch is NOT a round merge: sibling branches merged one call at a time
    /// cannot detect each other's conflicting writes. Merge siblings together with
    /// <see cref="MergeParallelBranches"/>.
    /// </summary>
    public void MergeParallelBranch(ScriptContext branch)
    {
        ArgumentNullException.ThrowIfNull(branch);
        MergeParallelBranches([branch]);
    }

    /// <summary>
    /// Deterministically merges the completed branches of ONE parallel round, in list order (the
    /// coordinator passes task definition order). Every branch must have been created by
    /// <see cref="CreateParallelBranch"/> from this context, with this context left untouched until
    /// the merge.
    /// <para>
    /// A slot (TaskResponse / OutputResponse / MetaData key) counts as written by a branch when the
    /// branch added it or replaced its value. Branches container-copy these dictionaries with the
    /// values shared by reference, so an inherited slot the branch never touched is the very same
    /// reference and is skipped. A written slot overwrites this context's value, as a sequential run
    /// would; only two branches of the same round writing one slot with non-equivalent payloads is a
    /// conflict. An in-place mutation of an inherited value inside a branch is not detected — the same
    /// visibility trade-off <see cref="CreateParallelBranch"/> documents.
    /// </para>
    /// </summary>
    public void MergeParallelBranches(IReadOnlyList<ScriptContext> branches)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(branches);

        // Pass 1, against the untouched pre-round state: collect each branch's writes and reject
        // two branches writing one slot differently. Slot conflicts are detected before any write is
        // applied; a Stage mutation conflict is checked afterwards, per branch.
        var taskWrites = CollectRoundWrites(TaskResponse, branches, static b => b.TaskResponse, "output");
        var outputWrites = CollectRoundWrites(OutputResponse, branches, static b => b.OutputResponse, "output");
        var metadataWrites = CollectRoundWrites(MetaData!, branches, static b => b.MetaData!, "metadata");

        // Pass 2: apply in branch order.
        foreach (var (key, value) in taskWrites)
        {
            var cloned = CloneDynamic(value);
            TaskResponse[key] = cloned;
            SetBody(cloned);
        }

        foreach (var (key, value) in outputWrites)
            OutputResponse[key] = CloneDynamic(value);

        foreach (var (key, value) in metadataWrites)
            MetaData[key] = CloneDynamic(value);

        foreach (var branch in branches)
        {
            if (branch.Mutations.HasStageChange)
            {
                if (Mutations.HasStageChange && !string.Equals(Mutations.Stage, branch.Mutations.Stage, StringComparison.Ordinal))
                    throw new InvalidOperationException("Parallel tasks produced conflicting instance Stage mutations.");
                Mutations.SetStage(branch.Mutations.Stage);
            }

            // The branch's task outputs were persisted IMMEDIATELY by the InstanceData write
            // service (row identity computed under the row lock); nothing is re-appended here.
            // Only sync this context's snapshot with the branch's freshest persisted row so
            // later tasks and rules read the merged content.
            var branchData = branch.Instance?.LatestData;
            if (Instance != null && branchData != null && branchData.Id != Instance.LatestData?.Id
                && InstanceDataVersionComparer.CompareVersionStrings(
                    branchData.Version, Instance.LatestData?.Version ?? string.Empty) >= 0)
            {
                Instance.AcceptPersistedData(branchData.CreateSnapshot());
            }
        }
    }

    /// <summary>
    /// The slots the round's branches wrote, first writer per slot, in branch order. An entry whose
    /// value is the same reference as <paramref name="current"/>'s is inherited and untouched.
    /// </summary>
    private static List<KeyValuePair<string, dynamic?>> CollectRoundWrites(
        Dictionary<string, dynamic?> current,
        IReadOnlyList<ScriptContext> branches,
        Func<ScriptContext, Dictionary<string, dynamic?>> slotsOf,
        string kind)
    {
        var writes = new List<KeyValuePair<string, dynamic?>>();
        var firstWrite = new Dictionary<string, dynamic?>(current.Comparer);

        foreach (var branch in branches)
        {
            foreach (var (key, value) in slotsOf(branch))
            {
                if (current.TryGetValue(key, out var inherited) && ReferenceEquals(inherited, value))
                    continue;

                if (firstWrite.TryGetValue(key, out var earlier))
                {
                    if (!JsonEquivalent(earlier, value))
                        throw new InvalidOperationException($"Parallel tasks produced conflicting {kind} for key '{key}'.");
                    continue;
                }

                firstWrite[key] = value;
                writes.Add(new KeyValuePair<string, dynamic?>(key, value));
            }
        }

        return writes;
    }

    /// <summary>
    /// Clones a dynamic value for isolation. ToDynamic-shaped graphs (Expando/List) take the
    /// structural <see cref="DynamicCloner"/> path — no JSON round-trip; anything else (anonymous
    /// objects, POCOs, dictionaries) keeps the legacy serialize+parse so the result still lands in
    /// the member-accessible camelCased expando shape scripts expect.
    /// </summary>
    private static dynamic? CloneDynamic(object? value) => value switch
    {
        null => null,
        ExpandoObject or List<object?> => DynamicCloner.DeepClone(value),
        _ => ToDynamic(value, JsonScriptBodyOptions)
    };

    /// <summary>
    /// Clones <see cref="Headers"/> / <see cref="RouteValues"/> / <see cref="QueryParameters"/> for a
    /// parallel branch while PRESERVING the source's runtime type (and, for dictionaries, its key
    /// comparer). Falls back to <see cref="CloneDynamic"/> for anything that is not a string-keyed
    /// dictionary.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is deliberately NOT <see cref="CloneDynamic"/>, and must not be "simplified" back into it.
    /// These three properties are declared <c>dynamic?</c> but in production carry a real
    /// <c>Dictionary&lt;string, string&gt;</c>. <c>CloneDynamic</c> is a JSON round-trip, which turns
    /// that into an <c>ExpandoObject</c> — and <c>ExpandoObject</c> implements <c>ContainsKey</c> only
    /// as an EXPLICIT <c>IDictionary&lt;string, object&gt;</c> member, which the C# runtime binder
    /// cannot see. The pervasive domain-mapping idiom
    /// <c>if (context.Headers.ContainsKey("clientid"))</c> therefore throws
    /// <c>Microsoft.CSharp.RuntimeBinder.RuntimeBinderException</c> on a branch context while binding
    /// fine on the serial path — a failure mode that stayed invisible until fan-out and
    /// <c>TaskCoordinator</c>'s same-order parallel group started running mappings on branches.
    /// </para>
    /// <para>
    /// The comparer is carried over on purpose: header lookups are case-insensitive by contract, and a
    /// clone that silently downgraded to the ordinal default would make <c>Accept-Language</c> stop
    /// resolving <c>accept-language</c>.
    /// </para>
    /// <para>
    /// <see cref="Body"/> and <see cref="EventPayload"/> are genuine dynamic user payloads and keep
    /// <see cref="CloneDynamic"/> — scripts reach into them by member access, which needs the
    /// <c>ExpandoObject</c> shape. Same reason a dynamic source (anonymous object, <c>ExpandoObject</c>,
    /// JSON) still falls through to <see cref="CloneDynamic"/> here: shape preservation cuts both ways.
    /// </para>
    /// </remarks>
    private static dynamic? CloneTransportMetadata(object? value) => value switch
    {
        null => null,
        // A dynamic provider (ExpandoObject and friends) is read by member access, so keep it on the
        // round-trip that reproduces that shape rather than flattening it into a Dictionary.
        IDynamicMetaObjectProvider => CloneDynamic(value),
        IDictionary<string, string> stringMap =>
            new Dictionary<string, string>(stringMap, ComparerOf(stringMap)),
        IDictionary<string, object?> objectMap =>
            new Dictionary<string, object?>(objectMap, ComparerOf(objectMap)),
        _ => CloneDynamic(value)
    };

    /// <summary>
    /// Recovers the key comparer of a string-keyed dictionary so a clone keeps the source's
    /// case sensitivity; anything that does not expose one gets the framework default.
    /// </summary>
    private static IEqualityComparer<string> ComparerOf<TValue>(IDictionary<string, TValue> source) =>
        source is Dictionary<string, TValue> concrete
            ? concrete.Comparer
            : EqualityComparer<string>.Default;

    /// <summary>
    /// B7: when both sides are already parsed <see cref="JsonElement"/> (the common case for task
    /// response/output/metadata values, which flow through <see cref="JsonData.JsonElement"/>),
    /// compares them structurally via <see cref="JsonElement.DeepEquals"/> instead of serializing
    /// both sides to strings. Expando/POCO inputs stay on the legacy serialize-and-compare path:
    /// converting them to <see cref="JsonElement"/> first would cost two SerializeToElement calls,
    /// which is not cheaper than the two Serialize calls it would replace.
    /// </summary>
    private static bool JsonEquivalent(object? left, object? right)
    {
        if (left is JsonElement le && right is JsonElement re)
            return JsonElement.DeepEquals(le, re);

        return JsonSerializer.Serialize(left, JsonScriptBodyOptions) ==
               JsonSerializer.Serialize(right, JsonScriptBodyOptions);
    }

    public sealed class Builder(ILogger<ScriptContext> logger)
    {
        private readonly ScriptContext _context = new(logger);

        public Builder SetBody(object? body)
        {
            _context.SetBody(body);
            return this;
        }

        public Builder SetHeaders(object? headers)
        {
            _context.Headers = headers;
            _context.TransportHeaders = headers;
            return this;
        }

        /// <summary>
        /// Sets the headers as they arrived when the script view (<see cref="SetHeaders"/>) was reduced. Call after
        /// <see cref="SetHeaders"/>, which resets both to the same object.
        /// </summary>
        public Builder SetTransportHeaders(object? headers)
        {
            _context.TransportHeaders = headers;
            return this;
        }

        public Builder SetRouteValues(object? routeValues)
        {
            _context.RouteValues = routeValues;
            return this;
        }

        public Builder SetQueryParameters(object? queryParameters)
        {
            _context.QueryParameters = queryParameters;
            return this;
        }

        /// <summary>
        /// Sets the raw inbound event payload consumed by <see cref="IEventMapping"/>.
        /// </summary>
        public Builder SetEventPayload(object? eventPayload)
        {
            _context.EventPayload = eventPayload;
            return this;
        }

        /// <summary>
        /// Sets the original raw request body (literal string, no re-serialization) for signature verification.
        /// </summary>
        public Builder SetRawBody(string? rawBody)
        {
            _context.RawBody = rawBody;
            return this;
        }

        public Builder SetWorkflow(Definitions.Workflow workflow)
        {
            _context.Workflow = workflow;
            return this;
        }

        public Builder SetInstance(Instance instance)
        {
            _context.Instance = instance;
            _context.Incident = ScriptIncidentInfo.From(instance);
            return this;
        }

        /// <summary>
        /// Sets the related-instance accessor. When omitted, the context uses
        /// <see cref="NullRelatedInstanceAccessor"/> and reports no parent and no correlations.
        /// </summary>
        public Builder SetRelated(IRelatedInstanceAccessor? related)
        {
            if (related != null)
                _context.Related = related;

            return this;
        }

        /// <summary>
        /// Sets the caller accessor. When omitted, the context uses <see cref="NullCallerAccessor"/>.
        /// </summary>
        public Builder SetCaller(ICallerAccessor? caller)
        {
            if (caller != null)
                _context.Caller = caller;

            return this;
        }

        public Builder SetTransition(Transition? transition)
        {
            if (transition != null)
            {
                _context.Transition = transition;
            }

            return this;
        }

        public Builder SetRuntime(IRuntimeInfoProvider runtime)
        {
            _context.Runtime = runtime;
            return this;
        }

        public Builder SetDefinitions(Dictionary<string, object> definitions)
        {
            _context.Definitions = definitions;
            return this;
        }

        public Builder SetTaskResponse(Dictionary<string, object?> taskResponse)
        {
            _context.TaskResponse = taskResponse;
            return this;
        }

        public Builder SetOutputResponse(Dictionary<string, object?> outputResponse)
        {
            _context.OutputResponse = outputResponse;
            return this;
        }

        public Builder SetMetadata(Dictionary<string, object> metadata)
        {
            _context.MetaData = metadata;
            return this;
        }

        /// <summary>
        /// Sets the current transition request (original body and headers) on the script context.
        /// </summary>
        public Builder SetCurrentTransition(ScriptTransitionRequest? value)
        {
            _context.CurrentTransition = value;
            return this;
        }

        /// <summary>Binds the hop's raw request payload (see <see cref="ScriptContext.HopInput"/>).</summary>
        internal Builder SetHopInput(object? hopInput)
        {
            _context.BindHopInput(hopInput);
            return this;
        }

        public Builder SetCancellationToken(CancellationToken cancellationToken)
        {
            _context.CancellationToken = cancellationToken;
            return this;
        }

        public ScriptContext Build()
        {
            return _context;
        }
    }

    /// <summary>
    /// Asynchronously releases managed resources used by the ScriptContext.
    /// Implements IAsyncDisposable pattern for proper async cleanup.
    /// </summary>
    /// <returns>A ValueTask representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        // Perform synchronous cleanup through existing Dispose logic
        Dispose(true);

        // Suppress finalization since we've already cleaned up
        GC.SuppressFinalize(this);

        // No async operations needed currently, but await to satisfy compiler
        await ValueTask.CompletedTask;
    }
}

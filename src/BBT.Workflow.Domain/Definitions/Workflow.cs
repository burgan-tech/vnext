using System.Text.Json.Serialization;
using BBT.Aether;
using BBT.Aether.Auditing;
using BBT.Aether.Results;
using BBT.Workflow.Definitions.Events;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;

namespace BBT.Workflow.Definitions;

/// <summary>
/// Workflow definition
/// </summary>
public sealed class Workflow : IDomainEntity, IReference, IReferenceSetter, IHasCreatedAt
{
    private Workflow()
    {
        Flow = RuntimeSysSchemaInfo.Flows;
        labels = [];
        functions = [];
        features = [];
        states = [];
        extensions = [];
        sharedTransitions = [];
    }

    [JsonConstructor]
    private Workflow(
        WorkflowType type,
        WorkflowTimeout timeout,
        Transition cancel,
        Transition updateData,
        Transition exit,
        List<LanguageLabel> labels,
        List<Reference> functions,
        List<Reference> features,
        List<State> states,
        List<Transition> sharedTransitions,
        List<Reference> extensions,
        Transition startTransition,
        List<RoleGrant>? queryRoles = null,
        ExecutionType? executionType = null
    ) : this()
    {
        Type = type;
        Timeout = timeout;
        Cancel = cancel;
        UpdateData = updateData;
        Exit = exit;
        this.labels = labels;
        this.functions = functions ?? [];
        this.features = features ?? [];
        this.states = states;
        this.extensions = extensions ?? [];
        this.sharedTransitions = sharedTransitions ?? [];
        StartTransition = startTransition;
        this.queryRoles = queryRoles ?? [];
        ExecutionType = executionType;
    }

    /// <summary>
    /// It is the key value for the heat flow.
    /// </summary>
    public string Key { get; private set; }

    /// <summary>
    /// Information about which domain the flow is working on and which domain it belongs to.
    /// </summary>
    public string Domain { get; private set; }

    /// <summary>
    /// It is the information on which stream the record is located.
    /// </summary>
    public string Flow { get; init; }

    /// <summary>
    /// Semantic version number. There may be more than one version on the runtime.
    /// </summary>
    public string Version { get; private set; } = "1.0.0";

    /// <summary>
    /// Determines the course of the flow.
    /// </summary>
    public WorkflowType Type { get; private set; }

    public bool IsSub => Type.Equals(WorkflowType.SubFlow) || Type.Equals(WorkflowType.SubProcess);

    /// <summary>
    /// Optional default execution mode for this flow (vnext#1003). Applies to the flow's transitions
    /// (start and manual/scheduled/event) unless a transition overrides it with its own
    /// <c>executionType</c> — the inner definition wins. When set, it overrides the caller's <c>sync</c>
    /// query parameter; absent ⇒ the caller's query parameter chooses the mode (existing behaviour).
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("executionType")]
    public ExecutionType? ExecutionType { get; private set; }

    /// <summary>
    /// Optional history mode (vnext#1006). <c>none</c> marks a one-shot flow that writes no transition or
    /// task history and buffers its data into a single write; absent or <c>full</c> keeps full history.
    /// Validated at publish (<see cref="Validators.WorkflowValidator"/>) against the one-shot shape.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("history")]
    public HistoryMode? History { get; private set; }

    /// <summary>True when the flow declares <c>history: none</c>.</summary>
    [JsonIgnore]
    public bool SuppressesHistory => History?.IsNone == true;

    /// <summary>
    /// Created at
    /// </summary>
    public DateTime CreatedAt { get; private set; }

    /// <summary>
    /// Semantic version
    /// </summary>
    public string SemanticVersion =>
        Version.IndexOf('+') is var plus and >= 0 ? Version[..plus] : Version;

    public static string ComponentTypeKey => RuntimeSysSchemaInfo.Flows;
    public string ComponentKey => ComponentTypeKey;
    
    /// <summary>
    /// When the workflow starts, a timer counts down.
    /// If the workflow is not completed within this time,
    /// it is automatically pulled to the targeted status.
    /// </summary>
    public WorkflowTimeout? Timeout { get; private set; }

    /// <summary>
    /// Optional flow-level configuration container. Consolidates author-controlled,
    /// workflow-scoped settings (currently function cache tuning) under a single
    /// <c>config</c> object. Null means host defaults apply.
    /// </summary>
    [JsonInclude] [JsonPropertyName("config")]
    public WorkflowConfig? Config { get; private set; }

    /// <summary>
    /// Defines the cancellation configuration for this workflow.
    /// When configured, allows the workflow to be canceled via the cancel transition.
    /// </summary>
    [JsonInclude] [JsonPropertyName("cancel")]
    public Transition? Cancel { get; private set; }

    /// <summary>
    /// Defines the update data configuration for this workflow.
    /// When configured, allows the workflow to update data via the updateData transition.
    /// </summary>
    [JsonInclude] [JsonPropertyName("updateData")]
    public Transition? UpdateData { get; private set; }

    /// <summary>
    /// Defines the exit configuration for this workflow.
    /// When configured, allows the workflow to be exited via the exit transition.
    /// </summary>
    [JsonInclude] [JsonPropertyName("exit")]
    public Transition? Exit { get; private set; }

    /// <summary>
    /// Global error boundary for the workflow.
    /// Applied when no task or state-level boundary handles the error.
    /// </summary>
    [JsonInclude] [JsonPropertyName("errorBoundary")]
    public ErrorBoundary? ErrorBoundary { get; private set; }

    /// <summary>
    /// Optional event definition (<c>attributes.event</c>). When present, an external event may start a
    /// new instance of this workflow via <c>action=start</c>. Independent of any transition-level event.
    /// </summary>
    [JsonInclude] [JsonPropertyName("event")]
    public Event? Event { get; private set; }

    /// <summary>
    /// Optional row-level security (<c>attributes.rowSecurity</c>, vnext#1107): role-scoped filters that
    /// restrict which instances a caller can list or read. Null means the flow is not row-secured.
    /// </summary>
    [JsonInclude] [JsonPropertyName("rowSecurity")]
    public RowSecurity.RowSecurityDefinition? RowSecurity { get; private set; }


    [JsonInclude] [JsonPropertyName("labels")]
    private List<LanguageLabel> labels = new();

    [JsonInclude] [JsonPropertyName("functions")]
    private List<Reference> functions = new();

    [JsonInclude] [JsonPropertyName("features")]
    private List<Reference> features = new();

    [JsonInclude] [JsonPropertyName("sharedTransitions")]
    private List<Transition> sharedTransitions = new();

    [JsonInclude] [JsonPropertyName("extensions")]
    private List<Reference> extensions = new();

    [JsonInclude] [JsonPropertyName("states")]
    private List<State> states = new();

    [JsonInclude] [JsonPropertyName("queryRoles")]
    private List<RoleGrant> queryRoles = new();

    [JsonInclude] [JsonPropertyName("schema")]
    public Reference? Schema { get; private set; }

    /// <summary>
    /// Flow-level script settings (helper references + sandbox grant) that apply globally to every
    /// mapping in this workflow. At compile time these are unioned with the task/mapping-level
    /// <c>scripts</c> (see <see cref="ScriptSettings.Union"/>).
    /// </summary>
    [JsonInclude] [JsonPropertyName("scripts")]
    public ScriptSettings? Scripts { get; private set; }

    /// <summary>
    /// The authored <c>output</c> member: a script or a declarative block (see <see cref="OutputDefinition"/>).
    /// </summary>
    [JsonInclude] [JsonPropertyName("output")]
    private OutputDefinition? output;

    /// <summary>
    /// Optional output mapping script executed when the workflow is called with <c>sync=true</c>.
    /// When defined, the script result replaces the default instance attributes in the sync response.
    /// Implements <see cref="BBT.Workflow.Scripting.IOutputHandler"/>. <c>null</c> when <c>output</c> is a block.
    /// </summary>
    [JsonIgnore]
    public ScriptCode? Output => output?.Script;

    /// <summary>
    /// Optional declarative output block shaping the sync response document <c>{ data, statusCode, headers }</c>
    /// without a script. <c>null</c> when <c>output</c> is a script or absent.
    /// </summary>
    [JsonIgnore]
    public MappingBlock? OutputBlock => output?.Block;

    /// <summary>
    /// Root-level query roles for state-based visibility. When a state has no queryRoles, this is used.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<RoleGrant> QueryRoles => queryRoles.AsReadOnly();

    /// <summary>
    /// It is a content set with multiple language options for the content to be displayed to the user.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<LanguageLabel> Labels => labels.AsReadOnly();

    /// <summary>
    /// These are function definitions that will be distributed with the flow.
    /// In general, BFF and calculation methods are defined as functions.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<IReference> Functions => functions.AsReadOnly();

    /// <summary>
    /// Definitions that include transition and interface components
    /// that can be used in common in all flows such as adding documents and adding notes.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<IReference> Features => features.AsReadOnly();

    /// <summary>
    /// Common transition definitions available across multiple states (e.g. Cancel, AddNote).
    /// Prevents redefinition in each state.
    /// Each shared transition may optionally specify an <see cref="Transition.AvailableIn"/> list
    /// to restrict which states it can be executed from. When <c>AvailableIn</c> is empty or null,
    /// the transition is available from all states.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<Transition> SharedTransitions => sharedTransitions.AsReadOnly();

    /// <summary>
    /// Specifies additional functions to be run when a recording of a flow sample is requested.
    /// It is generally used to enrich the recording.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<IReference> Extensions => extensions.AsReadOnly();

    /// <summary>
    /// All flows are started with a fixed transition named start.
    /// There is no interface component in the transition but it can receive a dataset.
    /// It contains the basic definitions related to this transition.
    /// </summary>
    public Transition StartTransition { get; private set; }

    /// <summary>
    /// It is in the possible statuses found in the flow.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<State> States => states.AsReadOnly();

    #region Private methods

    private void SetKey(string key)
    {
        Key = Check.NotNullOrWhiteSpace(key, nameof(Key), WorkflowConstants.MaxKeyLength);
    }

    private void SetDomain(string domain)
    {
        Domain = Check.NotNullOrWhiteSpace(domain, nameof(Domain), WorkflowConstants.MaxDomainLength);
    }

    private void SetVersion(string version)
    {
        Version = Check.NotNullOrWhiteSpace(version, nameof(Version), WorkflowConstants.MaxVersionLength);
    }

    #endregion

    public void SetReference(IReference reference)
    {
        SetKey(reference.Key);
        SetDomain(reference.Domain);
        SetVersion(reference.Version);
    }

    public void SetType(string type)
    {
        Type = WorkflowType.FromCode(type);
    }

    /// <summary>
    /// Sets the flow-level master schema reference. In production this is populated via JSON
    /// deserialization of the <c>schema</c> property; exposed here for programmatic construction.
    /// </summary>
    public void SetSchema(Reference reference)
    {
        Schema = reference;
    }

    public void AddLanguage(string label, string language)
    {
        if (labels.All(l => l.Language != language))
        {
            labels.Add(new LanguageLabel(label, language));
        }
        else
        {
            var languageLabel = labels.First(p => p.Language == language);
            labels.Remove(languageLabel);
            labels.Add(new LanguageLabel(label, language));
        }
    }

    public void SetTimeout(WorkflowTimeout timeout)
    {
        Timeout = timeout;
    }

    public void SetHistory(HistoryMode? history)
    {
        History = history;
    }

    public void SetOutput(ScriptCode output)
    {
        this.output = new OutputDefinition(output, null);
    }

    public void SetCancel(Transition cancel)
    {
        Cancel = cancel;
    }

    public void SetUpdateData(Transition updateData)
    {
        UpdateData = updateData;
    }

    public void SetExit(Transition exit)
    {
        Exit = exit;
    }

    public void SetErrorBoundary(ErrorBoundary errorBoundary)
    {
        ErrorBoundary = errorBoundary;
    }

    public void AddFunction(IReference reference)
    {
        functions.Add(reference.ToReference());
    }

    public void AddFeature(IReference reference)
    {
        features.Add(reference.ToReference());
    }

    public void AddExtension(IReference reference)
    {
        extensions.Add(reference.ToReference());
    }

    public void AddSharedTransition(Transition transition)
    {
        sharedTransitions.Add(transition);
    }

    public void SetStartTransition(Transition transition)
    {
        StartTransition = transition;
    }

    public void AddState(State state)
    {
        states.Add(state);
    }

    private State? implicitStartState;

    /// <summary>True when the definition declares its own Initial state (legacy authoring).</summary>
    [JsonIgnore]
    public bool DeclaresInitialState => States.Any(s => s.StateType == StateType.Initial);

    /// <summary>
    /// The state an instance is born in: the declared Initial state, or — when none is declared —
    /// the runtime's implicit <see cref="WellKnownStateKeys.Start"/> state (no tasks, view or
    /// transitions). It is never added to <see cref="States"/>.
    /// </summary>
    public Result<State> GetInitialState()
        => Result<State>.Ok(States.FirstOrDefault(s => s.StateType == StateType.Initial) ?? ImplicitStartState);

    private State ImplicitStartState
        => implicitStartState ??= State.Create(WellKnownStateKeys.Start, StateType.Initial, StateSubType.None, "Patch");

    public Result<State> GetState(string key)
    {
        var state = FindState(key);
        return state is not null
            ? Result<State>.Ok(state)
            : Result<State>.Fail(WorkflowErrors.StateNotFound(Key, key));
    }

    /// <summary>
    /// Gets a state by key, resolving well-known state keys (like $self) to actual states.
    /// </summary>
    /// <param name="key">The state key to retrieve</param>
    /// <param name="currentStateKey">The current state key, used to resolve $self references</param>
    /// <returns>Result containing the resolved state or an error if not found</returns>
    public Result<State> GetState(string key, string currentStateKey)
    {
        // Domain Logic: Resolve well-known state keys
        var resolvedKey = WellKnownStateKeys.ReservedTargetKeys.Contains(key)
            ? currentStateKey  // $self resolves to current state
            : key;

        return GetState(resolvedKey);
    }
    
    public IReference? FindFunction(string key)
    {
        return Functions.FirstOrDefault(s => s.Key == key);
    }

    public State? FindState(string key)
        => States.FirstOrDefault(s => s.Key == key)
           ?? (key == WellKnownStateKeys.Start && !DeclaresInitialState ? ImplicitStartState : null);

    /// <summary>
    /// True when a state of this flow waits on SubProcess children of <paramref name="subFlowKey"/>
    /// (<see cref="State.WakeOnSubProcessEnd"/>, vnext#1259). Such a child's end leaves its correlation unsettled until
    /// the parent has re-evaluated a waiting state's automatic transitions after it.
    /// </summary>
    public bool WakesOnSubProcessEnd(string? subFlowKey)
        => subFlowKey is not null && States.Any(s => s.WakesOnSubProcessEnd(subFlowKey));

    /// <summary>True when any state of this flow declares <see cref="State.WakeOnSubProcessEnd"/>.</summary>
    [JsonIgnore]
    public bool HasSubProcessWakeStates => States.Any(s => s.WakeOnSubProcessEnd.Count > 0);

    public Transition? FindSharedTransition(string key)
    {
        return SharedTransitions.FirstOrDefault(t => t.Key == key);
    }

    public Transition? FindTransition(string key)
    {
        return FindSharedTransition(key)
               ?? (StartTransition?.Key == key ? StartTransition : null)
               ?? (Cancel?.Key == key ? Cancel : null)
               ?? (UpdateData?.Key == key ? UpdateData : null)
               ?? (Exit?.Key == key ? Exit : null)
               ?? (Timeout?.Key == key ? Transition.Create(Timeout.Key, null, Timeout.Target, TriggerType.Manual, Timeout.VersionStrategy.Code) : null);
    }

    /// <summary>
    /// Resolves a key to one of the well-known workflow-level transitions (cancel, updateData, exit),
    /// matching either the reserved alias (<c>cancel</c> / <c>update-parent-data</c> / <c>exit</c>) or
    /// the configured key, or null when the key is not one of them.
    /// <para>
    /// Shared by the execution specifications so that a workflow using a custom key for a well-known
    /// transition is recognised identically everywhere. Matching only the aliases would let a
    /// custom-keyed transition fall through every specification unchecked.
    /// </para>
    /// </summary>
    public Transition? ResolveWellKnownTransition(string key)
    {
        if (string.Equals(key, WellKnownTransitionKeys.Cancel, StringComparison.Ordinal) ||
            (Cancel != null && string.Equals(Cancel.Key, key, StringComparison.Ordinal)))
            return Cancel;

        if (string.Equals(key, WellKnownTransitionKeys.UpdateData, StringComparison.Ordinal) ||
            (UpdateData != null && string.Equals(UpdateData.Key, key, StringComparison.Ordinal)))
            return UpdateData;

        if (string.Equals(key, WellKnownTransitionKeys.Exit, StringComparison.Ordinal) ||
            (Exit != null && string.Equals(Exit.Key, key, StringComparison.Ordinal)))
            return Exit;

        return null;
    }

    /// <summary>
    /// True when <paramref name="key"/> names this workflow's updateData transition: the reserved alias
    /// or the configured key, case-insensitively. The single answer behind
    /// <c>TransitionExecutionContext.IsUpdateDataTransition</c> and the task-output writer.
    /// </summary>
    public bool IsUpdateDataKey(string? key) =>
        key is not null
        && (key.Equals(WellKnownTransitionKeys.UpdateData, StringComparison.OrdinalIgnoreCase)
            || UpdateData?.Key.Equals(key, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>
    /// True when the key is this workflow's cancel transition, by reserved alias or by configured key
    /// (OrdinalIgnoreCase). The one key a Faulted instance still admits — see
    /// <c>docs/domain/well-known-transitions.md</c>.
    /// </summary>
    public bool IsCancelKey(string? key) =>
        key is not null
        && (key.Equals(WellKnownTransitionKeys.Cancel, StringComparison.OrdinalIgnoreCase)
            || Cancel?.Key.Equals(key, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>
    /// True when the key names a well-known workflow-level transition, whether by reserved alias or by
    /// configured key — including when that transition is not configured on this workflow, so callers
    /// that must exclude reserved keys from state-machine rules still do so.
    /// </summary>
    public bool IsWellKnownTransitionKey(string key) =>
        string.Equals(key, WellKnownTransitionKeys.Cancel, StringComparison.Ordinal)
        || string.Equals(key, WellKnownTransitionKeys.UpdateData, StringComparison.Ordinal)
        || string.Equals(key, WellKnownTransitionKeys.Exit, StringComparison.Ordinal)
        || ResolveWellKnownTransition(key) != null;

    public Transition? ResolveTransition(string key, State currentState)
    {
        var requestedKey = ResolveWellKnownKey(key);
        return currentState.FindTransition(requestedKey) ?? FindTransition(requestedKey);
    }

    /// <summary>
    /// Resolves a well-known transition key to the configured transition key.
    /// Used when only the resolved key string is needed (e.g. audit records),
    /// without looking up the actual <see cref="Transition"/> object.
    /// </summary>
    public string ResolveTransitionKey(string key) => ResolveWellKnownKey(key);

    /// <summary>
    /// Resolves well-known transition keys to their configured transition keys.
    /// </summary>
    /// <param name="requestedKey">The requested transition key</param>
    /// <returns>The resolved transition key</returns>
    /// <exception cref="BusinessException">Thrown when a well-known key is requested but not configured</exception>
    private string ResolveWellKnownKey(string requestedKey)
    {
        if (string.Equals(requestedKey, WellKnownTransitionKeys.Cancel, StringComparison.OrdinalIgnoreCase))
        {
            // If this flow does not have cancel configuration, "cancel" is not supported
            if (Cancel is null)
                throw new CancelNotConfiguredForWorkflowException(Key);

            return Cancel.Key;
        }

        if (string.Equals(requestedKey, WellKnownTransitionKeys.UpdateData, StringComparison.OrdinalIgnoreCase))
        {
            // If this flow does not have updateData configuration, "updateData" is not supported
            if (UpdateData is null)
                throw new UpdateDataNotConfiguredForWorkflowException(Key);

            return UpdateData.Key;
        }

        if (string.Equals(requestedKey, WellKnownTransitionKeys.Exit, StringComparison.OrdinalIgnoreCase))
        {
            // If this flow does not have exit configuration, "exit" is not supported
            if (Exit is null)
                throw new ExitNotConfiguredForWorkflowException(Key);

            return Exit.Key;
        }

        if (string.Equals(requestedKey, WellKnownTransitionKeys.Timeout, StringComparison.OrdinalIgnoreCase))
        {
            // If this flow does not have timeout configuration, "timeout" is not supported
            if (Timeout is null)
                throw new TimeoutNotConfiguredForWorkflowException(Key);

            return Timeout.Key;
        }

        return requestedKey;
    }

    public Transition? FindTransitionInContext(string key)
    {
        return FindTransition(key)
               ?? States.SelectMany(s => s.Transitions).FirstOrDefault(p => p.Key == key);
    }

    /// <summary>
    /// Resolves a key the way a caller sitting in <paramref name="stateKey"/> sees it: the transition
    /// that state declares wins, and only when it declares none does the state-blind
    /// <see cref="FindTransitionInContext"/> answer.
    /// <para>
    /// A key may legally be declared on several states with different grants. The state-blind lookup
    /// returns the first one in definition order, so role evaluation used another state's grants and
    /// refused a caller the current state admits (#1334). A null or unknown state falls back to it,
    /// which keeps workflow-scoped lookups unchanged.
    /// </para>
    /// </summary>
    public Transition? FindTransitionInState(string key, string? stateKey)
    {
        var declared = string.IsNullOrEmpty(stateKey) ? null : FindState(stateKey)?.FindTransition(key);
        return declared ?? FindTransitionInContext(key);
    }

    public List<string> GetSharedTransitionKeys(string state)
    {
        return SharedTransitions.Where(s => s.Key == state).Select(s => s.Key).ToList();
    }

    public List<string> GetAvailableUserTransitionKeys(State currentState)
    {
        // Get manual transitions from current state
        var manualTransitions = currentState.Transitions
            .Where(t => t.TriggerType == TriggerType.Manual || t.TriggerType == TriggerType.Event)
            .Select(t => t.Key)
            .ToList();

        // Get manual shared transitions (AvailableIn empty/null = available in all states, aligned with SharedTransitionAvailabilitySpecification)
        var manualSharedTransitions = GetAvailableSharedTransitionKeysOnly(currentState);
        manualTransitions.AddRange(manualSharedTransitions);

        // Well-known workflow-level transitions (cancel, updateData, exit) are exposed to clients
        // from every state, so the Client Workflow Manager SDK can discover and drive them the
        // same way it drives state and shared transitions. The configured key is appended (not the
        // well-known alias) so that role filtering can resolve them via FindTransitionInContext.
        AppendWellKnownTransitionKey(manualTransitions, Cancel, currentState);
        AppendWellKnownTransitionKey(manualTransitions, UpdateData, currentState);
        AppendWellKnownTransitionKey(manualTransitions, Exit, currentState);

        return manualTransitions;
    }

    /// <summary>
    /// Appends a well-known workflow-level transition key (cancel, updateData, exit) if it is
    /// configured with Manual or Event trigger type and the current state satisfies the
    /// AvailableIn constraint.
    /// AvailableIn empty/null means available in all states (same semantics as shared transitions).
    /// </summary>
    private static void AppendWellKnownTransitionKey(
        List<string> transitions,
        Transition? transition,
        State currentState)
    {
        var key = ResolveWellKnownTransitionKey(transition, currentState);
        if (key != null && !transitions.Contains(key))
            transitions.Add(key);
    }

    /// <summary>
    /// Resolves the key of a well-known workflow-level transition (cancel, updateData, exit)
    /// when it is configured with Manual or Event trigger type and the given state satisfies
    /// the AvailableIn constraint; otherwise null.
    /// AvailableIn empty/null means available in all states (same semantics as shared transitions).
    /// </summary>
    private static string? ResolveWellKnownTransitionKey(Transition? transition, State currentState)
    {
        if (transition is not { TriggerType: TriggerType.Manual or TriggerType.Event })
            return null;

        // State-only gate. Any per-state role narrowing on the matching availableIn entry is applied
        // later, when the resolved keys are role-filtered (ITransitionAuthorizationManager).
        if (!transition.IsAvailableInState(currentState.Key))
            return null;

        return transition.Key;
    }

    /// <summary>
    /// Gets only the manual/event shared transition keys available in the given state.
    /// Does not include state-level transitions. Used when instance is in subflow to expose parent shared transitions only.
    /// </summary>
    public List<string> GetAvailableSharedTransitionKeysOnly(State currentState)
    {
        return SharedTransitions
            .Where(t => t.IsAvailableInState(currentState.Key) &&
                        (t.TriggerType == TriggerType.Manual || t.TriggerType == TriggerType.Event))
            .Select(t => t.Key)
            .ToList();
    }

    /// <summary>
    /// Gets the cancel transition key if configured with Manual or Event trigger type
    /// and the given state satisfies the AvailableIn constraint.
    /// AvailableIn empty/null means available in all states (same semantics as shared transitions).
    /// Used when merging parent transitions into SubFlow available transitions.
    /// </summary>
    public string? GetCancelTransitionKey(State currentState) =>
        ResolveWellKnownTransitionKey(Cancel, currentState);

    /// <summary>
    /// Gets the updateData transition key if configured with Manual or Event trigger type
    /// and the given state satisfies the AvailableIn constraint.
    /// AvailableIn empty/null means available in all states (same semantics as shared transitions).
    /// Used when merging parent transitions into SubFlow available transitions — the parent-in-subflow
    /// case is handled on the parent by the normal pipeline (updateData is never forwarded to the subflow).
    /// </summary>
    public string? GetUpdateDataTransitionKey(State currentState) =>
        ResolveWellKnownTransitionKey(UpdateData, currentState);

    /// <summary>
    /// Gets the exit transition key if configured with Manual or Event trigger type
    /// and the given state satisfies the AvailableIn constraint.
    /// AvailableIn empty/null means available in all states (same semantics as shared transitions).
    /// Used when merging parent transitions into SubFlow available transitions.
    /// </summary>
    public string? GetExitTransitionKey(State currentState) =>
        ResolveWellKnownTransitionKey(Exit, currentState);

    public static Workflow Create()
    {
        return new Workflow();
    }
}
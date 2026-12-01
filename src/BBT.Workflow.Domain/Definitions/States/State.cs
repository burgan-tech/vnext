using System.Text.Json.Serialization;
using BBT.Aether;

namespace BBT.Workflow.Definitions;

/// <summary>
/// It is in the possible statuses found in the flow.
/// </summary>
public sealed class State : IHasKey
{
    private State()
    {
    }

    private State(
        string key,
        StateType stateType,
        StateSubType subType)
    {
        SetKey(key);
        StateType = stateType;
        SubType = subType;
    
        labels = [];
        onEntries = [];
        onExits = [];
    }

    [JsonConstructor]
    private State(
        string key,
        StateType stateType,
        StateSubType subType,
        VersionStrategy versionStrategy,
        List<LanguageLabel>? labels,
        List<OnExecuteTask>? onEntries,
        List<OnExecuteTask>? onExits,
        List<RoleGrant>? queryRoles = null,
        StateInteraction? interaction = null)
        : this(key, stateType, subType)
    {
        VersionStrategy = versionStrategy;
        this.labels = labels ?? [];
        this.onEntries = onEntries ?? [];
        this.onExits = onExits ?? [];
        this.queryRoles = queryRoles ?? [];
        this.interaction = interaction;
        // aliases field is populated directly by System.Text.Json via [JsonInclude] (see `transitions` pattern)
        // view property will be set by ViewDefinitionJsonConverter via JsonInclude attribute
    }

    /// <summary>
    /// If present, it is the more readable key value of the record.
    /// </summary>
    public string Key { get; private set; }

    /// <summary>
    /// Version strategy
    /// </summary>
    public VersionStrategy VersionStrategy { get; private set; }

    /// <summary>
    /// <see cref="StateType"/>
    /// </summary>
    public StateType StateType { get; private set; }

    /// <summary>
    /// <see cref="SubType"/>
    /// </summary>
    public StateSubType SubType { get; private set; }

    [JsonInclude] [JsonPropertyName("labels")]
    private List<LanguageLabel> labels = new();

    [JsonInclude] [JsonPropertyName("transitions")]
    private List<Transition> transitions = new();

    [JsonInclude] [JsonPropertyName("onEntries")]
    private List<OnExecuteTask> onEntries = new();

    [JsonInclude] [JsonPropertyName("onExits")]
    private List<OnExecuteTask> onExits = new();

    [JsonInclude] [JsonPropertyName("queryRoles")]
    private List<RoleGrant> queryRoles = new();

    [JsonInclude] [JsonPropertyName("alias")]
    private List<StateAlias> aliases = new();

    [JsonInclude] [JsonPropertyName("interaction")]
    private StateInteraction? interaction;

    [JsonInclude] [JsonPropertyName("notifications")]
    private List<StateNotification> notifications = new();

    [JsonInclude] [JsonPropertyName("wakeOnSubProcessEnd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private List<string>? wakeOnSubProcessEnd;

    [JsonInclude] [JsonPropertyName("subFlow")]
    public SubFlow? SubFlow { get; private set; }

    /// <summary>
    /// The agent binding of an <see cref="StateType.AiAgent"/> state (issue #1105): which
    /// <c>sys-agents</c> component runs on entry, its prompt, where its output lands and how its
    /// decision picks one of the state's automatic transitions. Null on every other state type.
    /// </summary>
    [JsonInclude] [JsonPropertyName("agent")]
    public AgentStateBinding? Agent { get; private set; }
    
    [JsonInclude]
    [JsonPropertyName("view")]
    [JsonConverter(typeof(ViewDefinitionJsonConverter))]
    public ViewDefinition? view  { get; private set; }
    [JsonInclude]
    [JsonPropertyName("views")]
    [JsonConverter(typeof(ViewDefinitionJsonConverter))]
    public ViewDefinition? views { get; private set; }
    
    /// <summary>
    /// State-level error boundary.
    /// Applied when no task-level boundary handles the error.
    /// </summary>
    [JsonInclude] [JsonPropertyName("errorBoundary")]
    public ErrorBoundary? ErrorBoundary { get; private set; }

    /// <summary>
    /// State-level query roles. When present, overrides workflow root queryRoles for this state.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<RoleGrant> QueryRoles => queryRoles.AsReadOnly();

    /// <summary>
    /// Role-aware display aliases for this state. When present, the state function returns the
    /// name of the first alias whose roles resolve to the caller instead of the raw state key.
    /// Evaluated in declaration order, first match wins.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<StateAlias> Aliases => aliases.AsReadOnly();

    /// <summary>
    /// Generic client-workflow-manager interaction directives for this state
    /// (long-poll termination today; extensible to further facets).
    /// </summary>
    [JsonIgnore]
    public StateInteraction? Interaction => interaction;

    /// <summary>
    /// State-level notification entries. After the transition pipeline settles (state/status
    /// finalized), each applicable entry is dispatched as a durable background notification.
    /// Empty when the state declares no notifications.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<StateNotification> Notifications => notifications.AsReadOnly();

    /// <summary>
    /// True when the state declares at least one <see cref="StateNotificationType.State"/> notification
    /// (the only kind processed today). Used by the pipeline to decide whether to schedule the
    /// settle-time state-notify job.
    /// </summary>
    [JsonIgnore]
    public bool HasStateNotifications => notifications.Any(n => n.Type == StateNotificationType.State);

    /// <summary>
    /// True for an interaction wait: a <see cref="StateSubType.Busy"/> state that declares an
    /// <c>interaction</c> (long-poll directive). The author parks the instance Busy on purpose to steer
    /// the client and waits for an outside trigger (typically an updateData); the Busy has no owner, so
    /// a scheduled transition that fires there — the way out when that trigger never comes — takes it
    /// over instead of being refused as busy.
    /// </summary>
    [JsonIgnore]
    public bool IsInteractionWait => SubType == StateSubType.Busy && interaction?.LongPoll is not null;

    /// <summary>
    /// The SubProcess child flows (by key, <c>InstanceCorrelation.SubFlowName</c>) this state waits on (vnext#1259).
    /// When such a child ends — completed, faulted or cancelled — while the parent rests in this state, the runtime
    /// re-evaluates the state's automatic transitions: the fan-in gate. Empty when the state declares none, which is
    /// the default: a SubProcess end then only closes its correlation.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> WakeOnSubProcessEnd => wakeOnSubProcessEnd ?? (IReadOnlyList<string>)[];

    /// <summary>Sets the SubProcess child flows this state waits on (see <see cref="WakeOnSubProcessEnd"/>).</summary>
    public void SetWakeOnSubProcessEnd(params string[] subFlowKeys) => wakeOnSubProcessEnd = [.. subFlowKeys];

    /// <summary>True when this state waits on SubProcess children of <paramref name="subFlowKey"/> (see <see cref="WakeOnSubProcessEnd"/>).</summary>
    public bool WakesOnSubProcessEnd(string? subFlowKey) =>
        subFlowKey is not null && wakeOnSubProcessEnd is { Count: > 0 } keys &&
        keys.Contains(subFlowKey, StringComparer.Ordinal);

    /// <summary>
    /// True when entering this state must terminate the client's active long-poll request
    /// (pausing the pipeline until acknowledge or fallback timeout).
    /// <para>
    /// The state's OWN declaration only. A parent may override the window and the grants for a child
    /// it started; runtime decisions must read <c>Instance.ResolveEffectiveLongPoll(state)</c>, never
    /// this accessor.
    /// </para>
    /// </summary>
    [JsonIgnore]
    public bool TerminatesLongPollOnEntry => interaction?.LongPoll?.Terminate == true;

    /// <summary>
    /// Role grants controlling which callers receive the long-poll termination signal.
    /// Empty/null means default-allow.
    /// <para>
    /// The state's OWN declaration only. A parent may override the window and the grants for a child
    /// it started; runtime decisions must read <c>Instance.ResolveEffectiveLongPoll(state)</c>, never
    /// this accessor.
    /// </para>
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<RoleGrant>? LongPollAckRoles => interaction?.LongPoll?.Roles;

    /// <summary>
    /// Optional condition rule deciding per caller whether the long-poll interaction applies —
    /// the rule-based alternative to <see cref="LongPollAckRoles"/> (mutually exclusive).
    /// <para>
    /// The state's OWN declaration only. A parent may override the window and the grants for a child
    /// it started; runtime decisions must read <c>Instance.ResolveEffectiveLongPoll(state)</c>, never
    /// this accessor.
    /// </para>
    /// </summary>
    [JsonIgnore]
    public ScriptCode? LongPollRule => interaction?.LongPoll?.Rule;

    /// <summary>
    /// Acknowledge fallback window in seconds for long-poll termination (default
    /// <see cref="LongPollInteraction.DefaultFallbackTimeoutSeconds"/>).
    /// <para>
    /// The state's OWN declaration only. A parent may override the window and the grants for a child
    /// it started; runtime decisions must read <c>Instance.ResolveEffectiveLongPoll(state)</c>, never
    /// this accessor.
    /// </para>
    /// </summary>
    [JsonIgnore]
    public int LongPollFallbackTimeoutSeconds => interaction?.LongPoll?.FallbackTimeoutSeconds ?? LongPollInteraction.DefaultFallbackTimeoutSeconds;

    /// <summary>
    /// Languages
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<LanguageLabel> Labels => labels.AsReadOnly();

    /// <summary>
    /// State view
    /// </summary>
    [JsonIgnore]
    public ViewDefinition? View => views==null?view:views;

    /// <summary>
    /// Transitions
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<Transition> Transitions => transitions.AsReadOnly();

    /// <summary>
    /// On entries
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<OnExecuteTask> OnEntries => onEntries.AsReadOnly();

    /// <summary>
    /// On exits
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<OnExecuteTask> OnExits => onExits.AsReadOnly();

    private void SetKey(string key)
    {
        Key = Check.NotNullOrWhiteSpace(key, nameof(Key), StateConstants.MaxKeyLength);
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

    public void AddOnEntry(OnExecuteTask task)
    {
        onEntries.Add(task);
    }

    public void AddOnExit(OnExecuteTask task)
    {
        onExits.Add(task);
    }

    public void AddAlias(StateAlias alias)
    {
        aliases.Add(alias);
    }

    public void SetView(ViewDefinition viewDefinition)
    {
        view = viewDefinition;
    }
    
    public void SetSubFlow(string type, IReference reference, ScriptCode mapping, Dictionary<string, Reference>? viewOverrides)
    {
        SubFlow = SubFlow.Create(type, reference, mapping, viewOverrides);
    }

    public void SetAgent(AgentStateBinding agent)
    {
        Agent = agent;
    }

    public void SetErrorBoundary(ErrorBoundary errorBoundary)
    {
        ErrorBoundary = errorBoundary;
    }

    public void AddTransition(Transition transition)
    {
        transitions.Add(transition);
    }

    public Transition? FindTransition(string key)
    {
        return Transitions.FirstOrDefault(t => t.Key == key);
    }

    /// <summary>
    /// The automatic transitions of this state in evaluation order: ascending
    /// <see cref="Transition.EffectivePriority"/>, ties in declaration order (stable sort), with a
    /// <see cref="TransitionKind.DefaultAutoTransition"/> always last.
    /// </summary>
    public IEnumerable<Transition> AutoTransitions => Transitions
        .Where(p => p.TriggerType == TriggerType.Automatic)
        .OrderBy(p => p.TriggerKind == TransitionKind.DefaultAutoTransition ? 1 : 0)
        .ThenBy(p => p.EffectivePriority);
    
    public IEnumerable<Transition> ScheduledTransitions => Transitions.Where(p => p.TriggerType == TriggerType.Scheduled);

    /// <summary>
    /// Returns true if the state has only manual/event/scheduled transitions or no transitions at all.
    /// Used to determine if instance should become Available after transition.
    /// </summary>
    public bool HasOnlyManualOrEventTransitions => 
        !Transitions.Any() || 
        Transitions.Any(t => t.TriggerType == TriggerType.Manual || t.TriggerType == TriggerType.Event || t.TriggerType == TriggerType.Scheduled);

    public IReadOnlyList<string> TransitionKeys() => Transitions.Select(t => t.Key).ToList();

    public static State Create(
        string key,
        StateType stateType,
        StateSubType stateSubType,
        string versionStrategy
    )
    {
        return new State(
            key,
            stateType,
            stateSubType)
        {
            VersionStrategy = VersionStrategy.FromCode(versionStrategy)
        };
    }
}
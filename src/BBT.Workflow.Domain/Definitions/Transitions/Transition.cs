using System.Text.Json.Serialization;
using BBT.Aether;
using BBT.Workflow.Definitions.Events;

namespace BBT.Workflow.Definitions;

/// <summary>
/// Transition definition
/// </summary>
public sealed class Transition : IHasKey
{
    private Transition()
    {
    }

    private Transition(
        string key,
        string? from,
        string target,
        TriggerType triggerType
    )
    {
        SetKey(key);
        SetFrom(from);
        SetTarget(target);
        TriggerType = triggerType;

        AvailableIn = [];
        labels = [];
        onExecutionTasks = [];
    }

    [JsonConstructor]
    private Transition(
        string key,
        string? from,
        string target,
        TriggerType triggerType,
        VersionStrategy versionStrategy,
        List<LanguageLabel> labels,
      List<OnExecuteTask> onExecutionTasks,
        List<RoleGrant>? roles = null,
        ExecutionType? executionType = null
    ) : this(key, from, target, triggerType)
    {
        VersionStrategy = versionStrategy;
        this.labels = labels ?? [];
        this.onExecutionTasks = onExecutionTasks ?? [];
        this.roles = roles ?? [];
        ExecutionType = executionType;
        // View property will be set by ViewDefinitionJsonConverter via JsonInclude attribute
    }
    /// <summary>
    /// If present, it is the more readable key value of the record.
    /// </summary>
    public string Key { get; private set; } = string.Empty;

    /// <summary>
    /// From state information.
    /// </summary>
    public string? From { get; private set; } = string.Empty;

    /// <summary>
    /// Specifies the targeted state information.
    /// </summary>
    public string Target { get; private set; } = string.Empty;

    /// <summary>
    /// Version Strategy
    /// </summary>
    public VersionStrategy VersionStrategy { get; private set; }

    /// <summary>
    /// <see cref="TriggerType"/>
    /// </summary>
    public TriggerType TriggerType { get; private set; }

    /// <summary>
    /// Optional transition kind that defines special behavior.
    /// When set to <see cref="TransitionKind.DefaultAutoTransition"/>, this transition acts as a fallback
    /// when no other automatic transitions are satisfied.
    /// </summary>
    [JsonInclude]
    public TransitionKind? TriggerKind { get; private set; }

    /// <summary>
    /// The priority used when this state has several automatic transitions (vnext#1133).
    /// </summary>
    /// <remarks>
    /// Lower values are evaluated first; the first automatic transition whose rule passes wins.
    /// Transitions with an equal priority keep their declaration order. Absent means
    /// <see cref="DefaultPriority"/>. A <see cref="TransitionKind.DefaultAutoTransition"/> is always
    /// evaluated last, whatever its priority. Ignored for non-automatic transitions.
    /// </remarks>
    [JsonInclude]
    [JsonPropertyName("priority")]
    public int? Priority { get; private set; }

    /// <summary>
    /// The priority applied to an automatic transition that declares none.
    /// </summary>
    public const int DefaultPriority = 100;

    /// <summary>
    /// <see cref="Priority"/>, or <see cref="DefaultPriority"/> when it is not declared.
    /// </summary>
    [JsonIgnore]
    public int EffectivePriority => Priority ?? DefaultPriority;

    /// <summary>
    /// Optional execution mode for this transition (vnext#1003). When set, it is the source of truth and
    /// overrides the caller's <c>sync</c> query parameter; a transition's setting (inner) wins over the
    /// flow's (outer). Absent ⇒ the flow's <c>executionType</c>, else the caller's query parameter.
    /// Not honoured for automatic transitions, which always run inline as part of the chain.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("executionType")]
    public ExecutionType? ExecutionType { get; private set; }

    /// <summary>
    /// Request-body paths this transition uses once and never stores (vnext#1237), e.g. <c>["password", "card.cvv"]</c>.
    /// After the transition schema validated the body, the runtime takes these string values out of the request: the
    /// transition record, instance data, job and event payloads, caches and the raw request body never hold them. They are
    /// readable through <c>context.TransientInput</c> in this transition's data mapping and in the input mappings of its
    /// onExecute tasks, for this hop only. Allowed on manual and start transitions that declare a schema and
    /// <c>executionType: "S"</c> (<c>WorkflowValidator</c>); such a transition never runs asynchronously.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("transientInput")]
    public List<string>? TransientInput { get; private set; }

    /// <summary>True when the transition declares <see cref="TransientInput"/>.</summary>
    [JsonIgnore]
    public bool HasTransientInput => TransientInput is { Count: > 0 };

    [JsonInclude] public ScriptCode? Timer { get; private set; }
    [JsonInclude] public ScriptCode? Rule { get; private set; }
    [JsonInclude] public Reference? Schema { get; private set; }

    /// <summary>
    /// Optional list restricting where this transition can be executed, and optionally which roles
    /// may execute it in each of those states.
    /// When empty or null, the transition is available from all states.
    /// When populated, the transition is only available in the listed states.
    /// Only valid for shared transitions and the well-known cancel/updateData/exit transitions;
    /// ignored for state-level transitions.
    /// <para>
    /// Authorable as bare state keys, as <c>{ state, roles }</c> objects, or a mix of both — see
    /// <see cref="AvailableInJsonConverter"/>. Prefer the <see cref="IsAvailableInState"/> and
    /// <see cref="FindAvailableIn"/> helpers over inspecting this list directly.
    /// </para>
    /// </summary>
    [JsonInclude]
    [JsonConverter(typeof(AvailableInJsonConverter))]
    public List<AvailableInEntry> AvailableIn { get; private set; }
    [JsonInclude] public ScriptCode? Mapping { get; private set; }

    /// <summary>
    /// Optional declarative block that files the transition's payload into instance data without a script.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("output")]
    public MappingBlock? Output { get; private set; }

    /// <summary>True when the transition maps its payload, by script (<see cref="Mapping"/>) or block (<see cref="Output"/>).</summary>
    [JsonIgnore]
    public bool HasDataMapping => Mapping is not null || Output is not null;

    /// <summary>
    /// Optional free-text description of when this transition applies (issue #1105). On an
    /// <see cref="StateType.AiAgent"/> state it is one source of the "when" text the agent sees for a
    /// candidate transition (after <c>decision.hintsMapping</c> and <c>decision.hints</c>). Never
    /// evaluated as a rule.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("description")]
    public string? Description { get; private set; }
    [JsonInclude] public ResourceLockDefinition? ResourceLock { get; private set; }

    /// <summary>
    /// Optional event definition (<c>transition.event</c>). When present, this transition can also be
    /// triggered by an external event via <c>action=transition</c>. Additive: it does not replace the
    /// transition's existing (manual/automatic) trigger.
    /// </summary>
    [JsonInclude] public Event? Event { get; private set; }

    /// <summary>
    /// Optional key-value metadata for client-side filtering and UI context.
    /// The platform treats annotations as pure passthrough and does not interpret or act on values.
    /// Use namespaced keys to avoid collisions (e.g., <c>ui/visible-in</c>, <c>ui/priority</c>).
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("annotations")]
    public Dictionary<string, string>? Annotations { get; private set; }

    [JsonInclude]
    [JsonPropertyName("labels")]
    private List<LanguageLabel> labels = new();

    [JsonInclude]
    [JsonPropertyName("onExecutionTasks")]
    private List<OnExecuteTask> onExecutionTasks = new();

    [JsonInclude] [JsonPropertyName("roles")]
    private List<RoleGrant> roles = new();

    [JsonInclude]
    [JsonPropertyName("view")]
    [JsonConverter(typeof(ViewDefinitionJsonConverter))]
    private ViewDefinition? view { get; set; }

    [JsonInclude]
    [JsonPropertyName("views")]
    [JsonConverter(typeof(ViewDefinitionJsonConverter))]
    private ViewDefinition? views { get; set; }

    [JsonInclude]
    [JsonPropertyName("schemas")]
    [JsonConverter(typeof(SchemaSelectionJsonConverter))]
    private SchemaSelection? schemas { get; set; }

    /// <summary>
    /// Rule-based schema selection for the transition. The authored <c>schemas</c> form takes precedence;
    /// a transition authored with only <c>schema</c> exposes it as a single rule-less (fallback) entry.
    /// </summary>
    [JsonIgnore]
    public SchemaSelection? SchemaSelection
    {
        get
        {
            if (HasSchemasList)
            {
                return schemas;
            }

            return Schema is null ? null : SchemaSelection.CreateDefault(Schema);
        }
    }

    /// <summary>
    /// True when the transition declares a schema, through either <c>schema</c> or <c>schemas</c>.
    /// </summary>
    [JsonIgnore]
    public bool HasSchema => HasSchemasList || Schema is not null;

    /// <summary>
    /// True when the authored <c>schemas</c> list (not the single <c>schema</c>) is what the transition
    /// declares; used to name the offending JSON member in validation errors.
    /// </summary>
    [JsonIgnore]
    internal bool HasSchemasList => schemas is { Schemas.Count: > 0 };

    /// <summary>
    /// View definition for the transition. Supports both old "view" and new "views" JSON formats.
    /// New format takes precedence when both are present.
    /// </summary>
    [JsonIgnore]
    public ViewDefinition? View => views ?? view;

    /// <summary>
    /// Transition roles for authorization. DENY always overrides ALLOW.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<RoleGrant> Roles => roles.AsReadOnly();

    /// <summary>
    /// Language
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<LanguageLabel> Labels => labels.AsReadOnly();

    /// <summary>
    /// On Execution Tasks
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<OnExecuteTask> OnExecutionTasks => onExecutionTasks.AsReadOnly();

    private void SetKey(string key)
    {
        Key = Check.NotNullOrWhiteSpace(key, nameof(Key), TransitionConstants.MaxKeyLength);
    }

    private void SetTarget(string target)
    {
        Target = Check.NotNullOrWhiteSpace(target, nameof(Target), TransitionConstants.MaxTargetLength);
    }

    private void SetFrom(string? from)
    {
        From = Check.Length(from, nameof(From), TransitionConstants.MaxTargetLength);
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

    public void AddAvailableIn(string stateKey)
    {
        if (FindAvailableIn(stateKey) == null)
        {
            AvailableIn.Add(AvailableInEntry.FromState(stateKey));
        }
    }

    /// <summary>
    /// Adds an availability entry narrowing <paramref name="stateKey"/> to a set of role grants.
    /// </summary>
    public void AddAvailableIn(string stateKey, IEnumerable<RoleGrant>? roles)
    {
        if (FindAvailableIn(stateKey) == null)
        {
            AvailableIn.Add(AvailableInEntry.FromState(stateKey, roles));
        }
    }

    /// <summary>
    /// Returns true when this transition is offered in <paramref name="stateKey"/> — i.e. either it
    /// declares no <c>availableIn</c> restriction at all (available everywhere) or the state is listed.
    /// <para>
    /// This is the <b>state-only</b> check. It deliberately ignores any per-state role grants, because
    /// the transition execution policy gates on state alone; role evaluation happens on the discovery
    /// and authorize surfaces via <see cref="FindAvailableIn"/>.
    /// </para>
    /// </summary>
    public bool IsAvailableInState(string stateKey) =>
        AvailableIn.Count == 0 || FindAvailableIn(stateKey) != null;

    /// <summary>
    /// Finds the <c>availableIn</c> entry for <paramref name="stateKey"/>, or null when the state is
    /// not listed (including when the list is empty, i.e. available everywhere with no role narrowing).
    /// <para>
    /// First match wins if a definition lists the same state more than once, mirroring rule-based
    /// <c>views[]</c> selection. <c>WorkflowValidator</c> reports duplicates.
    /// </para>
    /// </summary>
    public AvailableInEntry? FindAvailableIn(string stateKey) =>
        AvailableIn.FirstOrDefault(e => string.Equals(e.State, stateKey, StringComparison.Ordinal));

    public void SetView(ViewDefinition viewDefinition)
    {
        views = viewDefinition;
    }

    public void AddOnExecutionTask(OnExecuteTask task)
    {
        onExecutionTasks.Add(task);
    }

    public void SetSchema(IReference reference)
    {
        Schema = reference.ToReference();
    }

    public void SetSchemas(SchemaSelection selection)
    {
        schemas = Check.NotNull(selection, nameof(selection));
    }

    public void SetRule(string location, string scriptCode)
    {
        Rule = new ScriptCode(location, scriptCode);
    }

    public void SetTimer(string location, string code)
    {
        Timer = new ScriptCode(location, code);
    }

    public void SetMapping(ScriptCode code)
    {
        Mapping = code;
    }

    /// <summary>Sets the <see cref="TransientInput"/> paths (null or empty clears them).</summary>
    public void SetTransientInput(IEnumerable<string>? paths)
    {
        TransientInput = paths?.ToList();
    }

    public static Transition Create(
        string key,
        string? from,
        string target,
        TriggerType triggerType,
        string versionStrategy)
    {
        return new Transition(
            key,
            from,
            target,
            triggerType)
        {
            VersionStrategy = VersionStrategy.FromCode(versionStrategy)
        };
    }
}
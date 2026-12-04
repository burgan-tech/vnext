using BBT.Aether;
using BBT.Aether.Auditing;
using BBT.Aether.Domain.Entities;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances.Events;

namespace BBT.Workflow.Instances;

/// <summary>
/// Instance
/// </summary>
public sealed class Instance : AggregateRoot<Guid>, ICreationAuditedObject, IModifyAuditedObject, IHasExtraProperties
{  
    private Instance()
    {
    }

    internal Instance(
        Guid id,
        string flow,
        string flowVersion,
        string? key
    ) : base(id)
    {
        IsTransient = true;
        CreatedAt = DateTime.UtcNow;
        ModifiedAt = DateTime.UtcNow;
        Flow = Check.NotNullOrWhiteSpace(flow, nameof(Flow), WorkflowConstants.MaxKeyLength);
        FlowVersion = Check.NotNullOrWhiteSpace(flowVersion, nameof(FlowVersion), WorkflowConstants.MaxVersionLength);
        Key = Check.Length(key, nameof(Key), InstanceConstants.MaxKeyLength);
        Status = InstanceStatus.Active;
        EffectiveStatus = InstanceStatus.Active;
        Type = InstanceType.Root;

        Tags = [];

        ExtraProperties = new ExtraPropertyDictionary();

        _dataList = [];
        _incidents = [];
    }

    /// <summary>
    /// Creates a new instance with the given identity and flow. Optionally sets the flow version (used at start; null is treated as latest at runtime).
    /// </summary>
    public static Instance Create(
        Guid id,
        string flow,
        string flowVersion,
        string? key = null
    )
    {
        return new Instance(
            id,
            flow,
            flowVersion,
            key
        );
    }

    /// <summary>
    /// It is the key value for the heat flow.
    /// </summary>
    public string? Key { get; private set; }
    
    public bool HasKey => !string.IsNullOrWhiteSpace(Key);

    /// <summary>
    /// Flow key.
    /// </summary>
    public string Flow { get; private set; }

    /// <summary>
    /// Flow version at instance start. Null for legacy instances (resolved as latest at runtime).
    /// </summary>
    public string FlowVersion { get; private set; }

    /// <summary>
    /// Current state key - engine internal state (hidden from external world)
    /// </summary>
    public string? CurrentState { get; private set; }

    /// <summary>
    /// Type of the current (engine-internal) state.
    /// Updated together with CurrentState in <see cref="ChangeState"/>.
    /// </summary>
    public StateType? CurrentStateType { get; private set; }

    /// <summary>
    /// Subtype of the current (engine-internal) state.
    /// Updated together with CurrentState in <see cref="ChangeState"/>.
    /// </summary>
    public StateSubType? CurrentStateSubType { get; private set; }

    /// <summary>
    /// Effective state - the state exposed to the external world (persisted in DB)
    /// For parent: SubFlow's state if active SubFlow exists, otherwise own state
    /// For SubFlow: Own state
    /// </summary>
    public string? EffectiveState { get; private set; }

    /// <summary>
    /// Type of the effective state (Initial, Intermediate, Finish, SubFlow, Wizard)
    /// Tracked alongside EffectiveState for efficient filtering without state definition joins
    /// </summary>
    public StateType? EffectiveStateType { get; private set; }
    
    /// <summary>
    /// Subtype of the effective state (None, Success, Error, Terminated, Suspended, Busy, Human)
    /// Tracked alongside EffectiveState for efficient filtering and automated status handling
    /// </summary>
    public StateSubType? EffectiveStateSubType { get; private set; }

    /// <summary>
    /// Free-form stage label set by the caller at start or transition time.
    /// Enables lightweight categorization without workflow definition changes.
    /// </summary>
    public string? Stage { get; private set; }

    public string GetCurrentState => string.IsNullOrWhiteSpace(CurrentState) ? string.Empty : CurrentState;
    
    public string GetEffectiveState => string.IsNullOrWhiteSpace(EffectiveState) ? string.Empty : EffectiveState;

    /// <summary>
    /// Status
    /// </summary>
    public InstanceStatus Status { get; private set; }

    /// <summary>
    /// Effective status — the status a client polling THIS instance observes: the deepest active
    /// SubFlow's status when an active SubFlow correlation exists, otherwise this instance's own
    /// <see cref="Status"/>. The status counterpart of <see cref="EffectiveState"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It exists because the parent row alone cannot see a subflow-internal Busy/Active flip: an
    /// accept that reserves the chain flips only the LEAF's status, so nothing in an ancestor's
    /// row changed and a state-function response cached against that row stayed valid while the
    /// client-visible status had already moved. This column is what makes that flip visible to
    /// <see cref="InstanceStateFingerprint"/>.
    /// </para>
    /// <para>
    /// AUTHORITY: this is the raw column — the <em>propagated</em> value, not the answer. It is
    /// <see cref="InstanceStateFingerprint"/> material, and it is what instance queries filter and
    /// sort on. Nothing serves it directly: every response goes through
    /// <see cref="GetEffectiveStatus"/>, which clamps the one window where the raw column is known
    /// to disagree with what the runtime actually reports. The state function still answers from the
    /// live subflow descent, and <c>WorkflowLogs.EffectiveStatusDrift</c> compares the two on every
    /// full build — it is now a regression sentinel for the served value, not a measurement.
    /// </para>
    /// </remarks>
    public InstanceStatus EffectiveStatus { get; private set; }

    /// <summary>
    /// How this instance was STARTED: <c>R</c> root, <c>S</c> SubFlow child, <c>P</c> SubProcess
    /// child. Write-once — derived in <see cref="SetInfoMetadata"/> from the parent block the
    /// starter supplied, and never updated for the rest of the instance's life.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is NOT the parent/child relationship check and must not be conflated with one.
    /// <see cref="IsSubFlow"/> / <see cref="IsSubItem"/> read <c>parent.flowtype</c> and are
    /// deliberately left untouched; the <c>parent.*</c> metadata contracts remain the source of
    /// truth for the relationship itself. <c>Type</c> answers only "how did this row come into
    /// existence", which is the question a report can still ask once the instance has finished.
    /// </para>
    /// <para>
    /// Stored as a column rather than computed over <see cref="ExtraProperties"/> on purpose:
    /// <see cref="SetMetaData"/> replaces that dictionary wholesale, so a computed answer could
    /// change after the fact. A column cannot.
    /// </para>
    /// </remarks>
    public InstanceType Type { get; private set; } = InstanceType.Root;

    /// <summary>
    /// The status a client observes for THIS instance — the served counterpart of
    /// <see cref="GetEffectiveState"/>, and the value every instance projection carries as
    /// <c>metadata.effectiveStatus</c>. Equal to the state function's own <c>status</c> in every
    /// regime.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rule: <b>the propagated projection is served only while NEITHER side is terminal;
    /// otherwise this level's own <see cref="Status"/> is the answer.</b> A terminal status on
    /// either side means the projection can no longer be trusted, and in both directions the state
    /// function already answers with the own status — this is that behaviour expressed on columns.
    /// </para>
    /// <para>
    /// Terminal <em>projection</em>, running level: the SubFlow completion window. The child has come
    /// to rest and stamped its <c>C</c>/<c>F</c> upward, but this level's correlation is still open
    /// and this level is still resuming. Serving the raw <c>C</c> tells a client the flow finished
    /// mid-resume; <c>BuildInstanceStateOutputAsync</c>'s <c>subFlowIsTerminal</c> guard drops the
    /// subflow view and answers <c>Busy</c> there.
    /// </para>
    /// <para>
    /// Terminal <em>own status</em>, non-terminal projection: a cancelled or faulted level whose
    /// child was still Active. <see cref="ResyncEffectiveStatus"/> cannot fix this at write time —
    /// the cascade completes this level while the child's correlation is still open, so the guard
    /// no-ops, and the correlation is closed afterwards by cleanup with nothing left to restamp the
    /// column. The state function reports the own status (its descent finds no active correlation);
    /// without this arm a cancelled parent served <c>effectiveStatus: "A"</c> against the state
    /// function's <c>"C"</c> — measured on 15 pre-existing rows. The stale
    /// <see cref="EffectiveState"/> on the same rows is the same gap, one column over.
    /// </para>
    /// <para>
    /// Deliberately does NOT read <see cref="HasActiveSubFlow"/>, even though "active subflow ?
    /// propagated : own" reads like the more direct rule. The list query does not include child
    /// correlations (<c>EfCoreInstanceRepository.IncludeListData</c> loads <c>DataList</c> only), so
    /// that predicate is false for every list item and every parent sitting inside a subflow would
    /// report its own <c>Busy</c>. A columns-only rule answers identically on the single GET, the
    /// list and <c>GetInstanceTask</c>.
    /// </para>
    /// </remarks>
    public InstanceStatus GetEffectiveStatus =>
        Status.IsTerminal || EffectiveStatus.IsTerminal ? Status : EffectiveStatus;

    /// <summary>
    /// Strictly increasing notification number for this instance's <c>sub:state-changed</c> events,
    /// incremented inside the same transaction that publishes one. Travels on the event and is the
    /// receiver's ordering authority.
    /// </summary>
    /// <remarks>
    /// It exists because <c>ChangedAt</c> is a wall clock and two consecutive episodes of the same
    /// sub-item can run on different pods. Ordering the STATE dimension by a skewed clock is
    /// survivable — the next change corrects it — but the notification that takes an ancestor out of
    /// Busy is not: drop it and a client long-polling that ancestor waits on a chain that already
    /// finished. A counter written in the publisher's own transaction cannot be skewed.
    /// </remarks>
    public long SubStateNotificationSeq { get; private set; }

    /// <summary>
    /// Long-poll acknowledge token. Set when the pipeline pauses on entering a state whose
    /// <c>interaction.longPoll.terminate</c> is true; the State (long-poll) function surfaces the
    /// termination signal while this is non-null, and the pipeline resumes when the client
    /// acknowledges (or the fallback schedule fires). The token guards against double-resume:
    /// acknowledge and fallback compare-and-clear it so only one wins. Null when no long-poll
    /// acknowledge is pending.
    /// </summary>
    public Guid? LongPollAckToken { get; private set; }

    /// <summary>
    /// True when the aggregate was materialized with only the IsLatest data row (latest-only
    /// loading). History-dependent members fail fast in this mode instead of silently returning
    /// wrong answers; use the repository APIs (<c>FindDataByVersionAsync</c> for one version's row,
    /// <c>FindByIdentifierWithFullDataAsync</c> for the whole history) for version reads and
    /// line-targeted appends. Not persisted.
    /// </summary>
    public bool IsDataPartiallyLoaded { get; private set; }

    /// <summary>
    /// Marks the aggregate as latest-only loaded. Set by the repository right after
    /// materialization when latest-only instance loading is enabled.
    /// </summary>
    public void MarkDataPartiallyLoaded() => IsDataPartiallyLoaded = true;

    /// <summary>
    /// Completed at
    /// </summary>
    public DateTime? CompletedAt { get; private set; }

    public bool IsCompleted =>
        Status.Equals(InstanceStatus.Completed)
        || Status.Equals(InstanceStatus.Faulted)
        || Status.Equals(InstanceStatus.Passive);

    public bool IsBusy => Status.Equals(InstanceStatus.Busy);
    public bool IsActive => Status.Equals(InstanceStatus.Active);
    public bool IsSubFlow => this.ToFlowType() == WorkflowType.SubFlow;

    public bool IsSubItem => this.ToFlowType() == WorkflowType.SubFlow ||
                             this.ToFlowType() == WorkflowType.SubProcess;

    public bool HasActiveSubFlow =>
        _childCorrelations.Any(p => !p.IsCompleted && p.SubFlowType.Equals(SubFlowType.SubFlow));

    public TimeSpan? Duration { get; private set; }
    public List<string> Tags { get; private set; }

    /// <summary>
    /// Created at
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// When the instance last changed. The aggregate stamps it where a transition decides its outcome
    /// (<see cref="ChangeState"/>, <see cref="Complete"/>, <see cref="Cancel"/>, <see cref="Fault"/>,
    /// <see cref="MarkModified"/> at the end of a same-state hop), so it rides in the UPDATE that save
    /// sends. The set-based status writes in the repository and the instance-data writer (for
    /// <c>updateData</c>) stamp it in SQL. Aether's audit interceptor never does: it fills only a null
    /// value, and this one is set at birth.
    /// </summary>
    public DateTime? ModifiedAt { get; set; }

    /// <summary>
    /// Records that the instance changed now: stamps <see cref="ModifiedAt"/>. Persisted by the
    /// caller's next save of this aggregate, in the UPDATE it sends.
    /// </summary>
    public void MarkModified() => ModifiedAt = DateTime.UtcNow;
    
    /// <summary>
    /// Creator user identifier.
    /// </summary>
    public string? CreatedBy { get; set; }
    
    /// <summary>
    /// Creator behalf-of user identifier.
    /// </summary>
    public string? CreatedByBehalfOf { get; set; }
    
    /// <summary>
    /// Modifier user identifier.
    /// </summary>
    public string? ModifiedBy { get; set; }
    
    /// <summary>
    /// Modifier behalf-of user identifier.
    /// </summary>
    public string? ModifiedByBehalfOf { get; set; }

    public bool IsTransient { get; private set; }

    public ExtraPropertyDictionary ExtraProperties { get; private set; }

    private readonly List<InstanceIncident> _incidents = new();
    private readonly List<InstanceIncident> _pendingIncidents = new();
    private readonly List<InstanceIncident> _detachedIncidents = new();

    /// <summary>
    /// Coalescing state for <c>sub:state-changed</c>: the state this activation episode STARTED in,
    /// and whether it moved at all. In-memory only — never mapped, never persisted. Its lifetime is
    /// the tracked aggregate's, which is exactly one episode: the inline auto-chain reuses the same
    /// instance across its hops (<c>CreateFromPreloaded</c>), while every post-commit, retry or
    /// subflow-callback boundary loads a fresh one. See
    /// <see cref="PublishPendingSubStateChange"/>.
    /// </summary>
    private string? _pendingSubStateChangeFrom;
    private bool _hasPendingSubStateChange;

    /// <summary>
    /// Incidents materialized on this aggregate. A real child collection (table
    /// <c>InstanceIncidents</c>) that is <b>never</b> included by default — every load path leaves it
    /// empty and <see cref="IncidentsLoaded"/> false. Callers that need the unresolved incidents
    /// (resolve, upward fault payload, script context, state function) check
    /// <see cref="HasActiveIncident"/> first and load them through
    /// <c>IInstanceRepository.LoadActiveIncidentsAsync</c>. Kept internal so the collection is only
    /// reachable through the aggregate's own operations; EF binds it by name with field access.
    /// </summary>
    internal IReadOnlyCollection<InstanceIncident> Incidents => _incidents.AsReadOnly();

    /// <summary>
    /// Returns the incidents currently loaded on this aggregate — never the full history. Empty
    /// unless <c>LoadActiveIncidentsAsync</c> ran (unresolved rows) or incidents were added in this
    /// unit of work. Full history is served by <c>IInstanceIncidentRepository</c>.
    /// </summary>
    /// <remarks>
    /// Two sources, deliberately kept apart underneath: rows this unit of work owns (the EF
    /// navigation) and rows read back outside the change tracker (see
    /// <see cref="AcceptLoadedIncidents"/>). Readers do not care which is which; the aggregate does.
    /// </remarks>
    public IReadOnlyList<InstanceIncident> GetLoadedIncidents() =>
        _detachedIncidents.Count == 0
            ? _incidents.AsReadOnly()
            : _incidents.Concat(_detachedIncidents).OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).ToList();

    /// <summary>
    /// Incidents added through <see cref="AddIncident"/> that have not been persisted yet. Read by
    /// the repository so a new row is always inserted as <c>Added</c> — even when the aggregate
    /// itself is detached and EF's graph walk would otherwise mark a client-keyed child as
    /// <c>Modified</c>. A method, not a property: Aether's <c>TrackRelatedEntities</c> reflects over
    /// public <c>IEnumerable</c> properties at SaveChanges and would stamp the root's state onto
    /// these rows, and EF's convention discovery would turn a property into a second navigation.
    /// </summary>
    public IReadOnlyCollection<InstanceIncident> GetPendingIncidents() => _pendingIncidents.AsReadOnly();

    /// <summary>Forgets the pending incidents after the repository has persisted them.</summary>
    public void ClearPendingIncidents() => _pendingIncidents.Clear();

    /// <summary>
    /// Indicates whether the instance has at least one unresolved incident. A persisted,
    /// denormalized column on the instance row (partial index on <c>true</c>) maintained by
    /// <see cref="AddIncident"/> and <see cref="ResolveOpenIncidents"/>, so the hot path never has
    /// to touch the incidents table to answer it.
    /// </summary>
    public bool HasActiveIncident { get; private set; }

    /// <summary>
    /// Numeric MAJOR of the head data row (the <c>IsLatest</c> row); null while the instance has no data row or the
    /// head's version has no numeric triple (<see cref="InstanceDataVersionNumbers"/>).
    /// </summary>
    /// <remarks>
    /// The four <c>Data*</c> columns describe the head and are written ONLY by the InstanceData write service, in the
    /// same statement that inserts the row taking <c>IsLatest</c> (one transaction, every write path). EF never writes
    /// them on an update (after-save behaviour Ignore), so a detached whole-row save cannot put an older head back.
    /// A single-instance read trusts these columns; lists, filters and attribute indexes trust <c>IsLatest</c>.
    /// </remarks>
    public int? DataMajor { get; private set; }

    /// <summary>Numeric MINOR of the head data row; see <see cref="DataMajor"/>.</summary>
    public int? DataMinor { get; private set; }

    /// <summary>Numeric PATCH of the head data row; see <see cref="DataMajor"/>.</summary>
    public int? DataPatch { get; private set; }

    /// <summary>
    /// <see cref="InstanceData.Sequence"/> of the head data row; null while the instance has no data row. Changes on
    /// every write that moves the head, so it is the data term of the state, data and schema function fingerprints
    /// and of the instance GET ETag.
    /// </summary>
    public long? DataSequence { get; private set; }

    /// <summary>
    /// True once the unresolved incidents have been materialized on this aggregate (or the flag says
    /// there are none). Runtime-only marker, never persisted; guards
    /// <see cref="ResolveOpenIncidents"/> against silently resolving nothing.
    /// </summary>
    public bool IncidentsLoaded { get; private set; }

    /// <summary>
    /// Marks the unresolved incidents as loaded. Called by the repository after a tracked
    /// collection load, or when <see cref="HasActiveIncident"/> is false and no query was needed.
    /// </summary>
    public void MarkIncidentsLoaded() => IncidentsLoaded = true;

    /// <summary>
    /// Accepts incidents materialized outside the change tracker (no-tracking loads) and marks the
    /// aggregate as loaded. Rows already present (e.g. added in this unit of work) are not duplicated.
    /// </summary>
    public void AcceptLoadedIncidents(IReadOnlyList<InstanceIncident> incidents)
    {
        foreach (var incident in incidents.OrderBy(i => i.CreatedAt).ThenBy(i => i.Id))
        {
            if (_incidents.All(existing => existing.Id != incident.Id) &&
                _detachedIncidents.All(existing => existing.Id != incident.Id))
            {
                // NOT the EF navigation. These rows already exist in the database and are read
                // outside the change tracker, so putting them in `_incidents` would make every
                // DbContext that tracks this aggregate — including one that loaded it earlier, in
                // an outer unit of work — discover them as NEW children of a tracked root and
                // INSERT them again. That is a duplicate-key crash on the retry path, where the
                // aggregate is loaded by the ambient request scope and the incidents are loaded
                // inside a RequiresNew scope. Measured, then fixed.
                _detachedIncidents.Add(incident);
            }
        }

        IncidentsLoaded = true;
    }

    public void SetMetaData(ExtraPropertyDictionary data)
    {
        ExtraProperties = data;
    }

    /// <summary>
    /// Sets system-generated metadata for the instance.
    /// This method encapsulates the business logic for setting system metadata keys.
    /// </summary>
    /// <param name="isSync">Whether the instance is synchronous</param>
    /// <param name="callback">Callback URL for the instance</param>
    /// <param name="flowType">The workflow type code</param>
    /// <param name="userMetadata">Optional user-provided metadata to merge</param>
    public void SetInfoMetadata(bool isSync, string? callback, string flowType, ExtraPropertyDictionary? userMetadata = null)
    {
        var metadata = userMetadata ?? new ExtraPropertyDictionary();

        // Set system metadata - these are always set by the system
        metadata.TryAdd(DomainConsts.MetaDataKeys.Sync, isSync.ToString().ToLower());
        metadata.TryAdd(DomainConsts.MetaDataKeys.Callback, callback ?? string.Empty);
        metadata.TryAdd(DomainConsts.MetaDataKeys.FlowType, flowType);

        SetMetaData(metadata);

        // Write-once, and latched on IsTransient: that flag is set by the creating constructor and
        // is Ignore()d in the EF model, so it is true only on an aggregate that has never been
        // persisted. A stray SetInfoMetadata on a rehydrated aggregate therefore cannot reclassify
        // a stored row. Derived here rather than in Create() because the parent block only lands in
        // `metadata`, and only the three TryAdds above have finished populating it by this point.
        if (IsTransient)
        {
            Type = InstanceType.FromStartMetadata(metadata);
        }
    }

    private readonly List<InstanceData> _dataList = new();
    private readonly Lock _dataListLock = new(); // Thread-safe lock for data operations

    /// <summary>
    /// Child Correlations
    /// </summary>
    public IReadOnlyCollection<InstanceData> DataList => _dataList.AsReadOnly();

    private int _dataMemoCount = -1;
    private long? _dataMemoSequence;
    private InstanceData? _latestRowMemo;

    // A transition hop's in-memory data line and task journal, outside the EF model. Shared by
    // reference with every snapshot of this aggregate, so parallel branches merge into one head.
    private InstanceDataBuffer? _dataBuffer;
    private InstanceTaskJournal? _taskJournal;

    /// <summary>
    /// The in-memory data buffer of a transition hop: appends merge here and the hop's flush writes them as one
    /// version. Null when appends persist directly (the short funnel: <c>updateData</c>, subflow output mapping,
    /// publish, instance creation).
    /// </summary>
    public InstanceDataBuffer? DataBuffer => _dataBuffer;

    /// <summary>
    /// True when data appends of this aggregate are buffered in memory for the hop's flush — every hop except
    /// <c>updateData</c>. NOT the history mode: a <c>history: none</c> check reads <c>Workflow.SuppressesHistory</c>.
    /// </summary>
    public bool IsDataBuffered => _dataBuffer is not null;

    /// <summary>The task journal rows the running hop staged for its flush; null outside a hop.</summary>
    public InstanceTaskJournal? TaskJournal => _taskJournal;

    /// <summary>
    /// The <c>CurrentState</c> the instance row held when this aggregate's latest direct data write took the row lock
    /// — read in the lock statement itself, so it is the committed state at the moment of the write, not the state
    /// this aggregate was loaded in. Null until such a write. Outside the EF model. An <c>updateData</c> compares it
    /// with the state it evaluated its automatic transitions in: different means a chain moved the instance during
    /// the updateData, and the gate of the state it is actually in has to be rechecked.
    /// </summary>
    public string? StateAtLastDataWrite => _dataWriteNote.State;

    /// <summary>
    /// Records <see cref="StateAtLastDataWrite"/>; called by the data writer under the row lock. Shared with every
    /// snapshot, so a write a task branch makes on its snapshot is seen by the aggregate that runs the hop.
    /// </summary>
    public void NoteStateAtDataWrite(string? currentState) => _dataWriteNote.State = currentState;

    private DataWriteNote _dataWriteNote = new();

    private sealed class DataWriteNote
    {
        public volatile string? State;
    }

    /// <summary>
    /// Switches this aggregate to buffered data appends; idempotent, so an inline follow-up hop keeps the buffer.
    /// The current latest row becomes the buffer's base.
    /// </summary>
    public void EnableDataBuffering()
    {
        lock (_dataListLock)
        {
            _dataBuffer ??= new InstanceDataBuffer(LatestRowLocked());
        }
    }

    /// <summary>Gives this aggregate a task journal for the hop's flush; idempotent.</summary>
    public void EnableTaskJournal()
    {
        lock (_dataListLock)
        {
            _taskJournal ??= new InstanceTaskJournal();
        }
    }

    /// <summary>
    /// Throws away what a failed hop left on this aggregate outside the EF model: its data appends (the buffer rolls
    /// back to the last completed hop), its staged journal rows, the incidents it recorded and the events it raised.
    /// The fault takes what it writes (journal rows, incidents) BEFORE this runs; the hop's tracked changes are
    /// discarded by the hop committer.
    /// </summary>
    public void DiscardHop()
    {
        lock (_dataListLock)
        {
            _dataBuffer?.Rollback();
            _taskJournal?.Discard();
        }

        _pendingIncidents.Clear();
        ClearDomainEvents();
    }

    /// <summary>
    /// Latest data, exactly as stored — an <c>x-encryption.type: "encrypt"</c> field shows its token. A script opens its own
    /// instance's value with <see cref="DecryptAsync"/>.
    /// </summary>
    public dynamic? Data
    {
        get
        {
            lock (_dataListLock)
            {
                return LatestRowLocked()?.Attributes;
            }
        }
    }

    // Bound on the script snapshot by ScriptContextBuilder (and carried by CreateSnapshot): the protector and the flow schema
    // this instance's secret lives in. Never set on the live aggregate — nothing but a script decrypts on demand.
    private IInstanceDataProtector? _decryptor;
    private string? _decryptSchema;

    // One opened view per latest row: a script that decrypts several fields opens the row once.
    private InstanceData? _openedRow;
    private InstanceDataView? _openedView;

    /// <summary>Hands this snapshot's decryptor to <paramref name="target"/> (a refreshed snapshot of the same instance).</summary>
    internal void CopyDecryptionTo(Instance target)
    {
        if (target.Id != Id)
            return;
        target._decryptor = _decryptor;
        target._decryptSchema = _decryptSchema;
    }

    /// <summary>Lets <see cref="DecryptAsync"/> open this instance's own values (script snapshots only).</summary>
    internal void BindDecryption(IInstanceDataProtector protector, string? schema)
    {
        _decryptor = protector;
        _decryptSchema = schema;
    }

    /// <summary>
    /// Opens the <c>x-encryption.type: "encrypt"</c> value stored at <paramref name="path"/> (dot path) in THIS instance's
    /// latest data. Returns <c>null</c> when that path holds no token in the instance's own row — a plain field, an unknown
    /// path, or a token string passed as if it were a path — and when the value cannot be opened. A value that reached the
    /// script from anywhere else (a request body, a task response, another instance) is never decryptable through it.
    /// <para>
    /// <paramref name="cancellationToken"/> is used for this call only and never stored. The secret is usually cached (the
    /// pipeline preloads it); otherwise it is loaded through EF on a context of its own. A cancelled token throws
    /// <see cref="OperationCanceledException"/> — it is not caught here.
    /// </para>
    /// </summary>
    public async Task<string?> DecryptAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || _decryptor is null)
            return null;

        var row = LatestData;
        if (row is null || !EncryptedValueFormat.IsToken(EncryptedValueFormat.StringAt(row.Data.JsonElement, path)))
            return null;

        var view = ReferenceEquals(row, _openedRow) ? _openedView : null;
        if (view is null)
        {
            view = await _decryptor.UnprotectAsync(_decryptSchema, Id, row.Data, cancellationToken);
            _openedRow = row;
            _openedView = view;
        }

        return view.Undecryptable.Contains(path) ? null : EncryptedValueFormat.StringAt(view.Plain.JsonElement, path);
    }

    public InstanceData? LatestData
    {
        get
        {
            lock (_dataListLock)
            {
                return LatestRowLocked();
            }
        }
    }

    /// <summary>
    /// The head row: the <c>IsLatest</c> row with the highest <see cref="InstanceData.Sequence"/>. Memoized per list
    /// count and <see cref="DataSequence"/>: rows are only ever added (never removed), and every change of the head
    /// either adds a row or moves <see cref="DataSequence"/>.
    /// </summary>
    /// <remarks>
    /// Rows reach the list through <see cref="AcceptPersistedData"/> AND, on a tracked aggregate, through EF: relationship
    /// fixup when the write service attaches a row written through another aggregate (a script snapshot) sharing the
    /// DbContext, and identity resolution when a tracked query re-reads the instance with its data. Those paths add the
    /// row and nothing else — the previous head keeps <c>IsLatest</c> in memory and <see cref="DataSequence"/> still
    /// names it. The highest sequence among the <c>IsLatest</c> rows is the head regardless: every row that takes
    /// <c>IsLatest</c> is inserted with the instance's highest sequence + 1 under the row lock, and a row written below
    /// the head never carries <c>IsLatest</c>. The comparer decides only when no row has a sequence (an older cached
    /// shape, a hand-built test row).
    /// </remarks>
    private InstanceData? LatestRowLocked()
    {
        if (_dataBuffer?.PendingRow is { } pending)
            return pending;

        if (_dataMemoCount != _dataList.Count || _dataMemoSequence != DataSequence)
        {
            InstanceData? head = null;
            foreach (var row in _dataList)
            {
                if (row.IsLatest && row.Sequence > (head?.Sequence ?? 0))
                    head = row;
            }

            _latestRowMemo = head
                             ?? _dataList.OrderByDescending(x => x, InstanceDataVersionComparer.Instance).FirstOrDefault();
            _dataMemoCount = _dataList.Count;
            _dataMemoSequence = DataSequence;
        }
        return _latestRowMemo;
    }

    private readonly List<InstanceCorrelation> _childCorrelations = new();

    /// <summary>
    /// Child Correlations
    /// </summary> 
    public IReadOnlyCollection<InstanceCorrelation> ChildCorrelations => _childCorrelations.AsReadOnly();

    public IReadOnlyCollection<InstanceCorrelation> ActiveCorrelations =>
        _childCorrelations.Where(p => !p.IsCompleted).OrderBy(o => o.CreatedAt).ToList();

    public InstanceCorrelation? Subflow =>
        ChildCorrelations.FirstOrDefault(p => !p.IsCompleted && p.SubFlowType.Equals(SubFlowType.SubFlow));

    /// <summary>
    /// Fills <see cref="ChildCorrelations"/> on a <b>no-tracking</b> aggregate from correlation rows
    /// read by a separate query, producing exactly the shape the detail load's filtered include
    /// (<c>ChildCorrelations.Where(c =&gt; !c.IsCompleted)</c>) would: completed rows are ignored, open
    /// rows are added in <see cref="InstanceCorrelation"/> id order, and a row already present is not
    /// duplicated. It exists so a read path that needs the FULL correlation set (the state function)
    /// can read it once and derive the open subset, instead of paying a second round trip for the
    /// include, and so the read-only load can fetch the open set without the tracked-entity
    /// collection loader.
    /// </summary>
    /// <remarks>
    /// Never call it on a change-tracked aggregate: these rows already exist in the database, and a
    /// tracking DbContext would discover them as NEW children of a tracked root and insert them
    /// (compare <see cref="AcceptLoadedIncidents"/>, which keeps its rows off the navigation for the
    /// same reason). The repository's read-only finders are the only callers.
    /// Rows keep the order the caller read them in: the filtered include this replaces had no
    /// ordering of its own, and <c>FirstOrDefault</c> readers (<see cref="Subflow"/>, by-name
    /// lookups) must not see a different pick than before.
    /// </remarks>
    public void AcceptLoadedChildCorrelations(IEnumerable<InstanceCorrelation> correlations)
    {
        foreach (var correlation in correlations.Where(c => !c.IsCompleted))
        {
            if (_childCorrelations.All(existing => existing.Id != correlation.Id))
            {
                _childCorrelations.Add(correlation);
            }
        }
    }

    public Instance CreateSnapshot()
    {
        var snapshot = new Instance
        {
            Id = Id,
            IsTransient = IsTransient,
            CreatedAt = CreatedAt,
            ModifiedAt = ModifiedAt,
            Flow = Flow,
            FlowVersion = FlowVersion,
            Key = Key,
            Status = Status,
            // The projection travels with the snapshot: the script context's instance IS a snapshot
            // (ScriptContextBuilder), so omitting it left every script reading the constructor's
            // Active default instead of the client-visible status.
            EffectiveStatus = EffectiveStatus,
            // Same reason: the script context reads Type off the snapshot, so leaving it out would
            // make every .csx see the constructor's Root default regardless of how the instance
            // was actually started.
            Type = Type,
            CompletedAt = CompletedAt,
            CurrentState = CurrentState,
            CurrentStateType = CurrentStateType,
            CurrentStateSubType = CurrentStateSubType,
            EffectiveState = EffectiveState,
            EffectiveStateType = EffectiveStateType,
            EffectiveStateSubType = EffectiveStateSubType,
            Stage = Stage,
            Duration = Duration,
            Tags = [.. Tags],
            CreatedBy = CreatedBy,
            CreatedByBehalfOf = CreatedByBehalfOf,
            ModifiedBy = ModifiedBy,
            ModifiedByBehalfOf = ModifiedByBehalfOf,
            ExtraProperties = new ExtraPropertyDictionary(ExtraProperties),
            HasActiveIncident = HasActiveIncident,
            DataMajor = DataMajor,
            DataMinor = DataMinor,
            DataPatch = DataPatch,
            DataSequence = DataSequence,
            IncidentsLoaded = IncidentsLoaded
        };

        foreach (var data in _dataList)
        {
            snapshot._dataList.Add(data.CreateSnapshot());
        }

        // Carry the partial-load marker: a latest-only-loaded aggregate copies a one-entry
        // history into the snapshot, and without the marker FindData/GetVersionHistory on the
        // snapshot would return silently-wrong answers instead of failing fast.
        if (IsDataPartiallyLoaded)
        {
            snapshot.MarkDataPartiallyLoaded();
        }

        foreach (var correlation in _childCorrelations)
        {
            snapshot._childCorrelations.Add(correlation.CreateSnapshot());
        }

        // Shallow copy on purpose: snapshots are read-only projections (script context) and are
        // never handed to UpdateAsync, so sharing the incident objects is safe. Both sources are
        // copied into the snapshot's DETACHED list: a snapshot must never look like an aggregate
        // with new children to insert.
        snapshot._detachedIncidents.AddRange(GetLoadedIncidents());

        // A copy of a script snapshot (parallel branch, refresh) keeps the ability to decrypt its own values.
        snapshot._decryptor = _decryptor;
        snapshot._decryptSchema = _decryptSchema;

        // Shared by reference: every branch appends against one in-memory head and stages into one journal.
        snapshot._dataBuffer = _dataBuffer;
        snapshot._taskJournal = _taskJournal;
        snapshot._dataWriteNote = _dataWriteNote;

        return snapshot;
    }

    /// <summary>
    /// Completes the instance and publishes completion cleanup event.
    /// Sets the instance status to Completed and records the completion time.
    /// </summary>
    /// <param name="domain">The domain of the instance.</param>
    /// <param name="sync">Whether the completing pipeline chain runs with a synchronous caller (sync=true).</param>
    /// <param name="subItemData">
    /// The data a SubFlow/SubProcess hands to its parent, already opened by the caller
    /// (<c>ISubItemEventDataResolver</c>): the parent cannot open this instance's tokens. Null means the row as stored.
    /// </param>
    /// <param name="carriedHeaders">Filtered headers of the settling request, stamped only on the <see cref="InstanceSubCompletedEvent"/>; null when none.</param>
    /// <param name="publishCleanup">
    /// Whether to raise <see cref="InstanceCompletedCleanupEvent"/>. True (the default) unless the caller
    /// has PROVEN the cleanup has nothing to do — no active job left to cancel, no tracked resource lock,
    /// no job armed after this hop. The sub-item completion event is raised either way.
    /// See <c>docs/runtime/event-publish-modes.md#terminal-cleanup-events-are-conditional</c>.
    /// </param>
    public void Complete(string domain, bool sync = false, System.Text.Json.JsonElement? subItemData = null,
        Dictionary<string, string?>? carriedHeaders = null, bool publishCleanup = true)
    {
        Status = InstanceStatus.Completed;
        CompletedAt = DateTime.UtcNow;
        ModifiedAt = CompletedAt;
        Duration = CompletedAt - CreatedAt;
        ForceEffectiveFromOwnTerminalState();

        // Publish cleanup event to cancel all scheduled jobs
        var rootId = this.GetRootInstanceId();
        if (publishCleanup)
        {
            AddDistributedEvent(new InstanceCompletedCleanupEvent
            {
                InstanceId = Id,
                Domain = domain,
                Flow = Flow,
                Version = FlowVersion,
                CompletedAt = CompletedAt.Value,
                RootInstanceId = rootId != Id ? rootId : (Guid?)null
            });
        }

        // Publish completion event for SubItems (SubFlow or SubProcess)
        if (IsSubItem)
        {
            var latestData = LatestData;
            var contractInfo = ExtraProperties.ToSubFlowContractInfo();
            if (contractInfo.Id != Guid.Empty)
            {
                AddDistributedEvent(new InstanceSubCompletedEvent
                {
                    SubInstanceId = Id,
                    InstanceId = contractInfo.Id,
                    Domain = contractInfo.Domain,
                    Flow = contractInfo.Flow,
                    Version = contractInfo.Version,
                    CompletedState = GetCurrentState,
                    InstanceData = subItemData ?? latestData?.Data.JsonElement,
                    CompletedAt = CompletedAt.Value,
                    Duration = Duration,
                    RootInstanceId = rootId != Id ? rootId : (Guid?)null,
                    Sync = sync,
                    CarriedHeaders = carriedHeaders
                });
            }
        }
    }

    /// <summary>
    /// Marks the instance as faulted and publishes fault cleanup event.
    /// Also propagates fault downward to active SubFlow children and upward to the parent for direct SubItem faults.
    /// Correlations are intentionally kept open (not completed) so retry can cascade through them.
    /// </summary>
    /// <param name="domain">The domain of the instance.</param>
    /// <param name="sync">Whether the faulting pipeline chain runs with a synchronous caller (sync=true).</param>
    /// <param name="termination">Typed context for direct or parent-cascaded termination.</param>
    /// <param name="subItemData">See <see cref="Complete"/>: the data handed to the parent, opened by the caller.</param>
    /// <param name="carriedHeaders">See <see cref="Complete"/>: stamped only on the <see cref="InstanceSubFaultedEvent"/>.</param>
    /// <param name="publishCleanup">
    /// Whether to raise <see cref="InstanceFaultedCleanupEvent"/>; see <see cref="Complete"/>. The downward
    /// child-fault and upward sub-item events are raised either way.
    /// </param>
    public void Fault(string domain, bool sync = false, TerminationContext? termination = null,
        System.Text.Json.JsonElement? subItemData = null, Dictionary<string, string?>? carriedHeaders = null,
        bool publishCleanup = true)
    {
        var effectiveTermination = termination ?? TerminationContext.Direct(Id);
        var childTermination = effectiveTermination.AsParentCascade();
        Status = InstanceStatus.Faulted;
        CompletedAt = DateTime.UtcNow;
        ModifiedAt = CompletedAt;
        Duration = CompletedAt - CreatedAt;
        ResyncEffectiveStatus();

        var rootId = this.GetRootInstanceId();
        // FaultedAt must stay the CompletedAt written above: cancel-cleanup compares the two to skip a cleanup that
        // arrives after a retry or the reserved cancel took the instance out of this fault (vnext#1252).
        if (publishCleanup)
        {
            AddDistributedEvent(new InstanceFaultedCleanupEvent
            {
                InstanceId = Id,
                Domain = domain,
                Flow = Flow,
                Version = FlowVersion,
                FaultedAt = CompletedAt.Value,
                RootInstanceId = rootId != Id ? rootId : (Guid?)null
            });
        }

        // Downward: notify active SubFlow children to fault themselves
        foreach (var correlation in ActiveCorrelations
            .Where(c => c.SubFlowType.Equals(SubFlowType.SubFlow)))
        {
            AddDistributedEvent(new ChildSubflowFaultRequestedEvent
            {
                InstanceId = correlation.SubFlowInstanceId,
                ParentInstanceId = Id,
                Domain = correlation.SubFlowDomain,
                Flow = correlation.SubFlowName,
                Version = correlation.SubFlowVersion,
                FaultedAt = CompletedAt.Value,
                RootInstanceId = rootId != Id ? rootId : (Guid?)null,
                Termination = childTermination
            });
        }

        // Upward: direct SubItem termination only. Parent cascades never bounce back upward.
        if (IsSubItem && effectiveTermination.Origin == TerminationOrigin.Direct)
        {
            var subItemType = IsSubFlow ? SubItemType.SubFlow : SubItemType.SubProcess;
            // Both sources: a no-tracking load keeps the unresolved rows off the EF navigation.
            var activeIncident = IsSubFlow ? GetLoadedIncidents().LastOrDefault(i => !i.IsResolved) : null;
            var latestData = IsSubFlow ? LatestData : null;
            var contractInfo = ExtraProperties.ToSubFlowContractInfo();
            if (contractInfo.Id != Guid.Empty)
            {
                AddDistributedEvent(new InstanceSubFaultedEvent
                {
                    InstanceId = contractInfo.Id,
                    SubInstanceId = Id,
                    Domain = contractInfo.Domain,
                    Flow = contractInfo.Flow,
                    Version = contractInfo.Version,
                    FaultedState = GetCurrentState,
                    FaultedStateType = CurrentStateType.HasValue ? (int)CurrentStateType.Value : null,
                    FaultedStateSubType = CurrentStateSubType.HasValue ? (int)CurrentStateSubType.Value : null,
                    InstanceData = latestData is null ? null : subItemData ?? latestData.Data.JsonElement,
                    FaultedAt = CompletedAt.Value,
                    SubFlowName = Flow,
                    IncidentMessage = activeIncident?.Message,
                    IncidentErrorCode = activeIncident?.ErrorCode,
                    IncidentErrorLayer = activeIncident?.ErrorLayer,
                    IncidentStackTrace = activeIncident?.StackTrace,
                    IncidentStatusCode = activeIncident?.StatusCode,
                    IncidentTraceId = activeIncident?.TraceId,
                    IncidentTaskKey = activeIncident?.Task,
                    IncidentTransition = activeIncident?.Transition,
                    IncidentState = activeIncident?.State,
                    IncidentBoundaryAction = activeIncident?.BoundaryAction,
                    IncidentBoundaryLevel = activeIncident?.BoundaryLevel,
                    RootInstanceId = rootId != Id ? rootId : (Guid?)null,
                    Sync = sync,
                    SubItemType = subItemType,
                    TerminationOrigin = effectiveTermination.Origin,
                    InitiatorInstanceId = effectiveTermination.InitiatorInstanceId,
                    CascadeId = effectiveTermination.CascadeId,
                    CarriedHeaders = carriedHeaders
                });
            }
        }
    }
    /// <summary>
    /// Unfaults the instance, allowing it to be retried.
    /// Changes the status from Faulted to Active, clears completion time,
    /// and resolves every open incident.
    /// </summary>
    /// <remarks>
    /// The incidents must be materialized first (<c>IInstanceRepository.LoadActiveIncidentsAsync</c>)
    /// or <see cref="ResolveOpenIncidents"/> throws. When the aggregate was loaded outside a change
    /// tracker — the retry path — the resolutions also have to be written explicitly through
    /// <c>IInstanceIncidentRepository.ResolveAllAsync</c>; the in-memory <c>Resolve()</c> alone
    /// persists nothing there.
    /// </remarks>
    /// <returns>True if the instance was successfully unfaulted, false if it was not in Faulted state.</returns>
    public bool Unfault()
    {
        if (!Status.Equals(InstanceStatus.Faulted))
            return false;
 
        Status = InstanceStatus.Active;
        CompletedAt = null;
        Duration = null;
        ResyncEffectiveStatus();
        ResolveOpenIncidents();
        return true;
    }

    /// <summary>
    /// Records an error boundary incident on this instance. The incident becomes a pending child
    /// row (persisted by the repository on the next update) and, when unresolved, raises
    /// <see cref="HasActiveIncident"/>. History is unbounded — nothing is pruned.
    /// </summary>
    public void AddIncident(InstanceIncident incident)
    {
        ArgumentNullException.ThrowIfNull(incident);

        incident.InstanceId = Id;
        _incidents.Add(incident);
        _pendingIncidents.Add(incident);

        if (!incident.IsResolved)
            HasActiveIncident = true;
    }

    /// <summary>
    /// Resolves EVERY unresolved incident materialized on this aggregate and recomputes
    /// <see cref="HasActiveIncident"/>. Called on successful retry (<see cref="Unfault"/>) and when
    /// an error-boundary transition completes without a new fault.
    /// </summary>
    /// <remarks>
    /// Set-based on purpose. One failure can leave more than one open row — a job-timeout recovery
    /// on top of a boundary incident, a boundary transition that faults on its own, a parent taking
    /// a subflow fault while it already carries one — and resolving only the newest left
    /// <see cref="HasActiveIncident"/> stuck true on an instance that had recovered and completed.
    /// A client rendering "why is this instance stuck?" then showed a stale reason on a healthy
    /// instance.
    /// </remarks>
    /// <returns>The incidents this call resolved, oldest first; empty when nothing was open.</returns>
    /// <exception cref="InvalidOperationException">
    /// The flag says an incident is active but the unresolved incidents were never loaded on this
    /// aggregate — resolving would silently do nothing and leave the flag stuck. Call
    /// <c>IInstanceRepository.LoadActiveIncidentsAsync</c> first.
    /// </exception>
    public IReadOnlyList<InstanceIncident> ResolveOpenIncidents()
    {
        var loaded = GetLoadedIncidents();

        // An empty list satisfies All(IsResolved), so a flag-only aggregate — which is what every
        // default load path produces — fails fast instead of quietly resolving nothing.
        if (HasActiveIncident && !IncidentsLoaded && loaded.All(i => i.IsResolved))
        {
            throw new InvalidOperationException(
                $"Instance {Id} has an active incident but the unresolved incidents are not loaded on this aggregate. " +
                "Call IInstanceRepository.LoadActiveIncidentsAsync before resolving.");
        }

        var open = loaded.Where(i => !i.IsResolved).ToList();
        foreach (var incident in open)
        {
            incident.Resolve();
        }

        // Recomputed from the same snapshot rather than hard-set to false, so a partially
        // materialized aggregate can never claim the flag is clear.
        HasActiveIncident = loaded.Any(i => !i.IsResolved);
        return open;
    }

    /// <summary>
    /// True when the incident is a row read outside the change tracker, so the in-memory
    /// <c>Resolve()</c> will not be written by the graph.
    /// </summary>
    /// <remarks>
    /// The retry path no longer asks: it persists resolutions unconditionally through
    /// <c>IInstanceIncidentRepository.ResolveAllAsync</c>, which is idempotent and correct for
    /// tracked and detached rows alike. Kept because it is the only way to tell the two sources
    /// apart from outside the aggregate.
    /// </remarks>
    public bool IsDetachedIncident(InstanceIncident incident) =>
        _detachedIncidents.Any(existing => ReferenceEquals(existing, incident));
    /// <summary>
    /// Cancels the instance and publishes a cancellation event.
    /// Sets the instance status to Canceled and records the completion time.
    /// </summary>
    /// <param name="domain">The domain of the instance.</param>
    /// <param name="sync">Whether the canceling pipeline chain runs with a synchronous caller.</param>
    /// <param name="termination">Typed context for direct or parent-cascaded termination.</param>
    /// <param name="carriedHeaders">See <see cref="Complete"/>: stamped only on the <see cref="InstanceSubCanceledEvent"/>.</param>
    public void Cancel(string domain, bool sync = false, TerminationContext? termination = null,
        Dictionary<string, string?>? carriedHeaders = null)
    {
        var effectiveTermination = termination ?? TerminationContext.Direct(Id);
        var childTermination = effectiveTermination.AsParentCascade();
        Status = InstanceStatus.Completed;
        CompletedAt = DateTime.UtcNow;
        ModifiedAt = CompletedAt;
        Duration = CompletedAt - CreatedAt;
        ForceEffectiveFromOwnTerminalState();

        // Publish cancellation event - event handler will handle cleanup (jobs, correlations)
        var rootId = this.GetRootInstanceId();
        AddDistributedEvent(new InstanceCanceledEvent
        {
            InstanceId = Id,
            Domain = domain,
            Flow = Flow,
            Version =   FlowVersion,
            CanceledState = GetCurrentState,
            CanceledAt = CompletedAt.Value,
            Duration = Duration,
            RootInstanceId = rootId != Id ? rootId : (Guid?)null
        });

        if (IsSubItem && effectiveTermination.Origin == TerminationOrigin.Direct)
        {
            var contractInfo = ExtraProperties.ToSubFlowContractInfo();
            if (contractInfo.Id != Guid.Empty)
            {
                AddDistributedEvent(new InstanceSubCanceledEvent
                {
                    InstanceId = contractInfo.Id,
                    SubInstanceId = Id,
                    Domain = contractInfo.Domain,
                    Flow = contractInfo.Flow,
                    Version = contractInfo.Version,
                    CanceledState = GetCurrentState,
                    CanceledAt = CompletedAt.Value,
                    RootInstanceId = rootId != Id ? rootId : (Guid?)null,
                    SubItemType = IsSubFlow ? SubItemType.SubFlow : SubItemType.SubProcess,
                    Sync = sync,
                    TerminationOrigin = effectiveTermination.Origin,
                    InitiatorInstanceId = effectiveTermination.InitiatorInstanceId,
                    CascadeId = effectiveTermination.CascadeId,
                    CarriedHeaders = carriedHeaders
                });
            }
        }

        foreach (var correlation in ActiveCorrelations)
        {
            correlation.ApplyTerminalOutcome(SubItemTerminalOutcome.Canceled, CompletedAt.Value);
            AddDistributedEvent(new ChildSubflowCancelRequestedEvent
            {
                ParentInstanceId = correlation.ParentInstanceId,
                InstanceId = correlation.SubFlowInstanceId,
                Domain = correlation.SubFlowDomain,
                Flow = correlation.SubFlowName,
                CompletedAt = correlation.CompletedAt!.Value,
                Version = correlation.SubFlowVersion,
                RootInstanceId = rootId != Id ? rootId : (Guid?)null,
                Termination = childTermination
            });
        }
    }

    /// <summary>
    /// Sets the instance status to Busy.
    /// This is typically called when a transition is being processed to prevent concurrent modifications.
    /// </summary>
    public void Busy()
    {
        if (IsCompleted)
            return;

        Status = InstanceStatus.Busy;
    }

    /// <summary>
    /// Arms the long-poll acknowledge marker with the supplied token (pipeline paused on state entry).
    /// </summary>
    public void ArmLongPollAck(Guid token) => LongPollAckToken = token;

    /// <summary>
    /// Clears the long-poll acknowledge marker (acknowledge received or fallback resumed).
    /// </summary>
    public void ClearLongPollAck() => LongPollAckToken = null;

    /// <summary>
    /// True while a long-poll acknowledge is pending (the pipeline is paused on state entry).
    /// </summary>
    public bool IsAwaitingLongPollAck => LongPollAckToken.HasValue;

    /// <summary>
    /// Sets the instance status to Active.
    /// This is typically called when a transition processing is completed successfully.
    /// </summary>
    public void Active()
    {
        if (IsCompleted)
            return;

        Status = InstanceStatus.Active;
    }

    /// <summary>
    /// Determines whether this instance should publish a completion event.
    /// This is typically true for SubItems (SubFlow or SubProcess) that have completed.
    /// </summary>
    public bool ShouldPublishCompletionEvent()
    {
        return IsSubItem && IsCompleted;
    }

    public void AddCorrelation(InstanceCorrelation correlation)
    {
        _childCorrelations.Add(correlation);
        if (correlation.SubFlowType.Equals(SubFlowType.SubFlow))
        {
            Busy();
        }
    }

    /// <summary>
    /// Finds a correlation by SubFlow instance ID.
    /// </summary>
    /// <param name="subInstanceId">The SubFlow instance ID to find</param>
    /// <returns>The correlation if found, otherwise null</returns>
    public InstanceCorrelation? FindCorrelationBySubInstanceId(Guid subInstanceId)
    {
        return _childCorrelations.FirstOrDefault(c => c.SubFlowInstanceId == subInstanceId);
    }

    /// <summary>
    /// Completes a correlation for the given SubFlow instance ID.
    /// Marks the correlation as completed and returns it.
    /// If the correlation is a SubFlow type, sets the instance to Active status.
    /// </summary>
    /// <param name="subInstanceId">The SubFlow instance ID to complete</param>
    /// <returns>The completed correlation if found and not already completed, otherwise null</returns>
    public InstanceCorrelation? CompleteCorrelation(Guid subInstanceId)
    {
        return CompleteCorrelation(subInstanceId, SubItemTerminalOutcome.Completed);
    }

    /// <summary>
    /// Completes a correlation for the given SubFlow instance ID with a terminal outcome.
    /// </summary>
    /// <param name="subInstanceId">The SubFlow instance ID to complete</param>
    /// <param name="outcome">The terminal outcome to persist</param>
    /// <param name="completedAt">The completion timestamp, or the current UTC time when omitted</param>
    /// <returns>The completed correlation when the outcome is first applied, otherwise null</returns>
    public InstanceCorrelation? CompleteCorrelation(
        Guid subInstanceId,
        SubItemTerminalOutcome outcome,
        DateTime? completedAt = null)
    {
        var correlation = FindCorrelationBySubInstanceId(subInstanceId);
        if (correlation == null || correlation.IsCompleted)
        {
            return null;
        }

        correlation.ApplyTerminalOutcome(outcome, completedAt ?? DateTime.UtcNow);

        // NOTE: Do NOT call Active() here for SubFlow type.
        // The parent must remain Busy until ClearBusyOnResumeStep runs in ResumePipelineAsync.
        // Transitioning to Active here would cause the state endpoint to return Active
        // during the processing window between correlation completion and pipeline resume,
        // falsely signaling to clients that the flow is no longer busy.

        return correlation;
    }

    /// <summary>
    /// Reverts a previously completed correlation for the given SubFlow instance ID.
    /// Marks the correlation as incomplete and returns it.
    /// If the correlation is a SubFlow type, sets the instance back to Busy status.
    /// </summary>
    /// <param name="subInstanceId">The SubFlow instance ID to revert</param>
    /// <returns>The reverted correlation if found and was completed, otherwise null</returns>
    public InstanceCorrelation? RevertCorrelation(Guid subInstanceId)
    {
        var correlation = FindCorrelationBySubInstanceId(subInstanceId);
        if (correlation == null || !correlation.IsCompleted)
        {
            return null;
        }

        correlation.Revert();

        // If this is a SubFlow (blocking), set instance back to Busy
        if (correlation.SubFlowType.Equals(SubFlowType.SubFlow))
        {
            Busy();
        }

        return correlation;
    }

    /// <summary>
    /// Sets the instance key. A change stamps <see cref="ModifiedAt"/>, riding the UPDATE the column
    /// causes anyway.
    /// </summary>
    public void SetKey(string key)
    {
        key = Check.NotNullOrWhiteSpace(key, nameof(key), InstanceConstants.MaxKeyLength);
        if (string.Equals(Key, key, StringComparison.Ordinal))
            return;

        Key = key;
        MarkModified();
    }

    /// <summary>
    /// Sets the instance stage label. Accepts null to clear. A change stamps <see cref="ModifiedAt"/>:
    /// the column is written anyway, so the stamp costs nothing — and an updateData that changes only
    /// the stage writes no data row that could carry it.
    /// </summary>
    /// <param name="stage">Stage value (max <see cref="InstanceConstants.MaxStageLength"/> characters), or null.</param>
    public void SetStage(string? stage)
    {
        stage = Check.Length(stage, nameof(stage), InstanceConstants.MaxStageLength);
        if (string.Equals(Stage, stage, StringComparison.Ordinal))
            return;

        Stage = stage;
        MarkModified();
    }

    private void SetState(string currentState)
    {
        CurrentState = Check.Length(currentState, nameof(currentState), StateConstants.MaxKeyLength);
    }

    /// <summary>
    /// Writes <see cref="EffectiveStatus"/> explicitly. Used by the propagation edges that know the
    /// chain's shape: the busy walk (top-down, synchronous) stamps every visited level with the
    /// leaf's resulting status, and the sub-item's upward notification stamps the ancestor with the
    /// status the child settled into.
    /// </summary>
    /// <param name="effectiveStatus">The status a client polling this instance would observe.</param>
    public void SetEffectiveStatus(InstanceStatus effectiveStatus)
    {
        EffectiveStatus = effectiveStatus ?? throw new ArgumentNullException(nameof(effectiveStatus));
    }

    /// <summary>
    /// Re-derives <see cref="EffectiveStatus"/> from this instance's own <see cref="Status"/>, which
    /// is the visible status only while no active SubFlow owns it. Mirrors the EffectiveState rule
    /// in <c>ChangeState</c> and, like it, reads <see cref="HasActiveSubFlow"/> — so call it only
    /// where the child correlations are known to be loaded (the pipeline aggregate and the terminal
    /// mutators). A status flip on a lean, correlation-less load must go through the repository's
    /// set-based CAS instead.
    /// </summary>
    /// <remarks>
    /// Public because the SubFlow terminal paths need it too: they reset <see cref="EffectiveState"/>
    /// back to this instance's own state when a child terminates, and the status projection has to
    /// come back with it — otherwise the column keeps the child's <c>C</c>/<c>F</c> until this
    /// level's next settle, which is fingerprint material describing a chain that has already
    /// closed. A second still-open SubFlow correlation makes it a no-op, so the surviving child
    /// keeps owning the projection.
    /// </remarks>
    public void ResyncEffectiveStatus()
    {
        if (!HasActiveSubFlow)
        {
            EffectiveStatus = Status;
        }
    }

    /// <summary>
    /// Re-derives the whole effective projection — state, state type and state sub type — from this
    /// instance's OWN current state. The state twin of <see cref="ResyncEffectiveStatus"/>, and it
    /// carries the same <see cref="HasActiveSubFlow"/> guard for the same reason: a second
    /// still-open SubFlow correlation must keep owning the projection.
    /// </summary>
    /// <remarks>
    /// The SubFlow terminal paths call this instead of <see cref="SetEffectiveState"/>, which writes
    /// only the state key. Leaving the type/sub-type pair behind made a parent carry a finished
    /// child's <c>StateSubType.Human</c> forever: the sub type has no other reset writer, and the
    /// resume re-enters the pipeline at <c>ClearBusyOnResumeStep</c> (order 79), past
    /// <c>ChangeStateStep</c> (50) — so the resume hop itself never rewrites it, and a parent whose
    /// SubFlow state waits for a human or an event never reaches another <see cref="ChangeState"/>
    /// at all. The stale pair is served as <c>metadata.effectiveState*</c>, feeds the script rule
    /// context, and made the <c>human-task</c> list offer tasks that had already been completed.
    ///
    /// <see cref="CurrentStateType"/> and <see cref="CurrentStateSubType"/> are written
    /// unconditionally by <see cref="ChangeState"/>, so they always describe this instance's own
    /// state and no workflow definition needs to be resolved here.
    /// </remarks>
    public void ResyncEffectiveStateFromCurrent()
    {
        if (HasActiveSubFlow)
            return;

        SetEffectiveState(GetCurrentState);
        EffectiveStateType = CurrentStateType;
        EffectiveStateSubType = CurrentStateSubType;
    }

    /// <summary>
    /// Writes the whole effective projection — status, state, state type and state sub type — from
    /// this instance's own values, WITHOUT the <see cref="HasActiveSubFlow"/> guard the two resync
    /// methods carry. Only the terminal transitions that can never be resumed may call it.
    /// </summary>
    /// <remarks>
    /// <see cref="ResyncEffectiveStatus"/> is a no-op while a SubFlow correlation is open, and the
    /// cancel/fault cascade closes those correlations AFTER the level completes — so a parent
    /// cancelled mid-subflow kept a live child's <c>A</c> in the raw column forever.
    /// <see cref="GetEffectiveStatus"/> already clamps that away for readers, so this changes no
    /// served value; what it repairs is the raw column, which is the filter and sort target
    /// (<c>effectiveStatus</c> in instance queries) and fingerprint material.
    ///
    /// Deliberately NOT called from <see cref="Fault"/>: <see cref="Unfault"/> brings a faulted
    /// instance back to Active while its child may still be running, and nothing could restore the
    /// child's projection afterwards — the correlation carries a state key and a terminal outcome,
    /// never a live status. Faulted instances keep relying on the clamp.
    /// </remarks>
    private void ForceEffectiveFromOwnTerminalState()
    {
        EffectiveStatus = Status;
        SetEffectiveState(GetCurrentState);
        EffectiveStateType = CurrentStateType;
        EffectiveStateSubType = CurrentStateSubType;
    }

    /// <summary>
    /// Sets the effective state (external world state).
    /// Called when state changes or when SubFlow state is propagated to parent.
    /// </summary>
    /// <param name="effectiveState">The new effective state</param>
    public void SetEffectiveState(string effectiveState)
    {
        EffectiveState = Check.Length(effectiveState, nameof(effectiveState), StateConstants.MaxKeyLength);
    }

    /// <summary>
    /// Propagates the EffectiveState to parent instance.
    /// Updates this instance's EffectiveState and publishes an event to notify parent if this is a SubFlow.
    /// This enables recursive propagation of EffectiveState up the parent chain.
    /// </summary>
    /// <param name="effectiveState">The new effective state to propagate</param>
    /// <param name="stateType">The type of the new effective state</param>
    /// <param name="stateSubType">The subtype of the new effective state</param>
    /// <remarks>
    /// This method does NOT change CurrentState - only EffectiveState is updated.
    /// This method does NOT change Status - status management happens in ChangeState only.
    /// Used by parent instances to reflect the deepest active SubFlow's state.
    /// The recursion happens through event-driven propagation:
    /// 1. Child updates its EffectiveState
    /// 2. If child is also a SubFlow, it publishes event to its parent
    /// 3. Parent receives event and calls this method again
    /// 4. Chain continues until root parent is reached
    /// 
    /// Idempotency: If EffectiveState already matches the target state and types, no update or event is triggered.
    /// This prevents duplicate events and unnecessary processing.
    /// </remarks>
    public void PropagateEffectiveStateToParent(string effectiveState, StateType stateType, StateSubType stateSubType)
        => PropagateEffectiveStateToParent(effectiveState, stateType, stateSubType, childStatus: null);

    /// <summary>
    /// Applies a sub-item's reported state AND its effective status to this instance's projection,
    /// then carries the change one level further up when this instance is itself a SubFlow.
    /// </summary>
    /// <param name="childStatus">
    /// The status the sub-item came to rest in, or null when the notification reported none (a
    /// publisher that predates the field) — then the projection keeps whatever it holds rather than
    /// guessing.
    /// </param>
    /// <remarks>
    /// The status is why the early return below is not on the state alone. A sub-item can come to
    /// rest in the state it started in — a <c>$self</c> shared transition, a retry — and returning
    /// early there would leave every ancestor projecting the Busy the accept stamped on the way
    /// down, with nothing later to clear it.
    /// </remarks>
    public void PropagateEffectiveStateToParent(
        string effectiveState,
        StateType stateType,
        StateSubType stateSubType,
        InstanceStatus? childStatus)
    {
        var currentEffectiveState = GetEffectiveState;

        var stateMoved = currentEffectiveState != effectiveState
                         || EffectiveStateType != stateType
                         || EffectiveStateSubType != stateSubType;
        var statusMoved = childStatus is not null && !EffectiveStatus.Equals(childStatus);

        // Idempotency: nothing observable changed for this level, so nothing travels further up.
        if (!stateMoved && !statusMoved)
        {
            return;
        }

        if (stateMoved)
        {
            SetEffectiveState(effectiveState);
            EffectiveStateType = stateType;
            EffectiveStateSubType = stateSubType;
        }

        if (statusMoved)
        {
            EffectiveStatus = childStatus!;
        }

        // IMPORTANT: Do NOT modify Status here - status management happens in ChangeState only

        // If this instance is also a SubFlow, propagate upward to its parent
        if (IsSubFlow)
        {
            PublishSubStateChangedEvent(currentEffectiveState, effectiveState);
        }
    }

    /// <summary>
    /// Publishes an event to notify the parent instance about SubFlow state change.
    /// This enables cross-domain communication for state synchronization.
    /// </summary>
    /// <param name="previousState">The previous state before the change</param>
    /// <param name="newState">The new state after the change</param>
    /// <returns><c>true</c> when an event was raised.</returns>
    private bool PublishSubStateChangedEvent(string previousState, string newState)
    {
        // A notification reporting this instance's terminal Completed status (finish state, cancel,
        // exit — Complete() and Cancel() both write Completed) is NOT raised: no outbox row, no
        // sequence number. The terminal event raised in the same commit (InstanceSubCompletedEvent /
        // InstanceSubCanceledEvent) owns that transition, and no reader ever applied this one — the
        // post-commit relay declined it and SubflowStateService dropped it unread.
        // Those receiver-side guards (SubStateTerminalStatus) stay on purpose: during a rolling
        // deploy an older publisher, or an outbox row written before this change, still delivers one.
        // Faulted never reaches here (TransitionSettlement excludes it); non-terminal statuses publish.
        if (EffectiveStatus.Equals(InstanceStatus.Completed))
            return false;

        var contractInfo = ExtraProperties.ToSubFlowContractInfo();
        if (contractInfo.Id != Guid.Empty)
        {
            var rootId = this.GetRootInstanceId();
            SubStateNotificationSeq++;
            AddDistributedEvent(new InstanceSubStateChangedEvent
            {
                ParentInstanceId = contractInfo.Id,
                SubInstanceId = Id,
                Domain = contractInfo.Domain,
                Flow = contractInfo.Flow,
                Version = contractInfo.Version,
                NewState = newState,
                PreviousState = previousState,
                NewStateType = (int)(EffectiveStateType ?? StateType.Intermediate),
                NewStateSubType = (int)(EffectiveStateSubType ?? StateSubType.None),
                ChangedAt = DateTime.UtcNow,
                // What the ancestors must project for this sub-item. At a rest point the sub-item
                // owns its own visible status (a level with an open SubFlow correlation does not
                // publish here at all), so EffectiveStatus and Status agree.
                NewStatus = EffectiveStatus.Code,
                NotificationSeq = SubStateNotificationSeq,
                RootInstanceId = rootId != Id ? rootId : (Guid?)null
            });
            return true;
        }

        return false;
    }

    /// <summary>
    /// Moves the instance to <paramref name="state"/>. Like <see cref="SetStage"/>, <see cref="SetKey"/> and
    /// <see cref="AddTags"/>, it stamps <see cref="ModifiedAt"/> only when it changes something: when the state
    /// actually moves, the stamp rides the UPDATE that writes the new state. A same-state call changes no column
    /// and stamps nothing; the caller decides which write of its hop carries that hop's stamp.
    /// </summary>
    /// <param name="state">The state entered; may be the current one (a <c>$self</c> transition).</param>
    /// <returns><c>true</c> when the state moved.</returns>
    public bool ChangeState(State state)
    {
        var previousState = GetCurrentState;
        var moved = !string.Equals(previousState, state.Key, StringComparison.Ordinal);
        SetState(state.Key);

        if (moved)
            MarkModified();

        CurrentStateType = state.StateType;
        CurrentStateSubType = state.SubType;

        // Domain Logic: Update EffectiveState with type and subtype if no active SubFlow
        if (!HasActiveSubFlow)
        {
            SetEffectiveState(state.Key);
            EffectiveStateType = state.StateType;
            EffectiveStateSubType = state.SubType;
        }
        
        // Domain Logic: Automatically set Status to Busy for Busy subtype states
        if (state.SubType == StateSubType.Busy && !IsCompleted)
        {
            Status = InstanceStatus.Busy;
            ResyncEffectiveStatus();
        }

        // Domain Logic: Arm the SubFlow state notification — do NOT publish it here.
        // A same-state change ($self target) is not a state change; arming it would emit a
        // sub:state-changed with previous == new on every self transition.
        //
        // The event is COALESCED to the activation episode's rest point (see
        // PublishPendingSubStateChange). An auto-chain crossing A→B→C→D is one episode with one
        // observable outcome, D; the parent can act on nothing in between, because the chain has
        // not stopped. Emitting per hop made this the runtime's highest-volume signal — measured at
        // 6 facts per 908 ms chain against a ~1.3 s delivery, with 7.5% of deliveries writing
        // nothing at the receiver — and moved the parent's state-function ETag on every hop, so a
        // long-polling client woke for states it could not use.
        if (IsSubFlow && moved)
        {
            _pendingSubStateChangeFrom ??= previousState;
            _hasPendingSubStateChange = true;
        }

        return moved;
    }

    /// <summary>
    /// Publishes the coalesced <c>sub:state-changed</c> for the activation episode that just ended,
    /// if any state change happened during it. Called once, at the episode's REST POINT — the
    /// instance became Active, reached a finish state, or deliberately rests Busy (a parked
    /// auto-gate, a Busy-subtype state). Callers must invoke it inside the unit of work that
    /// persists the state, so the event and the state it describes commit together.
    /// <para>
    /// A finish-state rest point (complete, cancel, exit) consumes the pending change but raises
    /// nothing: the instance is Completed and its terminal event carries that to the parent. See
    /// <c>docs/runtime/event-publish-modes.md#substate-changed-is-emitted-once-per-activation-episode</c>.
    /// </para>
    /// <para>
    /// The instance's own creation is its own such point: it is pre-positioned into the initial
    /// state and committed in a unit of work that has no settlement, so
    /// <c>InstanceCommandAppService</c> flushes it there. That matters for a child whose start
    /// transition targets its own initial state — nothing moves afterwards, so this is the only
    /// notification the parent ever gets for it.
    /// </para>
    /// </summary>
    /// <param name="statusChanged">
    /// True when this episode also moved the instance's own status — in practice, when the
    /// settlement's Busy→Active CAS actually flipped. It is what closes the hole a state-only
    /// trigger leaves: an episode that ends in the state it started in (a <c>$self</c> shared
    /// transition, a retry landing back in the same state) publishes nothing, and the ancestors
    /// that the accept stamped Busy on the way down would sit at Busy forever, with the client
    /// long-polling a chain that has already come to rest. Nothing later moves them — which is why
    /// this is the one residual failure that does not self-heal.
    /// </param>
    /// <returns><c>true</c> when an event was published.</returns>
    public bool PublishPendingSubStateChange(bool statusChanged = false)
    {
        var previousState = _pendingSubStateChangeFrom ?? string.Empty;
        var hadPendingState = _hasPendingSubStateChange;
        _pendingSubStateChangeFrom = null;
        _hasPendingSubStateChange = false;

        if (!hadPendingState && !statusChanged)
            return false;

        if (!IsSubFlow)
            return false;

        var newState = GetCurrentState;

        // The chain came back to where it started: nothing was published in between, so from the
        // parent's point of view the STATE did not move. The status still may have — and then the
        // notification is the only thing that releases the ancestors' projection.
        var stateMoved = hadPendingState
                         && !string.Equals(previousState, newState, StringComparison.Ordinal);
        if (!stateMoved && !statusChanged)
            return false;

        // The pending change is consumed either way: a terminal Completed rest point raises nothing
        // (see PublishSubStateChangedEvent) and must not leak into a later episode — there is none.
        return PublishSubStateChangedEvent(stateMoved ? previousState : newState, newState);
    }

    public void AddTags(string[]? tags)
    {
        tags ??= [];

        var changed = Tags.RemoveAll(existingTag => !tags.Contains(existingTag)) > 0;

        foreach (var tag in tags)
        {
            if (!Tags.Contains(tag))
            {
                Tags.Add(tag);
                changed = true;
            }
        }

        // A changed tag set is written anyway; the ModifiedAt stamp rides the same UPDATE.
        if (changed)
            MarkModified();
    }

    /// <summary>
    /// Accepts a row the <see cref="IInstanceDataWriteService"/> just persisted (or found) into
    /// this aggregate's in-memory data list, keeping the single-latest invariant. Id-idempotent:
    /// EF relationship fixup may have already attached the row when the service shares this
    /// aggregate's DbContext — a second accept is a no-op. Snapshot aggregates receive a
    /// detached copy from the caller, never the tracked entity itself.
    /// </summary>
    internal void AcceptPersistedData(InstanceData row)
    {
        lock (_dataListLock)
        {
            // The buffered pending row is not persisted: it never enters the EF navigation.
            if (_dataBuffer?.IsPendingRow(row.Id) == true)
                return;

            if (row.IsLatest)
                AcceptPersistedHead(row);

            if (_dataList.Any(d => d.Id == row.Id))
            {
                if (row.IsLatest)
                {
                    foreach (var other in _dataList.Where(d => d.IsLatest && d.Id != row.Id))
                    {
                        other.MarkAsNotLatest();
                    }
                }

                return;
            }

            if (row.IsLatest)
            {
                foreach (var other in _dataList.Where(d => d.IsLatest))
                {
                    other.MarkAsNotLatest();
                }
            }

            _dataList.Add(row);
        }
    }

    /// <summary>
    /// Mirrors the head columns the write service just persisted for <paramref name="row"/> (it took
    /// <c>IsLatest</c>) onto this aggregate. Called only by that service, after the statement that wrote them.
    /// </summary>
    internal void AcceptPersistedHead(InstanceData row)
    {
        DataMajor = row.Major;
        DataMinor = row.Minor;
        DataPatch = row.Patch;
        DataSequence = row.Sequence;
    }

    /// <summary>
    /// Finds instance data by version.
    /// Delegates version resolution to <see cref="InstanceDataVersionComparer.FindBestMatch"/> for consistency.
    /// </summary>
    /// <param name="version">Version string to search for (null, empty, or "latest" returns the highest version)</param>
    /// <returns>The matching InstanceData or null if not found</returns>
    /// <remarks>
    /// Supports multiple version formats:
    /// <list type="bullet">
    ///     <item><description>null/empty or "latest": Returns the highest available version</description></item>
    ///     <item><description>Exact match: "1.0.0-pkg.1.17.0+account" or "1.0.0-alpha.1-pkg.1.17.0+account"</description></item>
    ///     <item><description>Artifact version only: "1.0.0" or "1.0.0-alpha.1" → finds highest pkg version for that artifact</description></item>
    ///     <item><description>Partial version: "1.0" → finds highest version among all 1.0.x versions</description></item>
    ///     <item><description>Major-only version: "1" → finds highest version among all 1.x.x versions</description></item>
    /// </list>
    /// </remarks>
    public InstanceData? FindData(string? version)
    {
        lock (_dataListLock)
        {
            // The buffered pending row is the highest version of a history: none instance.
            if (_dataBuffer?.PendingRow is { } pending
                && (IsLatestRequest(version) || string.Equals(pending.Version, version, StringComparison.Ordinal)))
                return pending;

            if (_dataList.Count == 0)
                return null;

            // Delegate version resolution to centralized FindBestMatch
            var availableVersions = _dataList.Select(d => d.Version);
            var bestVersion = InstanceDataVersionComparer.FindBestMatch(availableVersions, version);

            if (string.IsNullOrEmpty(bestVersion))
            {
                // Latest-only aggregates hold a single row: a miss for an explicit version is
                // ambiguous ("does not exist" vs "not loaded") — fail fast instead of lying.
                // A hit is always correct (the loaded row is the global highest version).
                if (IsDataPartiallyLoaded && !IsLatestRequest(version))
                {
                    throw new InvalidOperationException(
                        $"Cannot resolve data version '{version}' on instance '{Id}': the " +
                        "aggregate was loaded latest-only. Load the instance with full data " +
                        "history for explicit-version reads.");
                }

                return null;
            }

            // Resolve the selected version back to InstanceData
            // If multiple entries exist with the same version, return the most recent write (highest Sequence)
            return _dataList
                .Where(d => d.Version == bestVersion)
                .OrderByDescending(d => d, InstanceDataVersionComparer.Instance)
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// Returns whether a version request means "the latest" (null/empty or the literal
    /// <c>latest</c>), which a latest-only loaded aggregate can always answer.
    /// </summary>
    private static bool IsLatestRequest(string? version) =>
        string.IsNullOrWhiteSpace(version)
        || string.Equals(version, "latest", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets all history entries for a specific version
    /// </summary>
    public IEnumerable<InstanceData> GetVersionHistory(string version)
    {
        lock (_dataListLock)
        {
            if (IsDataPartiallyLoaded)
            {
                throw new InvalidOperationException(
                    $"Cannot enumerate version history on instance '{Id}': the aggregate was " +
                    "loaded latest-only. Use the repository full-history API instead.");
            }

            return _dataList
                .Where(d => d.Version == version)
                .OrderBy(d => d.Sequence)
                .ToList();
        }
    }

    /// <summary>
    /// Gets the latest data for a specific version
    /// </summary>
    public InstanceData? GetLatestDataForVersion(string version)
    {
        lock (_dataListLock)
        {
            return _dataList
                .Where(d => d.Version == version)
                .OrderByDescending(d => d.Sequence)
                .FirstOrDefault();
        }
    }
}

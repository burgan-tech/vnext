using BBT.Aether;
using BBT.Aether.Domain.Repositories;
using BBT.Aether.Results;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Filtering;

namespace BBT.Workflow.Instances;

public interface IInstanceRepository : IRepository<Instance, Guid>
{
    Task<Instance?> FindByIdentifierAsync(string? identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the single instance matching an <see cref="InstanceFilter"/> in the current schema —
    /// the entry point of the instance filter engine. Instance columns and JSON attribute paths are
    /// translated to a parameterized query joined to the latest instance-data row, ordered per the
    /// filter, taking the first/last match. Returns null when nothing matches. The returned instance
    /// carries its columns (e.g. <c>Key</c>); the data history is not eagerly loaded.
    /// </summary>
    Task<Instance?> FindByFilterAsync(InstanceFilter filter,
        CancellationToken cancellationToken = default);
    
    Task<Instance?> FindByIdentifierAsReadOnlyAsync(string identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The read-only (no-tracking) load of <see cref="FindByIdentifierAsReadOnlyAsync"/> — same
    /// identifier resolution, same data rows, same open-only <see cref="Instance.ChildCorrelations"/>
    /// — that also hands back the instance's FULL correlation set (open and completed) from the same
    /// single correlation query, ordered by <c>ParentState</c> then <c>CompletedAt</c> exactly like
    /// <see cref="IInstanceCorrelationRepository.GetByParentAsync"/>. For readers that need both (the
    /// state function), this replaces the open-correlation include plus a second, all-rows read.
    /// <c>AllCorrelations</c> is empty when the instance is not found.
    /// </summary>
    Task<(Instance? Instance, List<InstanceCorrelation> AllCorrelations)> FindByIdentifierAsReadOnlyWithAllCorrelationsAsync(
        string identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads several instances by id for read-only projection, including only their data rows.
    /// Unlike <see cref="FindByIdentifierAsReadOnlyAsync"/> this omits the ChildCorrelations include,
    /// because callers of this method never read correlations. Ids with no matching row are omitted.
    /// </summary>
    Task<List<Instance>> FindByIdsAsReadOnlyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Projects the four columns the correlation-tree walk reads, for a batch of instances. No
    /// aggregate is materialised and no collection is included.
    /// </summary>
    /// <remarks>
    /// The walk reads exactly four things off each aggregate — <c>Key</c>, <c>CurrentState</c>,
    /// <c>Status</c> and <c>FlowVersion</c> — and not one of them comes from <c>DataList</c> or
    /// <c>ChildCorrelations</c> (children come from the correlation rows, read separately and in
    /// one statement per level). <see cref="FindByIdsAsReadOnlyAsync"/> eager-loads
    /// <c>DataList</c>, which honours the <c>LatestOnlyInstanceLoading</c> switch — OFF by default
    /// — so it would pull EVERY version of EVERY node, at every level of the tree. That is the
    /// same regression <see cref="GetForHumanTaskDescentAsync"/> was narrowed to fix (measured
    /// there: 4 000 rows for a 200-candidate batch instead of 200), multiplied here by depth.
    /// <para>
    /// Projecting rather than loading also removes the partial-load hazard at the root: there is no
    /// <c>Instance</c> here that a later reader could mistake for fully loaded, so nothing has to be
    /// stamped and nothing can quietly answer from data that was never fetched.
    /// </para>
    /// </remarks>
    Task<List<CorrelationWalkRow>> GetForCorrelationWalkAsync(
        IReadOnlyCollection<Guid> instanceIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds an instance by its identifier (GUID or key) without loading DataList.
    /// Loads ChildCorrelations (active-only) but skips all InstanceData versions.
    /// Non-tracking (AsNoTracking) — intended for monitoring read queries that do not need data history.
    /// </summary>
    Task<Instance?> FindByIdentifierSlimAsync(string identifier, CancellationToken cancellationToken = default);

    /// <summary>
    /// Projects the state-function validation fingerprint (effective state, status, flow version,
    /// active-subflow flag) for the instance matching the identifier (GUID or key) in a single
    /// projection query — no includes, no aggregate materialization. Identifier resolution mirrors
    /// <see cref="FindByIdentifierAsReadOnlyAsync"/> (id first, then most recent row by key).
    /// Returns null when no instance matches.
    /// </summary>
    Task<InstanceStateFingerprint?> GetStateFingerprintAsync(string identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Projects the execution-admission snapshot (status, chain token, current state) for the
    /// instance matching the identifier (GUID or key) in a single projection query — no includes,
    /// no aggregate materialization. Used by the Busy pre-check and the reserve re-check under the
    /// status lock. Identifier resolution mirrors <see cref="GetStateFingerprintAsync"/>
    /// (id first, then most recent row by key). Returns null when no instance matches.
    /// </summary>
    Task<InstanceExecutionSnapshot?> GetExecutionSnapshotAsync(string identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Projects the data-function validation fingerprint (latest data row's ETag + flow version)
    /// for the instance matching the identifier (GUID or key) in a single projection query.
    /// The latest ETag read is an index-only probe (<c>UX_InstancesData_Instance_IsLatest</c>
    /// includes ETag). Identifier resolution mirrors <see cref="FindByIdentifierAsReadOnlyAsync"/>.
    /// Returns null when no instance matches.
    /// </summary>
    Task<InstanceDataFingerprint?> GetDataFingerprintAsync(string identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the single non-terminal instance (status Active or Busy) for the given key, or null
    /// if none exists. Terminal rows (Completed/Faulted/Passive) are ignored, so this is the
    /// authoritative "is this key currently in use?" lookup — unlike <see cref="FindByIdentifierAsync"/>,
    /// which matches any row regardless of status.
    /// </summary>
    Task<Instance?> FindActiveByKeyAsync(string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Include-free variant of <see cref="FindActiveByKeyAsync"/> for existence/status probes
    /// (e.g. the start idempotency check): same non-terminal filter and ordering, but no
    /// DataList or correlation loads.
    /// </summary>
    Task<Instance?> FindActiveByKeyLeanAsync(string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Include-free lookup by primary key with NO key-string fallback — the id counterpart of
    /// <see cref="FindActiveByKeyLeanAsync"/>. Use when the caller holds a typed <see cref="Guid"/>
    /// id (e.g. the start idempotency probe): the generic identifier resolvers would compare
    /// <see cref="Instance.Key"/> against the id string after a miss, which is both meaningless
    /// for a typed id and an extra full-row query.
    /// </summary>
    Task<Instance?> FindLeanByIdAsync(Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads a read-only (no-tracking) instance with the full <see cref="Instance.DataList"/>
    /// history. Dedicated to <c>GetInstanceHistoryAsync</c> where detached entities are sufficient.
    /// </summary>
    Task<Instance?> FindByIdentifierWithFullHistoryAsync(string identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads a change-tracked instance with the full <see cref="Instance.DataList"/> — every stored
    /// version's body. Do not use it to answer "does this version exist": that materializes the whole
    /// history (a component with hundreds of large published versions costs gigabytes). Use
    /// <see cref="FindByIdentifierForDataAppendAsync"/> + <see cref="FindDataVersionAsync"/> instead.
    /// </summary>
    Task<Instance?> FindByIdentifierWithFullDataAsync(string? identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads a change-tracked instance for a write path that appends an explicit data version through
    /// the write funnel (definition publish, seed data): same identifier resolution as
    /// <see cref="FindByIdentifierWithFullDataAsync"/> (id first, then the newest instance with the key)
    /// and the open correlations, but NO data rows. The aggregate is marked partially loaded; resolve a
    /// stored version with <see cref="FindDataVersionAsync"/> / <see cref="FindDataByVersionAsync"/>,
    /// never with <see cref="Instance.FindData"/>.
    /// </summary>
    Task<Instance?> FindByIdentifierForDataAppendAsync(string? identifier,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves <paramref name="version"/> against the stored data versions of one instance with the same
    /// rule as <see cref="Instance.FindData"/> (<see cref="InstanceDataVersionComparer.FindBestMatch"/>:
    /// exact for a full version, highest match for an artifact / partial version, highest for
    /// <c>latest</c>). Reads the version strings only — no data body is loaded. Returns <c>null</c> when
    /// nothing matches.
    /// </summary>
    Task<string?> FindDataVersionAsync(Guid instanceId, string? version,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The data row <see cref="Instance.FindData"/> would return for <paramref name="version"/> (resolved as in
    /// <see cref="FindDataVersionAsync"/>; the highest <see cref="InstanceData.VersionNo"/> of that version),
    /// loaded alone and no-tracking — one body, never the history. Returns <c>null</c> when nothing matches.
    /// </summary>
    Task<InstanceData?> FindDataByVersionAsync(Guid instanceId, string? version,
        CancellationToken cancellationToken = default);

    Task<Result<Instance>> GetActiveAsync(string identifier, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetActiveAsync"/> that also admits a <see cref="InstanceStatus.Faulted"/> instance — for
    /// the reserved cancel only, the one transition a faulted instance accepts. Completed and Passive are
    /// refused exactly as <see cref="GetActiveAsync"/> refuses them (<c>Instance:100018</c>).
    /// </summary>
    Task<Result<Instance>> GetActiveOrFaultedAsync(string identifier, CancellationToken cancellationToken = default);

    Task<List<InstanceAndDataModel>> GetActiveDataListAsync(CancellationToken cancellationToken = default);

    Task<InstanceAndDataModel?> FindActiveDataAsync(string key, string version,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the key, version and publish time of every published version of every component of one type
    /// in the current schema — one entry per key and version, dated by its most recent write — ordered by key,
    /// newest publish first. Only those columns are read, never the stored body, so listing components does
    /// not cost the size of their whole publish history.
    /// </summary>
    Task<List<PublishedComponentVersion>> GetActiveComponentVersionsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the version strings of every active data row of <paramref name="key"/>, as stored (build
    /// metadata included). Only the version column is read — no payload is materialized — so the cost does
    /// not grow with the size of the stored bodies. Resolve the version a request means from this list,
    /// then load that one row with <see cref="FindActiveDataAsync"/>.
    /// </summary>
    Task<List<string>> GetActiveVersionsByKeyAsync(string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest committed data row of the newest instance with <paramref name="key"/>, whatever
    /// that instance's status (Active, Busy, Faulted, Passive, Completed), or null when no instance has the
    /// key or it has no data. One row is selected in SQL — the data history is never loaded.
    /// </summary>
    /// <remarks>
    /// The newest instance is the most recently created one (ties broken by id). Its row is the one marked
    /// <see cref="InstanceData.IsLatest"/>; a legacy instance without such a row falls back to the last
    /// entered one. Read without tracking. The caller sets the schema.
    /// </remarks>
    /// <param name="key">The instance key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<InstanceData?> FindLatestDataByKeyAsync(string key, CancellationToken cancellationToken = default);

    Task<HateoasPagedList<Instance>> GetPagedResultsAsync(
        int page,
        int pageSize,
        string? filter,
        string? groupBy = null,
        string? aggregations = null,
        CancellationToken cancellationToken = default,
        SchemaFilterContext? schemaContext = null);

    /// <summary>
    /// Gets paged results with optional groups for groupBy queries
    /// </summary>
    /// <param name="page">Page number for pagination (1-based).</param>
    /// <param name="pageSize">Page size for pagination.</param>
    /// <param name="filter">Optional filter JSON: a plain GraphQL node or a request envelope embedding groupBy/aggregations.</param>
    /// <param name="groupBy">Optional groupBy JSON ({"fields":[...],"aggregations":{...}}).</param>
    /// <param name="aggregations">Optional standalone aggregations JSON (honored only without groupBy).</param>
    /// <param name="sort">Optional orderBy JSON (e.g. {"field":"createdAt","direction":"desc"} or {"fields":[...]})</param>
    /// <param name="schemaContext">Optional schema-driven filter/sort metadata</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The paged instances, plus group summaries when grouping applies (the paged list is empty in that case).</returns>
    Task<(HateoasPagedList<Instance> PagedList, List<GroupSummary>? Groups)> GetPagedResultsWithGroupsAsync(
        int page,
        int pageSize,
        string? filter,
        string? groupBy = null,
        string? aggregations = null,
        string? sort = null,
        SchemaFilterContext? schemaContext = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets paged results with optional groups using parsed GraphQL filter request (optimized - avoids parse-serialize cycle)
    /// </summary>
    Task<(HateoasPagedList<Instance> PagedList, List<GroupSummary>? Groups)> GetPagedResultsWithGroupsAsync(
        int page,
        int pageSize,
        Definitions.GraphQL.GraphQLFilterRequest? request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The string-route overload with a row-security predicate (vnext#1107): parses the caller's filter, groupBy,
    /// aggregations and sort exactly like the overload without it, then ANDs <paramref name="rowPredicate"/> with
    /// the caller's filter at the single merge point shared by every list route (identity paging, entity paging,
    /// groupBy, aggregations).
    /// </summary>
    /// <param name="page">Page number for pagination (1-based).</param>
    /// <param name="pageSize">Page size for pagination.</param>
    /// <param name="filter">Optional filter JSON: a plain GraphQL node or a request envelope embedding groupBy/aggregations.</param>
    /// <param name="groupBy">Optional groupBy JSON.</param>
    /// <param name="aggregations">Optional standalone aggregations JSON (honored only without groupBy).</param>
    /// <param name="sort">Optional orderBy JSON.</param>
    /// <param name="schemaContext">Optional schema-driven filter/sort metadata.</param>
    /// <param name="rowPredicate">
    /// Runtime-planned row predicate (planner output: every node policy-exempt, no empty node). A predicate that
    /// contains an empty node or an operator-less condition is refused before any SQL runs.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The paged instances, plus group summaries when grouping applies.</returns>
    Task<(HateoasPagedList<Instance> PagedList, List<GroupSummary>? Groups)> GetPagedResultsWithGroupsAsync(
        int page,
        int pageSize,
        string? filter,
        string? groupBy,
        string? aggregations,
        string? sort,
        SchemaFilterContext? schemaContext,
        Definitions.GraphQL.GraphQLFilterNode rowPredicate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Row-security probe of the single-instance GET (vnext#1107): true when the instance identified by
    /// <paramref name="instanceId"/> is a row of the list under <paramref name="predicate"/>. Runs one ids-only
    /// query through the list compiler (same merge guard, same latest-data join, same schema context), with the
    /// instance pinned by a typed id condition; visibility is always evaluated on the instance's latest data.
    /// </summary>
    /// <param name="instanceId">The resolved instance id (never a business key).</param>
    /// <param name="predicate">
    /// Runtime-planned row predicate (planner output: every node policy-exempt, no empty node). A predicate that
    /// contains an empty node or an operator-less condition is refused before any SQL runs.
    /// </param>
    /// <param name="schemaContext">The flow's master-schema filter metadata, as the list passes it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the instance is visible under <paramref name="predicate"/>.</returns>
    Task<bool> IsVisibleAsync(
        Guid instanceId,
        Definitions.GraphQL.GraphQLFilterNode predicate,
        SchemaFilterContext? schemaContext,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The no-tracking twin of <see cref="GetResultAsync"/>: same detailed includes and the same
    /// not-found error, but nothing is attached to the caller's unit of work.
    /// </summary>
    /// <remarks>
    /// For request handlers that only READ the aggregate and let an inner unit of work (or the
    /// pipeline) perform the writes. A tracked load there is a live hazard: whatever the handler
    /// mutates in memory is written by the ambient commit at the end of the request, after — and
    /// therefore over — the authoritative value the inner scope persisted.
    /// </remarks>
    Task<Result<Instance>> GetResultAsReadOnlyAsync(
        string identifier,
        CancellationToken cancellationToken = default);

    Task<Result<Instance>> GetResultAsync(string identifier, bool includeDetails = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Compare-and-set Active → Busy as ONE set-based UPDATE (no aggregate load): the guard is the
    /// WHERE clause, so the returned flag is the authoritative outcome under the caller's status
    /// lock. Busy() raises no domain events, which is what makes the set-based write legal here —
    /// do NOT copy this pattern for event-raising status changes (Complete/Fault/Cancel).
    /// </summary>
    /// <returns>True when exactly this call flipped Active → Busy; false when the instance was
    /// missing, already Busy, or terminal (Completed/Faulted/Passive).</returns>
    /// <param name="effectiveStatus">When supplied, written in the SAME statement as the status —
    /// pass it only when the caller knows this row owns the client-visible status (no active SubFlow
    /// below it). See <see cref="Instance.EffectiveStatus"/>.</param>
    Task<bool> TryMarkBusyAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default,
        InstanceStatus? effectiveStatus = null);

    /// <summary>
    /// Compare-and-set Active → Busy guarded by the state as well (vnext#1259): the flip happens only while the row is
    /// Active in <paramref name="expectedState"/>, so a SubProcess wake whose winner was evaluated in that state never
    /// reserves a parent that moved on in between. Same <paramref name="effectiveStatus"/> contract as
    /// <see cref="TryMarkBusyAsync(Guid,CancellationToken,InstanceStatus)"/>.
    /// </summary>
    /// <returns>True when exactly this call flipped Active → Busy.</returns>
    Task<bool> TryMarkBusyInStateAsync(
        Guid instanceId,
        string expectedState,
        InstanceStatus? effectiveStatus,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Compare-and-set Busy → Active; the set-based counterpart of <see cref="TryMarkBusyAsync(Guid,CancellationToken)"/>
    /// with the same event rules.
    /// </summary>
    /// <returns>True when exactly this call flipped Busy → Active.</returns>
    /// <param name="effectiveStatus">Same contract as
    /// <see cref="TryMarkBusyAsync(Guid,CancellationToken,InstanceStatus)"/>.</param>
    Task<bool> TryReleaseBusyAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default,
        InstanceStatus? effectiveStatus = null);

    /// <summary>
    /// Claims the right to continue a parked Busy instance from <paramref name="expectedState"/>:
    /// a set-based compare-and-set on the instance row that succeeds only while the row is still
    /// Busy in that state and no other execution holds an unexpired claim. Two <c>updateData</c>
    /// executions that both find the auto gate satisfied race here, and exactly one wins; the loser
    /// drops its continuation because the winner is already advancing from the same state.
    /// </summary>
    /// <param name="instanceId">The parked instance.</param>
    /// <param name="expectedState">The state the caller's auto transition leaves from.</param>
    /// <param name="utcNow">Claim timestamp.</param>
    /// <param name="ttl">A claim older than this is treated as abandoned (a crashed owner), so the
    /// gate can never stay closed for longer than the TTL.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when this call took the claim.</returns>
    Task<bool> TryClaimContinuationAsync(
        Guid instanceId,
        string expectedState,
        DateTime utcNow,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the continuation claim taken by <see cref="TryClaimContinuationAsync"/>. Called when
    /// the claiming chain ends; best effort — an uncleared claim expires after its TTL.
    /// </summary>
    Task ReleaseContinuationClaimAsync(Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the parked marker (<see cref="InstanceParkedMarker"/>, vnext#1259) on a Busy row: the owner's hop came to
    /// rest Busy with no owner left. One set-based UPDATE; no <c>ModifiedAt</c> stamp (bookkeeping).
    /// </summary>
    Task MarkParkedAsync(Guid instanceId, DateTime utcNow, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the parked marker of a row that is taken over while Busy (a takeover changes no status, so the status
    /// compare-and-sets cannot clear it). One set-based UPDATE; a no-op when the row is not parked.
    /// </summary>
    Task ClearParkedAsync(Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes a PARKED Busy row over for a SubProcess wake (vnext#1259): one compare-and-set that requires Busy, the
    /// expected state, the parked marker and no unexpired continuation claim, clears the marker and stamps the claim.
    /// A Busy row without the marker is owned by a running hop and is never taken.
    /// </summary>
    /// <returns>True when this call took the parked row.</returns>
    Task<bool> TryClaimParkedAsync(
        Guid instanceId,
        string expectedState,
        DateTime utcNow,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The parent facts a SubProcess wake decides on (<see cref="SubProcessWakeSnapshot"/>), read without tracking in
    /// one query; null when the instance does not exist.
    /// </summary>
    Task<SubProcessWakeSnapshot?> GetSubProcessWakeSnapshotAsync(Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <see cref="Instance.EffectiveStatus"/> alone, for an ancestor whose own status does
    /// not change when the level below it moves. One single-column UPDATE, no aggregate load and no
    /// guard on the current value beyond "not terminal" — the row below is the authority here.
    /// </summary>
    Task SetEffectiveStatusAsync(
        Guid instanceId,
        InstanceStatus effectiveStatus,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Compare-and-set on <see cref="Instance.EffectiveStatus"/> alone: writes
    /// <paramref name="effectiveStatus"/> only while the column still holds
    /// <paramref name="expected"/> and the row is not terminal. For undoing a stamp this caller wrote
    /// itself — a value the level below has already replaced must not be overwritten.
    /// </summary>
    /// <returns>True when this call changed the column.</returns>
    Task<bool> TryCompareAndSetEffectiveStatusAsync(
        Guid instanceId,
        InstanceStatus expected,
        InstanceStatus effectiveStatus,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Aggregate-aware variant of <see cref="TryMarkBusyAsync(Guid,CancellationToken)"/> for
    /// callers holding the change-tracked instance (pipeline steps, settlement): on a successful CAS
    /// it applies <c>Busy()</c> in memory AND aligns the change tracker's baseline for the status
    /// column, so a later SaveChanges in the same unit of work does not write the status a second
    /// time. On a lost race the aggregate is left untouched.
    /// </summary>
    Task<bool> TryMarkBusyAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Mirrors onto the change-tracked aggregate a Busy flip that a set-based CAS has ALREADY
    /// committed for this row in another unit of work (sync admission's reserve): applies
    /// <c>Busy()</c> in memory and aligns the tracker's baseline for the status column, so the
    /// next SaveChanges in this unit of work does not write <c>Status</c> a second time — without
    /// it the transition-record insert carried a redundant, guard-less <c>UPDATE Instances SET
    /// Status</c>. Writes nothing. Call it only right after a CAS that this execution won.
    /// Exception: while the audit interceptor would still stamp an empty <c>ModifiedBy</c> /
    /// <c>ModifiedByBehalfOf</c> (the instance's first change), the status stays modified, because
    /// that stamp rode the same write and <c>metadata.modifiedBy</c> must not change.
    /// </summary>
    Task AcceptPersistedBusyAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Hands this unit of work an instance that a PREVIOUS, already committed unit of work created, so
    /// the start hop does not read back the row it has just written. The aggregate and every entity
    /// reachable from it (its data rows, its correlations) are attached <b>Unchanged</b>: the tracker's
    /// baseline is the committed values, so the hop's later saves write only what it changes — the
    /// same as for a loaded aggregate. A detached root must never reach <c>UpdateAsync</c> instead: its
    /// Detached branch marks the whole graph Modified.
    /// <para>
    /// Returns false, attaching nothing, when the instance cannot stand in for a fresh load: this unit
    /// of work already tracks an entity with one of its keys, or it still holds domain events (a save
    /// would publish them a second time). The caller then loads the row as usual.
    /// </para>
    /// </summary>
    Task<bool> TryAttachCreatedAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Aggregate-aware counterpart of <see cref="TryReleaseBusyAsync(Guid,CancellationToken)"/>:
    /// CAS Busy → Active, then <c>Active()</c> in memory with the same change-tracker baseline
    /// alignment as <see cref="TryMarkBusyAsync(Instance,CancellationToken)"/>.
    /// </summary>
    Task<bool> TryReleaseBusyAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compare-and-set Faulted → Active for a retry: one set-based UPDATE that also clears
    /// <c>CompletedAt</c>, <c>Duration</c> and <c>HasActiveIncident</c>, then applies
    /// <c>Unfault()</c> in memory and aligns the change tracker's baseline for those columns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set-based because the retry request loads the aggregate no-tracking in the ambient scope and
    /// the pipeline writes the authoritative status from its own unit of work. Persisting the
    /// unfault through <c>UpdateAsync</c> instead would (a) rewrite the whole aggregate graph —
    /// every <c>InstanceData</c> row included — for a four-column flip, and (b) on a tracked
    /// aggregate leave the ambient unit of work holding a stale Active that its own commit would
    /// later write over the fault the retry produced.
    /// </para>
    /// <para>
    /// Legal as a set-based write because <c>Unfault()</c> raises no domain events (unlike
    /// <c>Complete</c>/<c>Fault</c>/<c>Cancel</c>). <c>ModifiedAt</c> is stamped explicitly since
    /// ExecuteUpdate bypasses the audit interceptor; <c>ModifiedBy</c> is deliberately not
    /// re-stamped, the same rule as the Busy CAS.
    /// </para>
    /// <para>
    /// The caller must resolve the incident rows separately
    /// (<c>IInstanceIncidentRepository.ResolveAllAsync</c>): the flag lives on the instance row, the
    /// incidents do not.
    /// </para>
    /// </remarks>
    /// <returns>True when exactly this call flipped Faulted → Active; false when the instance was
    /// no longer faulted, in which case the aggregate is left untouched.</returns>
    Task<bool> TryUnfaultAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Aligns the change tracker's baseline for the status columns (<c>Status</c>, <c>EffectiveStatus</c>,
    /// <c>CompletedAt</c>, <c>Duration</c>, <c>ModifiedAt</c>, <c>HasActiveIncident</c>) of this unit of work's
    /// copy of the instance with the values it holds in memory. Call it after those values were set to what
    /// ANOTHER unit of work has already committed — a fault the pipeline wrote on a reload, an unfault CAS run
    /// in a transaction of its own. Without it this unit of work's commit writes them a second time, and when
    /// the copy is older than the row it writes the stale status over the newer one. Writes nothing; no-op
    /// for a detached aggregate.
    /// </summary>
    Task AcceptPersistedStatusAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the long-poll acknowledge token as one set-based UPDATE — the arm is a single
    /// column, so saving the whole aggregate for it was pure overhead. Raises no events.
    /// </summary>
    Task ArmLongPollAckAsync(Guid instanceId, Guid token, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if an active instance exists with the specified key, excluding the given instance ID.
    /// </summary>
    /// <param name="key">The key to check for duplicates.</param>
    /// <param name="excludeInstanceId">The instance ID to exclude from the check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if an active instance with the same key exists, false otherwise.</returns>
    Task<bool> AnyActiveByKeyAsync(string key, Guid excludeInstanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads a change-tracked instance with only active SubFlow-type correlations.
    /// DataList and SubProcess correlations are NOT loaded.
    /// Designed for lightweight operations that need SubFlow chain traversal
    /// (e.g. recursive busy propagation).
    /// </summary>
    Task<Instance?> FindWithActiveSubFlowAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds an instance including ALL child correlations (completed and active) as a tracked entity.
    /// Required by correlation revert: the default detail load filters out completed correlations,
    /// which would make reverting a just-completed correlation a silent no-op.
    /// </summary>
    /// <param name="instanceId">The instance identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The instance with all correlations, or null when not found.</returns>
    Task<Instance?> FindWithAllCorrelationsAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds an instance including ALL child correlations (completed and active) AND instance data
    /// as a tracked entity. Required by subflow terminal handlers that run output mapping:
    /// <c>Instance.AddData</c> derives the next version and moves the <c>IsLatest</c> flag from the
    /// in-memory data list, so merging onto an aggregate loaded without data would restart
    /// versioning at the default version and leave duplicate latest rows.
    /// </summary>
    /// <param name="instanceId">The instance identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The instance with all correlations and data, or null when not found.</returns>
    Task<Instance?> FindWithAllCorrelationsAndDataAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default);

    /// <summary>Loads latest parent data and only the correlation being started.</summary>
    Task<Instance?> FindForSubflowStartAsync(
        Guid instanceId,
        Guid correlationId,
        CancellationToken cancellationToken = default);

    /// <summary>Loads latest parent data and only the correlation for the terminal child.</summary>
    Task<Instance?> FindForSubflowCompletionAsync(
        Guid instanceId,
        Guid subInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads a change-tracked parent for a SubFlow state change: ONLY the open correlation of the
    /// given sub-instance, and NO data. The state path writes
    /// <see cref="Instance.EffectiveState"/>/type/subtype and reads only <c>ExtraProperties</c> for
    /// the upward event, so pulling <see cref="Instance.DataList"/> — which the default detail load
    /// does, unsplit — costs the whole jsonb history for nothing on the runtime's highest-volume
    /// subflow signal. The aggregate is marked partially loaded; <see cref="Instance.LatestData"/>
    /// is null and must not be read.
    /// </summary>
    Task<Instance?> FindForSubflowStateChangeAsync(
        Guid instanceId,
        Guid subInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads, no-tracking and in one row, the parent's effective projection and the watermark of the
    /// given sub-instance's OPEN correlation — see <see cref="SubflowStateProbe"/>. Null when the
    /// parent does not exist. Used before the per-sub-item lock to drop a backup delivery the
    /// committed rows already reflect; it never replaces the locked load for a write.
    /// </summary>
    Task<SubflowStateProbe?> ProbeSubflowStateAsync(
        Guid instanceId,
        Guid subInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the parent for post-commit settlement: always its open correlations (the settlement
    /// guard and the fault cascade read them), and its latest data row only when
    /// <paramref name="includeLatestData"/> is set. The returned aggregate is marked partially
    /// loaded either way; with the data excluded, <see cref="Instance.LatestData"/> is null and
    /// must not be read. The decision of when data is needed lives with the caller — see the
    /// decision matrix on <c>PostCommitParentMutationService</c>.
    /// </summary>
    Task<Instance?> FindForPostCommitSettlementAsync(
        Guid instanceId,
        bool includeLatestData,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Materializes the instance's <b>unresolved</b> incidents onto the aggregate. Incidents live in
    /// their own table and are never included by any load path; this is the single way to bring them
    /// in. Cheap by design: when <see cref="Instance.HasActiveIncident"/> is false no query is issued
    /// and the aggregate is simply marked loaded, so callers may invoke it unconditionally.
    /// Works for tracked aggregates (collection load through the change tracker, so a subsequent
    /// <see cref="Instance.ResolveOpenIncidents"/> is persisted by the next update) and for
    /// no-tracking aggregates (rows are read no-tracking and accepted onto the aggregate).
    /// </summary>
    /// <param name="instance">The aggregate to load incidents for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task LoadActiveIncidentsAsync(Instance instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Selects the roots of the given flows that are waiting in a Human state, newest first, as
    /// a narrow projection — identity, sort key and the flow the row came from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No aggregate, no includes. What the response says about a task comes from the LEAF, and the
    /// descent loads that separately; hydrating <c>DataList</c> and the correlations here would be
    /// work thrown away for every candidate. The narrow projection is also what puts
    /// <c>IX_Instances_HumanTaskV2</c>'s covering columns within the planner's reach — under
    /// <c>SELECT *</c> they cannot be used at all.
    /// </para>
    /// <para>
    /// <b>All the flows in ONE statement, on ONE connection.</b> Every flow of a domain lives in a
    /// schema of the SAME database, so the only thing that differs between the per-flow queries is
    /// the name in the <c>FROM</c> clause — which makes a connection each a cost with nothing to buy
    /// it. Running them as <c>UNION ALL</c> arms keeps the per-flow <c>LIMIT</c> and the index-only
    /// scan intact while replacing N round trips over N connections with one round trip over one.
    /// The previous shape opened one connection per parallel branch and, multiplied by concurrent
    /// callers, exhausted the server's connection slots — measured at 20 concurrent distinct callers
    /// against a 45-flow domain (<c>53300: sorry, too many clients already</c>).
    /// </para>
    /// <para>
    /// Parallelism is not lost, it MOVES: the database evaluates the arms itself, and the caller's
    /// fan-out is left to the descent, which is the phase that actually needs isolation and only
    /// runs for flows that produced a candidate.
    /// </para>
    /// </remarks>
    /// <param name="flowKeys">
    /// The flows to scan. A published flow always has its migrated schema — publish creates it
    /// before writing the definition row, and DbMigrator rediscovers the set from the same table —
    /// so no existence check is made. Only a key that is not a plain SQL identifier is skipped, and
    /// that is logged.
    /// </param>
    /// <param name="perFlowLimit">
    /// Maximum rows per flow, enforced in SQL. The response has no paging, so an unbounded query
    /// here is unbounded end to end.
    /// </param>
    /// <param name="maxFlowsPerStatement">
    /// Arms per statement. Bounds statement size and plan-cache churn on a domain with very many
    /// flows; the batches still share the one connection.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<HumanTaskCandidate>> GetHumanTaskCandidatesAcrossFlowsAsync(
        IReadOnlyList<string> flowKeys,
        int perFlowLimit,
        int maxFlowsPerStatement,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the given instances of the current schema with what a human-task descent reads: the
    /// latest data row and the open blocking-SubFlow correlation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The id list is one LEVEL of the walk, not one instance's several subflows — an instance has
    /// at most one open blocking correlation. At a given level there are <c>n</c> different parents,
    /// each contributing at most one child; the children are then grouped by the
    /// <c>(domain, flow)</c> they live in, and one group is one call. That is what keeps a chain of
    /// depth <c>d</c> at roughly <c>d</c> queries instead of <c>d</c> times the number of candidates.
    /// </para>
    /// <para>Ids that do not resolve are simply absent from the result.</para>
    /// </remarks>
    Task<List<Instance>> GetForHumanTaskDescentAsync(
        IReadOnlyCollection<Guid> instanceIds,
        CancellationToken cancellationToken = default);


    /// <summary>
    /// Returns the key and version of every active instance without loading <c>InstanceData.Data</c>.
    /// Used by broadcast-receiving pods to discover what to warm from the distributed cache.
    /// </summary>
    Task<List<InstanceKeyModel>> GetActiveInstanceKeysAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the distinct key of every active definition instance in the current schema.
    /// </summary>
    /// <remarks>
    /// The flow key alone names that flow's PostgreSQL schema, so a caller that only needs to
    /// enumerate schemas needs no version — which lets this skip the <c>InstancesData</c> join
    /// <see cref="GetActiveInstanceKeysAsync"/> carries. That join's <c>Version</c> is the
    /// definition instance's DATA version, not a flow version, and feeding it to a definition
    /// lookup silently discarded a whole workflow's contribution whenever it failed to resolve.
    /// </remarks>
    Task<List<string>> GetActiveFlowKeysAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the total number of instances matching the optional GraphQL filter.
    /// Uses the same filter-application logic as <see cref="GetPagedResultsAsync"/>
    /// but issues a single COUNT query — no rows are transferred.
    /// </summary>
    /// <param name="filter">Optional GraphQL/legacy filter JSON. Null means count all instances.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The total row count matching the filter.</returns>
    Task<long> CountAsync(
        string? filter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Read-only: counts instances matching the given status and optional flowVersion filter.
    /// Uses direct LINQ predicates — does not go through the JSON filter parsing chain.
    /// Pass <c>null</c> for <paramref name="status"/> to count all statuses.
    /// Pass <c>null</c> for <paramref name="flowVersion"/> to count all versions (additive, monitor-only).
    /// </summary>
    Task<long> CountByStatusAsync(
        InstanceStatus? status,
        string? flowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: counts instances whose <c>CurrentState</c> equals <paramref name="stateKey"/>,
    /// filtered by optional <paramref name="status"/> and optional <paramref name="flowVersion"/>.
    /// Uses direct LINQ predicates (additive, monitor-only).
    /// </summary>
    Task<long> CountByStateAsync(
        string stateKey,
        InstanceStatus? status,
        string? flowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>Read-only: avg/min/max completion duration over completed instances (additive, monitor-only).</summary>
    Task<InstanceDurationStat> GetDurationStatAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: returns per-status instance counts (Active/Busy/Completed/Faulted/Passive) in a single
    /// aggregation query, honouring the optional GraphQL/legacy <paramref name="filter"/> (e.g. a
    /// <c>createdAt</c> date-range). Replaces N separate per-status COUNT round-trips for dashboard
    /// counters. Reuses the same filter-application path as <see cref="CountAsync"/> (additive, monitor-only).
    /// </summary>
    /// <param name="filter">Optional GraphQL/legacy filter JSON. Null counts all instances in the schema.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<InstanceStatusCounts> GetStatusCountsAsync(
        string? filter,
        CancellationToken cancellationToken = default);

    /// <summary>Read-only: per-current-state count of faulted instances in the current schema (additive, monitor-only).</summary>
    Task<List<StateCountStat>> GetFaultStateCountsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a paged list of active-instance + data pairs projected to a slim summary,
    /// ordered by instance Id. Excludes unused Instance columns (CurrentState, Status, etc.).
    /// Non-tracking — intended for monitoring component list queries only.
    /// </summary>
    Task<List<ActiveInstanceDataSummary>> GetActiveDataSummariesPagedAsync(
        int skip, int take, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a paged, slim projection of all published versions for the component
    /// identified by <paramref name="key"/> in the current schema — one entry per version string, the set
    /// version resolution chooses from (<see cref="GetActiveVersionsByKeyAsync"/>), without the bodies. A
    /// version written more than once is dated by its most recent write.
    /// Results are ordered newest publish first (<c>PublishedAt DESC</c>, then version). <see cref="ComponentVersionSummary.IsLatest"/>
    /// is the store's latest flag, which an explicitly versioned row takes only when it is the highest version so
    /// far — it is not publish order.
    /// Pass <paramref name="take"/> as <c>pageSize + 1</c> to determine <c>hasNext</c>
    /// without an extra COUNT query. Consumed by the component discovery version list.
    /// </summary>
    Task<List<ComponentVersionSummary>> GetVersionsPagedAsync(
        string key,
        int skip,
        int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pages the data rows of one instance, newest first (<c>EnteredAt DESC, Id DESC</c>). No-tracking read;
    /// whether a next page exists comes from reading one extra row, never from a COUNT. The rows are the STORED
    /// form — callers serve them only through <c>IInstanceDataReadService.ExposeAsync</c>.
    /// </summary>
    /// <param name="instanceId">Owning instance identifier.</param>
    /// <param name="page">1-based page number.</param>
    /// <param name="pageSize">Page size.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<HateoasPagedList<InstanceData>> GetDataHistoryPagedAsync(
        Guid instanceId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// One data row of one instance, no-tracking. Returns <c>null</c> when no row has <paramref name="rowId"/> or
    /// the row belongs to a different instance — a row is never served across instances.
    /// </summary>
    /// <param name="instanceId">Owning instance identifier.</param>
    /// <param name="rowId">The data row's id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<InstanceData?> FindDataRowAsync(
        Guid instanceId,
        Guid rowId,
        CancellationToken cancellationToken = default);
}

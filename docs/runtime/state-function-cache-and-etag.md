# Instance Function Cache and Fingerprint ETag (state, data, master, schema)

## Purpose

The state function (`GET .../functions/state`, long-polling) is the hottest read path in the
runtime: clients poll it continuously with `If-None-Match` until the instance reaches a terminal
status. Rebuilding the full response on every poll (aggregate load, authorization gate, role
filtering, canonical-JSON hashing) is wasteful because the answer only changes when the
instance's state or status changes.

The runtime therefore derives the ETag from a **state fingerprint** instead of the response
body, and backs it with a distributed response cache. The fingerprint is loaded by a
single-row projection query (the *light DB query*), so the dominant poll cycle is answered
without touching the aggregate, the cache, or the response builder.

## Request flow

```mermaid
flowchart TB
    A["GET /functions/state<br/>(long-poll, If-None-Match)"] --> B["Light DB query<br/>(single-row fingerprint projection)"]
    B --> C{Active subflow?}
    C -- yes --> S["Live evaluation<br/>(cache bypass, live ETag)"]
    C -- no --> D["Compute ETag<br/>(fingerprint + caller hash)"]
    D --> E{If-None-Match matches?}
    E -- yes --> R304["304 Not Modified<br/>(no cache access, no build)"]
    E -- no --> F["Redis cache GET<br/>(entry.Etag == etag?)"]
    F -- match --> R200C["200 from cache<br/>(no aggregate load)"]
    F -- "miss / stale" --> G["Full build<br/>(aggregate + auth + role filtering)"]
    G --> H["Cache SET (TTL 60s)"]
    H --> R200["200 + ETag"]
```

Edge cases not shown: when the fingerprint query finds no instance, the full path runs and
produces the proper error (404). When `StateFunctionCache:Enabled` is `false`, the left column
is skipped entirely, but the ETag is still computed with the same formula inside the full
build — toggling the flag never changes ETag semantics.

## The three structures

### Light DB query (fingerprint)

`IInstanceRepository.GetStateFingerprintAsync(identifier)` projects one row — no includes, no
aggregate materialization:

```
SELECT Id, Key, EffectiveState, Status, EffectiveStatus, FlowVersion,
       EXISTS(active SubFlow correlation)      AS HasActiveSubFlow,
       COUNT(correlations)                     AS CorrelationCount,
       COUNT(correlations WHERE IsCompleted)   AS CompletedCorrelationCount,
       MAX(correlations.CompletedAt)           AS LastCorrelationCompletedAt,
       MAX(correlations.SubFlowStateChangedAt) AS LastSubFlowStateChangedAt,
       HasActiveIncident
```

- Identifier resolution mirrors `FindByIdentifierAsReadOnlyAsync`: id first, then the most
  recent row by key (`ORDER BY CreatedAt DESC`).
- `HasActiveSubFlow` translates to an `EXISTS` subquery served by the partial index
  `IX_InstancesCorrelations_ActiveBlockingSubFlow` (`ParentInstanceId WHERE IsCompleted = false
  AND SubFlowType = 'S'`) — a single B-tree probe, not a correlation load.
- `EffectiveState` (not `CurrentState`) is used because subflow state changes are propagated
  upward into the parent's `EffectiveState` column.
- `EffectiveStatus` is its status counterpart: the deepest active SubFlow's status, else the row's
  own. Maintained by the busy walk on the way down and by the sub-item's rest-point notification on
  the way up. An accept that reserves a chain flips only the LEAF's row, so without this member an
  ancestor's fingerprint would be bit-identical across exactly the transition a cached body must not
  survive. **It is also served now**, as `metadata.effectiveStatus` — but responses read it
  through `Instance.GetEffectiveStatus`, which clamps a terminal propagated status on a still-running
  level back to that level's own status (see below). The column itself, and therefore this
  fingerprint, keeps the raw propagated value.
- The four **correlation aggregates** exist because the response body carries the full
  `correlations` list (active *and* completed). They run over the unfiltered correlation set and
  are served by `IX_InstancesCorrelations_ByParent` (`ParentInstanceId`, no filter) — the two
  partial indexes cannot serve them, since both exclude exactly the completed rows involved.
  Each mutation of the set moves at least one aggregate: a sub item starting moves
  `CorrelationCount`, terminating (or a revert) moves `CompletedCorrelationCount`, a
  revert-then-recomplete that restores both counts moves `LastCorrelationCompletedAt`, and a sub
  item advancing its own state moves `LastSubFlowStateChangedAt`.
- **`HasActiveIncident`** is the denormalized instance column maintained by the aggregate
  (`AddIncident` / `ResolveOpenIncidents`) and, since `v9`, the only incident data the body needs, so projecting it costs nothing — no join to the
  `InstanceIncidents` table. It is in the fingerprint because the body carries an `incident` block
  and an error-boundary transition can open (Abort + transition) or close (`FinalizeTransitionStep`)
  an incident without moving state or status.
- **Scheduled-job rows are deliberately not projected** (team decision, issue #864). The body's
  `kind: "scheduled"` transition entries are therefore *not* covered by cache validation — see the known-gap
  note under the ETag section below.

> **Invariant — the two build paths must agree.** The fast path fingerprints via this projection;
> the full-build path uses `InstanceStateFingerprint.FromInstance(instance, allCorrelations)`.
> The aggregate's own `ChildCorrelations` is loaded with an active-only filtered include, so it
> must never feed the aggregates — hence `allCorrelations` is a required argument rather than
> read off the instance. If the two disagree on one member, the full-path ETag never matches the
> one the fast path validates and every poll rebuilds the response. Guarded by
> `InstanceStateFingerprintQueryTests.ProjectionAndFromInstance_ProduceIdenticalFingerprints`.

### ETag

Computed by `IStateFunctionCache.ComputeEtag` — a deterministic SHA-256 hash (32 hex chars):

```
etag = h(responseShapeVersion | instanceId | effectiveState | status | flowVersion | callerHash
         | correlationCount | completedCorrelationCount
         | lastCorrelationCompletedAt | lastSubFlowStateChangedAt | hasActiveIncident
         | isAwaitingLongPollAck | dataSequence)
```

- **Deterministic across pods**: any instance of the service computes the same ETag for the
  same fingerprint, so 304 works with an empty cache (after TTL expiry, Redis flush, or
  failover).
- **`responseShapeVersion` guards runtime-side body changes** (`StateFunctionCache.ResponseShapeVersion`,
  currently `v16`). The material is derived from instance facts and caller scope only — it says nothing
  about what the body *contains*. So when a runtime release changes the body for an unchanged instance
  (v2 started listing the workflow-level `updateData` and `exit` transitions; v3 added the workflow's
  `functions` discovery links; v4 replaced that inline list with a `hasFunctions` flag plus a link to
  the `catalog` function; v5 began narrowing `availableTransitions` by per-state `availableIn` role
  grants, which can *remove* an entry a caller previously saw; v6 started listing scheduled
  transitions inside `transitions` as `kind: "scheduled"` entries with `executeAtUtc`; v7 gave the
  scheduled entries the uniform `href`/`view`/`schema` link objects with their capability flags
  hardcoded false — a temporary concession so domain clients that assume every `transitions[]` item
  carries the three links do not break; v8 added the always-present `incident` block with an embedded
  `active` summary; v9 replaced that block's content with links —
  `{ hasActiveIncident, active: { href }, history: { href } }`; v10 added the top-level `timeout`
  block, `{ key, target, executeAtUtc }`, omitted entirely when no workflow deadline is armed or once
  the polled instance's own status is terminal; v11 changed the **presence condition** of the
  `interaction` block from "the state declares one" to "an acknowledge is actually pending"
  (`Instance.IsAwaitingLongPollAck`) — a shape change with no new field, and exactly the kind a
  parked client would otherwise never see; v12 started carrying `annotations` on the
  `kind: "scheduled"` entries and on the `timeout` block; v13 restored the `interaction` block for a
  non-terminating long poll; v14 added `labels` and a `target` object to every `transitions[]`
  entry, the top-level `stateSubType` and `stateLabels`, and turned the `timeout` block's `target`
  string into the same object; v15 made each `transitions[]` entry's `view.loadData` carry the value
  declared on the transition's view binding instead of a constant; v16 added the instance row's `DataSequence` to the
  material, because the body carries the head row's `entityEtag` and a data-only write left it stale behind a 304),
  every previously issued ETag must be
  invalidated: otherwise a client
  long-polling an instance parked in a human state would keep receiving 304 and never observe the new
  shape. The same constant is a segment of the cache key, so bumping it also discards bodies written by
  the previous build. **Bump it in the same commit as any change to what the state body carries** —
  `StateFunctionCacheTests.BuildKey_ContainsResponseShapeVersionDomainWorkflowAndInstance` asserts the
  literal so the bump cannot be forgotten silently.
- **`functions.hasFunctions` is deliberately *not* in the ETag material.** It is a property of the flow
  version, which `InstanceStateFingerprint.FlowVersion` already covers, so it cannot change while an
  instance is parked. Adding it to the material would buy nothing and cost a hash input. What needed
  invalidating was each shape change, once — that is exactly what the `v3`, `v4` and `v5` bumps did.
- **`callerHash` is inside the hash**: the response is authorization- and localization-scoped,
  so a caller switching role, actor, or culture must never receive a false 304.
- **Subflow variant**: when an active subflow exists, the response content comes from a live
  subflow call, so the displayed state and status are folded into the hash:
  `h(... | displayedState | displayedStatus)`. The parent row's own `Status` cannot see
  subflow-internal Busy/Active flips (`PropagateEffectiveStateToParent` never touches `Status`) —
  that is what `EffectiveStatus` covers.
- **Correlation members are in the hash** because the body exposes the full `correlations` list:
  a sub item starting, terminating or advancing its state changes the body without touching the
  instance's own state or status, and a long-polling client would otherwise keep getting 304 and
  never observe it.
- **Scheduled-job changes are deliberately NOT in the hash** (team decision, issue #864). The
  body's `kind: "scheduled"` transition entries are built from the active scheduled-transition job rows, but
  the job set has no fingerprint member, so a job-set change with no state/status delta does not
  invalidate the ETag. **Known gaps, accepted**: a same-state re-arm (`updateData`/`$self` — the
  reserved path never commits an observable Busy flip), an inline A→B→A chain (one transaction,
  the intermediate state never commits), and a fired job rejected under a lock conflict (row
  deactivated, instance untouched) can each leave a parked client on a `304` with a stale
  `executeAtUtc` until the next fingerprint-visible change. The accepted mitigation is the
  transient Busy flip on the non-reserved paths plus natural state changes; conditional-GET usage
  is currently low and the team wants to observe the gap frequency before revisiting.
- **The `timeout` block needs no fingerprint member, and adds no gap.** Unlike the scheduled
  entries, its `executeAtUtc` is resolved once when the scheduler is armed and can never move
  afterwards — there is no re-arm path — and whether the block appears at all is governed by the
  instance's own `Status`, which is already hashed. So the two ways the block can change are both
  covered: a status move invalidates, and nothing else can change it. The `v10` bump was needed for
  the shape, once, not for the value.
- **The `interaction` block needs no fingerprint member either.** The token is armed inside the
  pipeline's own unit of work, and the pause it accompanies is a Busy rest — so the status the
  fingerprint already hashes moves with it, in the same commit. The `v11` bump was for the presence
  rule, once; there is no value here that can drift behind a 304 without a status move.
- **`annotations` need no fingerprint member.** On every `transitions[]` entry and on the `timeout`
  block they come from the definition (or, for the timeout, from the override stamped at start),
  so like `hasFunctions` they are a property of the flow version, which `FlowVersion` already
  hashes. The `v12` bump was for the shape — scheduled entries and the timeout block started
  carrying them — not for a value that could drift.
- **`labels`, `target`, `stateSubType` and `stateLabels` need no fingerprint member** for the same
  reason: they come from definitions, a property of the flow version (or, for a subflow's state,
  from the descended body the subflow variant already covers). The `v14` bump was for the shape.
- **A transition's `view.loadData` needs no fingerprint member** either: it is the `loadData`
  declared on the transition's view binding — the first entry's, since the state function does not
  evaluate view rules — so a property of the flow version. A binding that declares nothing keeps the
  value the path answered before: `true` for the instance's own transitions, `false` for a
  parent-added shared transition while a subflow is active. A subflow's own entries carry what the
  subflow answered. The `v15` bump was for the value's meaning (#1266).
- **`hasActiveIncident` is in the hash** because the body's `incident` block flips with it and the
  flag can move without a state/status change (Boundary Abort with a transition raises one,
  `FinalizeTransitionStep` resolves it). The flag is the block's *only* varying member: since `v9`
  the block carries links, not the incident, so `active` is either present or absent and both states
  are decided by the flag that is already hashed.
- **The old resolve-A-then-raise-B gap is gone, not merely rarer.** While the block embedded a
  summary, resolving incident A and raising incident B inside one parked state left the flag `true`
  on both sides, so a client validating with `If-None-Match` kept its `304` and went on showing A.
  Content no longer rides in the body, so there is nothing left to go stale: the client re-fetches
  the incident through `active.href` and gets B. Do not reintroduce an embedded summary here without
  bringing back this hole.
- **A transient `hasActiveIncident = true` window is expected on a boundary transition.** The task
  step commits the incident before it saves — that is what stops the fault path recording a
  duplicate — so a `rollback`/`notify` outcome opens the row, routes to its transition, and only
  then closes it at `FinalizeTransitionStep`. A client polling mid-flight can legitimately observe
  the flag set on a `Busy` instance; the final committed state is unchanged.
- Since `v16` the ETag **does** move on a data-only write: `Instances.DataSequence` (the head data row's per-instance
  sequence, read from the instance row — no join to `InstancesData`) is a fingerprint member, so the body's
  `entityEtag` / `X-Entity-ETag` can no longer lag a data write behind a 304. Before `v16` it lagged until the next
  state/status change.

### Distributed cache

`IStateFunctionCache` over Aether `IDistributedCacheService` (Redis):

```
key   = state-fn:{responseShapeVersion}:{domain}:{workflow}:{instance}:{callerHash}
value = { Etag, EntityEtag, Output }          # full role-scoped response body
TTL   = StateFunctionCache:TtlSeconds         # default 60s = client long-poll timeout
callerHash = h(role | roles | actor identity | culture | extensions | version)
```

- The cache serves only callers **without** a current ETag (first poll, evicted client state).
  Validation on a hit is a single ETag equality check — state, status, version, and caller
  scope are all inside the hash, so a matching entry is guaranteed fresh.
- Actor identity participates because `$InstanceStarter`/`$PreviousUser` pseudo-roles are
  matched against `ICurrentUser`; culture participates because state alias labels are
  localized.
- Cache failures never fail a request: read errors degrade to a miss, write errors are
  swallowed (`StateFunctionCacheError`, EventId 20404).
- The authorization gate (`IsInstanceQueryAllowedAsync`) is skipped on a validated hit by
  design: the key pins the caller, the fingerprint pins the instance facts the gate depends on.

## Subflow behavior

Instances with an open SubFlow correlation bypass the plain 304 fast path — the response is composed
from a live call to the subflow's own state function (`IInstanceQueryGateway`, in-process for
same-domain, HTTP/Dapr for cross-domain). That call benefits from the *subflow side's* own
fingerprint cache: the subflow service answers it from its Redis entry or fingerprint fast path like
any other state request.

The composed body is then written to the parent's cache as an **active-subflow snapshot**, under
`ActiveSubflowTtlMilliseconds` (default 500 ms) rather than the normal TTL, and carrying the parent's
own fingerprint ETag as `ParentEtag`. A later poll serves it only while BOTH hold: the entry has not
expired, and the parent's freshly computed fingerprint ETag still equals that `ParentEtag`. So on
this path a stale parent projection can hold a body for at most one snapshot TTL — unlike the
no-subflow path, where a matching ETag answers 304 with no TTL at all, and where `EffectiveStatus`
therefore cannot disagree with `Status` (the aggregate and the status CAS keep them equal whenever no
SubFlow owns the row). Concurrent misses are coalesced by a per-key build lease.

**The subflow call always returns a body — a 304 from the subflow is impossible by contract.**
The parent needs the subflow response to compose its own; it never sends `If-None-Match`
downstream. The in-process gateway maps only the typed `input.IfNoneMatch` (never set for this
call), and the remote path (`RemoteInstanceQueryAppService.GetFunctionWithStateAsync`)
explicitly strips `If-None-Match` from the forwarded caller headers — the caller's ETag belongs
to a different resource (the parent), and a false 304 would leave the composer with no body.

### `effectiveStatus` as a served value

`metadata.effectiveStatus` on the instance GET, the list view and `GetInstanceTask` comes from
`Instance.GetEffectiveStatus`, **not** from the raw column:

```
effectiveStatus = Status.IsTerminal || EffectiveStatus.IsTerminal ? Status : EffectiveStatus
```

**The propagated projection is served only while neither side is terminal.** A terminal status on
either side means the projection can no longer be trusted, and in both directions the state function
already answers with the instance's own status. `InstanceStatus.IsTerminal` is the single definition
both read.

- **Terminal projection, running level** — the SubFlow completion window. The child reached a
  terminal status and published it upward at its rest point, so the column holds `C`/`F` while the
  parent's correlation is still open and the parent is resuming. `BuildInstanceStateOutputAsync`'s
  `subFlowIsTerminal` guard drops the subflow view and answers `Busy`; the clamp matches it.
- **Terminal own status, non-terminal projection** — a cancelled or faulted level whose child was
  still Active. The write side cannot fix this one: the cascade completes the level while the child's
  correlation is still open (so `Instance.ResyncEffectiveStatus` no-ops), and cleanup closes the
  correlation afterwards with nothing left to restamp the column. The state function's descent finds
  no active correlation and reports the own status. Without this arm a cancelled parent served
  `effectiveStatus: "A"` against the state function's `"C"` — measured on 15 pre-existing rows in a
  local core database. The stale `EffectiveState` those same rows carry is the identical gap one
  column over, and is unchanged by this work.

It is deliberately **not** written as "active subflow ? projection : own status": the list query does
not include child correlations (`EfCoreInstanceRepository.IncludeListData` loads `DataList` only), so
that predicate is false for every list item and every parent inside a subflow would report its own
`Busy`. A columns-only rule answers identically on all three surfaces.

Two consequences worth knowing:

- **Filters and sorts see the raw column, not the clamp** — they run in SQL. A
  `filter={"effectiveStatus":{"eq":"Completed"}}` can therefore return a parent that is in the
  completion window and whose served `effectiveStatus` reads `Busy`.
- **`WorkflowLogs.EffectiveStatusDrift` (EventId 20445) is now a regression sentinel**, not a
  measurement. It fires on the full-build path whenever the stored projection disagrees with the live
  descent for an instance with an active SubFlow. Before it was served, drift only shortened a cached body's life; now it means a served field is wrong.

## Data function

The data function (`GET .../instances/{instance}/data` and `functions/data`) uses the same
mechanism with an instance-centric material — the data function signals **data and state
change points**, not extension flux:

```
etag      = h(generation | instanceId | dataSequence | effectiveState | flowVersion | callerHash)
dataEtag  = h(generation | instanceId | dataSequence |                  flowVersion | callerHash)
key       = data-fn:{generation}:{domain}:{workflow}:{instance}:{callerHash}
generation = v3[-nomask]                                   # SchemaMasking:Enabled=false
callerHash = h(roles | actor identity | culture | version)   # extensions deliberately EXCLUDED
```

- **The generation is in the key AND the ETag.** `v2` retired every entry written before
  `x-masking`. A prefix-only bump would have emptied the body cache but left the fingerprint fast
  path answering 304 to a client holding a pre-masking ETag — with its unmasked body. The masking
  switch is part of the generation for the same reason: it changes what a body means without a data
  write. (`hash` is applied on write, so its digest is data and needs no generation segment.) `v3` retired every entry written before
  `x-encryption.type: encrypt` (those bodies served `persisted`/`transport` fields in clear); `v4` every entry
  written before `x-roles` / `x-masking` inside array `items` took effect (vnext#1261). See
  [Field Masking and Encryption](../domain/field-masking.md).
- **A row carrying `encrypt` tokens is never cached.** An allow-listed caller's body holds the plaintext (Redis
  would keep it at rest), and a body built while a secret was unavailable holds tokens that must not outlive that.
- **Trigger-task reads are ordinary callers here.** A `GetInstanceData` task reads as its own credential (its mapping
  headers + the caller's `sub`/`act_sub`/`position`/`client_id`/`role` where unset), so its body is filtered for that scope and cached under it like
  any caller's; there is no system-read bypass. See [Field Masking and Encryption](../domain/field-masking.md).

- **Change signal is `Instances.DataSequence`** — the head row's per-instance write order, moved by every write that
  takes `IsLatest`, in the same statement as the data INSERT. `IInstanceRepository.GetDataFingerprintAsync` reads it
  from the instance row (primary key, no `InstancesData` access); the compiled and uncompiled forms are pinned equal.
  Until the instance-data head moved onto the instance row the signal was the IsLatest row's `ETag`, read through
  `UX_InstancesData_Instance_IsLatest`; the material changed once with that release (every data ETag moved once).
- **`flowVersion` is in the material** because a flow migration can change `x-roles` field
  filtering and extension definitions without a data write.
- **Extensions are outside the key and the ETag.** The ETag signals the data change point
  only; requests differing only in the requested extension list share one key and one ETag. (With
  an active SubFlow the child's data ETag joins the served ETag — see below — still a data signal,
  never a hash of extension output.)
- **Latest-data requests only.** Pinned-version requests (`?version=X`) bypass the fast path
  and the cache: a write into an *older* version line (`AddDataWithVersion`) creates a new row
  without touching the IsLatest row's ETag, so the latest-based material cannot see it. On the
  full path, pinned requests hash the **resolved** row's ETag instead — correct, because a
  write into that line produces a new row with a new ULID.
- **Active SubFlow: the ETag is composed with the child's.** The data body is always the parent's
  own `FindData` result, but its `extensions` come from the active `S` child — and while the child
  runs, the parent's data and effective state do not move (vnext#1084: a child writing data in the
  same state left the parent answering 304 to every poll). The ETag served is then
  `{etag}.{childEtag}` (`SubFlowDataEtag`), where `childEtag` is the child's own data-function ETag,
  composed the same way when the child itself waits on a SubFlow (`p.c.g`). The child part is the
  change signal of the child's extension output under the same "source is data" rule: the child's
  data and state, not its extension output.
  - **Fast path:** `HasActiveSubFlow` in the fingerprint → load the open correlation
    (`FindActiveSubFlowByParentAsReadOnlyAsync`, untracked, served by `IX_InstancesCorrelations_ActiveBlockingSubFlow`) and
    call the child's data function through `IInstanceQueryGateway` (in-process for a co-hosted domain,
    HTTP/Dapr otherwise) with `If-None-Match` = the child part — only when the parent part still
    matches. A 304 from the child is the parent's 304; no extension runs anywhere in the chain.
  - **Build path:** a 200 from that call is reused (one descent per request); otherwise the child is
    read unconditionally. Its `extensions` and ETag go into the response; the body cache stays
    data-only and keeps the parent's `dataEtag`.
  - **Child read fails:** the parent's data is served with an empty `extensions` block, as before, but
    with **no ETag**, so a client never pins that empty block behind a 304
    (`DataFunctionSubFlowReadFailed`, EventId 20521). A child-side exception (the in-process gateway
    runs the child's whole read) takes the same fallback; the caller's own cancellation propagates.
  - **Child answers without an ETag** (its own grandchild read failed, or a cross-domain child on an
    older runtime): its `extensions` are served, but the response has **no ETag** — the parent part
    alone never stands for a chain whose child part is unknown.
  - **Client rule:** a 200 that carries no ETag replaces the stored one — the client drops its
    `If-None-Match` until a response brings an ETag again. A client that keeps sending the old
    composed ETag would get a 304 once the child recovers and keep showing the empty `extensions`.
  - **Cross-domain:** the same gateway call — the remote client forwards `If-None-Match` and maps
    304; the child's ETag rides in the response body (`GetInstanceDataOutput.ETag`). Verified on the
    cross-domain lab with both discovery providers (`dapr`, `http`). The caller's own conditional
    headers (`If-None-Match`, `If-Match`, `If-Modified-Since`, `If-Unmodified-Since`) are removed from
    the headers handed to the child: the remote client merges input headers over the request it built,
    so the caller's composed `parent.child` value would replace the child part and the child would
    never answer 304 (the result stayed correct, but every poll ran the child's extensions). A
    cross-domain 304 is one service-invocation hop to the child's fingerprint path — measured locally
    over Dapr at ~4 ms p50 against ~2.4 ms for a co-hosted child.
  - **Cost:** an unchanged poll is three indexed reads (parent fingerprint, correlation, child
    fingerprint) instead of one; instances without an active SubFlow are untouched — same code path,
    same ETag bytes, no generation bump. A parent-only ETag issued before the SubFlow opened (or by an
    older runtime) gets one 200.
- A 304 answered from the fingerprint skips the aggregate load, the authorization gate, field
  filtering **and the extension run** — including always-on Global extensions, which are the
  most expensive part of a data read.

**The cache stores pure instance data — extension output is never cached:**

- An entry holds only the caller-scoped, field-filtered `Data` payload.
- A validated entry does **not** short-circuit the request: it feeds the **data portion** of
  the build (skipping the x-roles field filtering step — which may evaluate dynamic role
  scripts) while the extension pipeline **always runs fresh** against the raw instance data.
  This holds for every 200: whether or not the caller requested extensions, data comes from
  the cache when valid and extension output is never stale.
- Every latest-data 200 with a resolved data row warms the cache (data-only entry), including
  responses that carried extension output.
- Responses with no resolved data row are never cached.
- The heavy wins remain on the 304 fast path (no aggregate, no auth, no filtering, no
  extension run — including always-on Global extensions); the body cache additionally removes
  the field-filtering cost from every 200.

**Two identities, two questions.** `etag` is the REPRESENTATION ETag — what the caller receives
and what `If-None-Match` is matched against. `dataEtag` is the CACHE-VALIDITY identity stamped on
the stored entry, and it deliberately omits `effectiveState`. "May I answer 304?" depends on the
state, because the extension output a 304 withholds is derived from it. "Is the stored body still
the right body?" does not: an entry holds the field-filtered data payload only, which a transition
that writes no data leaves exactly as it was. Folding the state into the cache identity would
discard a still-correct body on every such transition — auto-transition hops included — and pay for
the x-roles filtering pass again for nothing. So after a data-less hop the caller correctly gets a
200 with fresh enrichment, served from the cached body.

**`EffectiveState` is part of the representation material.** Enrichment is a function of the instance as the
runtime owns it, not of the data rows alone: `ScriptContext` hands an extension the current
state precisely so scripts can make context-aware decisions, so an extension that reads it
changes its answer the moment the state moves. A transition that writes no data otherwise left
this ETag identical and the 304 served the previous state's enrichment — observed in the field
as a client replaying the previous state's `nextTransition` and being rejected with 403. The
schema function's ETag has always carried `effectiveState` for the same reason (its transition
resolution is state-dependent); the data function's omission was the asymmetry, not a
distinct policy. State-dependent `queryRoles` outcomes are re-evaluated on the same signal.

Accepted staleness (by design): the ETag tracks data and state, not extension output itself.
An extension whose answer varies on anything beyond those two — the wall clock, an external
call — can still be served 304 until the next data write, state change or flow migration;
clients that need such output fresh call without `If-None-Match` and always get a freshly
computed response.

## Single instance GET

`GET …/instances/{instance}` answers a latest read's `If-None-Match` from ONE primary-key projection of the instance
row (`IInstanceRepository.GetInstanceFingerprintAsync` → `InstanceGetFingerprint`: every instance column the body is
built from, plus `DataSequence`) — no data row, no correlations, no extensions:

```
etag = h("inst-v1" | dataGeneration | domain | workflow | id | key | flow | flowVersion | tags | currentState
         | effectiveState | status | effectiveStatus | type | state types/subtypes | stage | completedAt | duration
         | createdAt | modifiedAt | createdBy… | modifiedBy… | hasActiveIncident | dataSequence | callerScope)
callerScope = h(roles | actor identity | culture | requested extensions)   # version left out: latest reads only
```

- **Both paths hash the same record.** The fast path hashes the projection, the full build hashes
  `InstanceGetFingerprint.FromInstance(loaded)`; `InstanceGetFingerprintQueryTests` pins the compiled and uncompiled
  projections equal to the loaded aggregate.
- **Row security first.** A matching ETag still runs the row-security probe before the 304, so an instance the caller
  may not see answers the missing-instance 404, never a 304.
- **`dataGeneration`** is the data function's generation (`x-masking` switch), because the body's `attributes` go
  through the same exposure pass; the caller scope includes the requested extension list (it changes the body).
- **Every body field is covered or exempt by name.** `DataFunctionCacheTests.InstanceGetBodySources` maps each
  `GetInstanceOutput` field to the fingerprint members it is built from; a field added without an entry, a
  fingerprint member no field reads, or a member whose change does not move the ETag fails the build
  (`InstanceGet_EveryBodyField_IsCoveredByAnEtagTerm_OrANamedExemption`, `ComputeInstanceEtag_ChangesWithEveryFingerprintMember`).
- **A GET that runs an extension is never a 304.** Before the fast path is tried,
  `TryAnswerInstanceNotModifiedAsync` asks whether any extension would run for this request at
  `ExtensionScope.GetInstance`, with the selection the build itself uses (`InstanceExtensionService`
  `HasApplicableCoreExtensionsAsync` / `HasApplicableWorkflowExtensionsAsync`, sharing `IsExecutable` with
  `ProcessExtensionsAsync`): a core `Global` extension scoped `GetInstance` or `Everywhere` (asked before the
  projection), or an extension referenced by the instance's flow version (asked after it, the flow loaded by the
  fingerprint's `Flow`/`FlowVersion`) — `DefinedFlows` unless the request names other extensions only,
  `GlobalAndRequested` / `DefinedFlowAndRequested` only when the request's `extensions` names them (case-insensitive).
  A named extension that is not defined, does not resolve or is out of scope selects nothing, as in the build. When
  one applies, `If-None-Match` is not evaluated: the body is built, the extensions run and the answer is a 200 with the
  data and the extension output, even when the body is unchanged. The response still carries the body-hash ETag
  (`IRepresentationEtagService.Generate`), the validator of what was sent. The same holds for a pinned `?version=`
  read and for a caller whose roles did not resolve (`ExtensionsApplyAsync` on the full path). Before this release
  such a read answered 304 when the built body's hash matched. A core `Global` extension scoped `GetInstance` or
  `Everywhere` is domain-wide, so it turns the 304 off for every instance GET of the domain. The
  decision reads the component cache only (no database command when warm). Flows and requests with no applicable
  extension keep the one-projection fast path. A schema component republished under the same flow version is the
  data function's known nuance.
- **Pinned and failure paths keep the body hash.** A `?version=` read, or a caller whose roles cannot be resolved,
  gets the representation ETag of the built body (`IRepresentationEtagService.Generate`), as before.
- Outcome tag `notModified` / `build` on the request transaction; log 20526 `InstanceGetEtagNotModified` (Debug).

## Master and schema functions

Both return a resolved schema document (`GetSchemaOutput`) — the flow-level master schema for
`master`, the transition's schema for `schema` — and share one cache service
(`IInstanceSchemaFunctionCache`) and, by user decision, the data-centric change signal:

```
master etag = h(shapeVersion | instanceId | dataSequence | flowVersion | callerHash)
schema etag = h(shapeVersion | instanceId | dataSequence | effectiveState | flowVersion | callerHash | transitionKey)
master key  = master-fn:{shapeVersion}:{domain}:{workflow}:{instance}:{callerHash}
schema key  = schema-fn:{shapeVersion}:{domain}:{workflow}:{instance}:{callerHash}:{transitionKey}
callerHash  = h(roles | actor identity | culture | version)   # no extensions dimension
```

- `shapeVersion` (`InstanceSchemaFunctionCache.ResponseShapeVersion`, currently `v2`) plays the
  role `responseShapeVersion` plays for the state body: it is in the key, so a bump discards bodies
  an earlier build wrote, and in the ETag, so a client holding an earlier build's ETag gets a `200`
  with the new shape rather than a `304`. v2 added the schema component's `labels`. Bump it in the
  same commit as any change to what a master/schema body carries.
- `effectiveState` is only in the **schema** material: transition resolution
  (`ResolveTransition(transitionKey, currentState)`) is state-dependent, and
  `EffectiveState == CurrentState` whenever no active subflow exists.
- **Active subflow → full bypass** (both functions forward to the subflow's own function via
  the gateway). The subflow's body-embedded `ETag` is nulled on the forwarded response — it
  belongs to a different resource. Subflow calls never carry `If-None-Match` (the remote
  master/schema calls strip it from forwarded headers, like the state path).
- Only **successful** outcomes are cached (missing transition key, unresolvable transition,
  or missing schema reference are never written).
- A validated hit short-circuits fully (no aggregate load); the queryRoles gate is skipped on
  hits with the same justification as state/data — and note the master function's gate,
  previously disabled by a commented-out block, is now enabled (consistent with schema).
- Accepted staleness: republishing a schema component under the same version does not move the
  ETag (same class as a flow redeploy); data writes over-invalidate master/schema (harmless
  rebuilds, never staleness).
- Observability: shared EventIds 20420-20425 with a `{Function}` parameter
  (`InstanceSchemaFunctionCache*`), component types `master-fn` / `schema-fn`.

## State body and descent rules

These rules cover what the state function and its sibling read surfaces serve and from which level.

### Every built-in function descends — `data` only for its ETag and `extensions`

- **Every built-in instance function descends an active subflow; `data` descends only for its ETag
  and `extensions`.** The client holds the ROOT and never the leaf, so `state`, `authorize`, `view`,
  `schema`, `master` and `extensions` all walk into the active correlation. The **content** of `data`
  does not (its ETag and `extensions` do — [Data function](#data-function)), and the state body's own
  `data.href` addresses the polled instance, so a client following the link it was given reads the root's
  attributes while looking at the leaf's state. Measured, and pinned by
  `TheStateFunctionDescendsButTheDataFunctionDoesNot`; whether a client wants the case's data or the
  leaf's working copy is a product decision, not a settled one.

### Parent overrides resolve in one place per kind

- **The parent's subflow overrides resolve in ONE place per kind, and they REPLACE.** Override wins
  outright; absent an override the object's own definition applies. There is no merge — OR-ing the
  child's own grants back in hands the narrowing straight back to the roles it was taken from.
  `states`/`queryRoles` → `IsQueryAllowedAsync`; `transitions`/`roles` →
  `TransitionAuthorizationManager.EffectiveTransitionGrants`; `views` →
  `GetSubFlowViewWithOverrideAsync`. The first two read the map **stamped on the child**
  (`SubFlowTransitionOverrideReader` / `SubFlowStateOverrideReader`), which is the only form that
  works at a directly-addressed leaf; the legacy `views` map (`overrides.views` / `viewOverrides`,
  resolved through `GetSubFlowViewWithOverrideAsync`) is deliberately parent-side only and is not
  stamped — but the scoped `overrides.states.*.views` / `overrides.transitions.*.views` ARE stamped
  and resolved child-side; see *Parent overrides are resolved child-side, on the child's own state*
  below. Resolving per surface is how they diverged: at such a leaf `authorize` read the PARENT's definition,
  found nothing, and gave the OPPOSITE verdict to the state function for both roles.

### `authorize` answers two different questions

- **`authorize` answers two different questions and the parameter picks which.**
  `?transitionKey=` is actionability, `?queryRoles=true` is visibility — the state function's
  `transitions` and its 403 answer the same two. They must agree question-for-question, and the
  verdict is in the BODY on both statuses: a refusal is `403` with `{"allowed":false}`, so reading
  only the 200 turns every refusal into "no answer".

### `queryRoles` resolution honours the parent's stamped override

- **`queryRoles` resolution is one method, and it honours the parent's stamped override.**
  `TransitionAuthorizationManager.IsQueryAllowedAsync` resolves, highest first: the parent's stamped
  `subflow.state_role_overrides` entry for the instance's effective state → that state's own
  `queryRoles` → the workflow root's. It **replaces**, never merges — a parent that narrowed a child's
  visibility meant to narrow it. Every read gate goes through it: state, data, view, schema and
  incident functions, `authorize`'s query branch, and the human-task list. Reading the stamp there
  rather than per surface is what makes the narrowing apply wherever the child is reached from; the
  parent-side reader (`AuthorizeAppService`, `subFlowConfig.Overrides.States`) cannot serve it,
  because it needs an active SubFlow correlation that the child being asked about does not have.
  `SubflowStarter` had always written that map and nothing read it.

### `Instance.Type` is write-once

- **`Instance.Type` is write-once, and it is NOT the relationship check.** `R`/`S`/`P` records how
  the instance was *started*, derived once in `SetInfoMetadata` from `parent.id` + `parent.flowtype`
  and never updated (latched on `IsTransient`; the EF property is pinned clean in
  `EfCoreInstanceRepository.UpdateAsync`). **`parent.flowtype` alone is not a discriminator** —
  `SetInfoMetadata` `TryAdd`s the instance's OWN workflow type code there when the key is absent, so
  a workflow whose definition declares `type: "S"` and is started directly through the API carries
  `parent.flowtype: "S"` with no parent at all, and `IsSubFlow` answers true for it. Several
  vnext-example workflows are in exactly that shape. `IsSubFlow`/`IsSubItem` and every `parent.*`
  reader are deliberately UNTOUCHED — do not "unify" them with `Type`; that is a behaviour change
  (it would restore output mapping for those roots and stop their empty-parent subflow-terminal
  events) and needs its own council row and measured evidence. Served as `metadata.type` on the
  instance GET, the list view and `GetInstanceTask`; filterable/sortable as **`instanceType`**, never
  the bare `type`, which would collide with a same-named business attribute. Not in the state body,
  so `ResponseShapeVersion` is unaffected. Adding a column to the aggregate? Add it to
  `CreateSnapshot` too — `EffectiveStatus` was forgotten there once and every script read the
  constructor default.

### `incident` block

- **`incident` block**: always present, and it carries **links, not content** — `{ hasActiveIncident, active: { href } (only while the flag is true), history: { href } }`. Identical on the state body and on `metadata.incident` (single GET and list). `active.href` → `GET …/instances/{instance}/incidents/active` (newest unresolved, **404 `Instance:100037`** when none is open — a normal answer, since a retry can resolve between the poll and the follow-up); `history.href` → the paged history. Same `queryRoles` gate as the state function on both, and no stack trace anywhere. When lifted from an active subflow, `active.href` addresses the **leaf that owns the incident** while `history.href` stays on the polled instance. `HasActiveIncident` is a fingerprint member so raise/resolve without a state change moves the ETag. **Do not put incident fields back in the body**: the embedded summary is what made the state function read the incident table on its hottest path and what created the resolve-A-then-raise-B stale-`active` hole, both of which the link form removes.

### Scheduled entries in `transitions`

- **Scheduled entries in `transitions`**: the state body lists the runtime's armed scheduled transitions inside the existing `transitions` array as `{ name, kind: "scheduled", executeAtUtc, href, view, schema }` entries, appended after the available transitions and built from active `InstanceJob` rows (`JobType.ScheduledTransition`) whose `ExecuteAt` is stamped at scheduling time from the same instant the Dapr job is armed with. Each carries the transition definition's `annotations`, resolved via the job's `SourceState` (null, not a failure, when it no longer resolves) — every `transitions[]` kind carries annotations. The href/view/schema links use the same url shapes as triggerable entries but with `hasView`/`loadData`/`hasSchema` hardcoded false — a TEMPORARY uniformity concession for domain clients (they will adapt); scheduled transitions remain System-actor-gated at execution, so the href is not callable. Not role-filtered; not merged from subflows. Job-set changes deliberately do NOT participate in the fingerprint ETag (team decision, issue #864) — same-state re-arms can leave the scheduled entries stale behind a 304; documented as a known gap in `docs/runtime/state-function-cache-and-etag.md`.

The workflow-level `timeout` block of the state body is described in
[Workflow Timeout](workflow-timeout.md); `interaction.longPoll` authorization in
[Long-Poll Termination](../domain/long-poll-termination.md).

## Configuration

```json
"StateFunctionCache": {
  "Enabled": true,
  "TtlSeconds": 60
},
"InstanceFunctionCache": {
  "Enabled": true,
  "DefaultTtlSeconds": 60
}
```

Orchestration host `appsettings.json`. `Enabled=false` is the kill switch (full evaluation on
every request); TTL bounds only the residual staleness of parts not covered by the fingerprint
— fingerprint-covered changes are detected on every request via the projection query.

**Workflow-author TTL** (data/view/schema family — not the state function): the flow
definition may declare

```json
"functionCache": { "ttlSeconds": 120 }
```

(`Definitions.FunctionCacheDefinition`, bound to `Workflow.FunctionCache`). When present and
positive it overrides `InstanceFunctionCache:DefaultTtlSeconds` for that workflow's built-in
function cache entries; the single value covers all built-in functions of the workflow.

## Observability

| EventId | Name | When |
| --- | --- | --- |
| 20400 | `StateFunctionCacheHit` | Cached response served (ETag equality validated) |
| 20401 | `StateFunctionCacheMiss` | No entry for the caller scope |
| 20402 | `StateFunctionCacheInvalidated` | Entry ETag no longer matches the current fingerprint ETag |
| 20403 | `StateFunctionCacheBypassedForSubFlow` | Active subflow — live evaluation |
| 20404 | `StateFunctionCacheError` | Cache operation failed; degraded to miss |
| 20405 | `StateFunctionEtagNotModified` | 304 answered from the fingerprint alone |
| 20410-20414 | `DataFunctionCache*` / `DataFunctionEtagNotModified` | Data-function counterparts of the above |
| 20420-20425 | `InstanceSchemaFunctionCache*` | Master/schema counterparts (shared quintet + subflow bypass, `{Function}` = master/schema) |

Cache operations are traced under the `BBT.Workflow.Cache` activity source
(component types `state-fn`, `data-fn`, `master-fn`, `schema-fn`).

## Key implementation files

| Concern | File |
| --- | --- |
| Flow orchestration | `src/BBT.Workflow.Application/Instances/InstanceQueryAppService.cs` (`GetInstanceStateAsync`, `TryServeStateFromFingerprintAsync`) |
| ETag + cache | `src/BBT.Workflow.Application/Instances/Caching/StateFunctionCache.cs` |
| Fingerprint record | `src/BBT.Workflow.Domain/Instances/InstanceStateFingerprint.cs` |
| Projection query | `src/BBT.Workflow.Infrastructure/Instances/EfCoreInstanceRepository.cs` (`GetStateFingerprintAsync`) |
| Options | `src/BBT.Workflow.Application/Instances/Caching/StateFunctionCacheOptions.cs` |

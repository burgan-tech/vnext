# Instance Data Merge Concept

## Purpose

Instance data is immutable, versioned workflow state. Each write creates a new
`InstanceData` record that contains the complete merged payload for that version, not only
the delta. This gives readers a stable latest snapshot while preserving history.

## Boundaries

The `Instance` aggregate owns data history. Pipeline steps and tasks may add data through
domain methods, but they should not manually rewrite old records. Query services expose
latest data, history, and ETag-aware conditional reads.

## Architecture Flow

1. Instance starts with an initial data payload.
2. A task or script produces a JSON payload.
3. Domain logic merges the new payload into the previous full payload.
4. A new semantic version is assigned with a major/minor/patch strategy.
5. The previous latest row is no longer latest.
6. The new row receives `IsLatest`, its `Sequence`, its numeric `Major`/`Minor`/`Patch`, `ETag` and `DataHash`;
   the instance row's head columns move with it in the same statement (see [Head on the instance row](#head-on-the-instance-row)).

**One version per transition hop.** Inside a hop, steps 2–3 happen in memory: the request body,
every task output and an agent's summary merge into the hop's buffer (`Instance.DataBuffer`), where
later tasks, scripts and rules of the same hop read the merged content. The hop's flush writes steps
4–6 once: one row whose version is ONE bump of the head by the strongest strategy the hop's appends
carried (no version gaps), merged onto the head read under the instance row lock inside the flush
transaction — a concurrent write that moved the head is kept, never overwritten. Example: a hop at `1.0.1`
whose three tasks write patch-strategy outputs used to store `1.0.2`, `1.0.3`, `1.0.4`; it now stores one
row, `1.0.2`. A minor body mapping plus patch tasks bumps minor once (`1.0.1` → `1.1.0`). Other requests
see the hop's data only after it commits. A single task's own output stays on its task journal row
(`InstanceTasks.Response`). `updateData`, SubFlow output mapping, publish and instance creation are not
hops: each of their appends is its own version, written at once. See
[Hop flush](../architecture/workflow-execution-pipeline.md#hop-flush).

## Contracts

| Field | Contract |
| --- | --- |
| `Version` | Semantic version string incremented by version strategy. |
| `Sequence` | Per-instance write order 1, 2, 3 … across every version, assigned by the write service under the instance row lock (`COALESCE(MAX)+1` inside the INSERT). Unique with the instance (`UX_InstancesData_Instance_Sequence`). Served as `sequence` on the data-history items (was `versionNo`, an ordinal within one version string). |
| `Major` / `Minor` / `Patch` | The leading numeric `MAJOR.MINOR.PATCH` of `Version` (`InstanceDataVersionNumbers.Parse`), null when the version does not start with three numbers of at most nine digits followed by the end, `-` or `+`. The string stays the identity for everything the numbers cannot express (pre-release, `-pkg.`, `+metadata`). |
| `IsLatest` | Exactly one latest row per instance. |
| `ETag` | Conditional-read token for state and data functions. |
| `DataHash` | Normalized JSON hash for content change detection. |
| `Data` | Full merged JSON snapshot for that version. |

### Head on the instance row

`Instances` carries the head's numbers: `DataMajor`, `DataMinor`, `DataPatch` and `DataSequence` (nullable, no
index; null for an instance without data). They name the `IsLatest` row and are written only by
`InstanceDataWriteService`, in the same statement as the data INSERT (a data-modifying CTE) — EF never writes them
(`AfterSaveBehavior.Ignore`), so a detached `Update` of a stale aggregate cannot move them back. Invariant, on every
write path (start, hop flush, `updateData`, SubFlow output mapping, publish, seed): the four head columns and the
`IsLatest` row change in one transaction and always agree (`InstanceDataHeadInvariantTests`).

The columns are mapped like any other: the aggregate (`Instance.DataSequence` …, private setters, set from the row
the write service persisted) and every projection read them. Only EF's write is suppressed.

Cost: a hop that writes data now updates the `Instances` row twice in its transaction — the CTE's head UPDATE, then
EF's own UPDATE of the hop's instance changes — so each data write leaves one extra heap tuple version of the
instance row. The CTE's UPDATE touches only unindexed columns, so it is a HOT update when the page has room (no index
entries; pinned by `The_hop_head_update_is_heap_only_and_updateData_pays_what_its_touch_paid`). `updateData`'s CTE
also stamps `ModifiedAt`, which feeds the indexed generated `LastTouchedAt`, so it is not HOT — the same as the
separate touch UPDATE it replaces, one statement fewer. The two writes are not folded into one: EF can only write the
head if the columns stop being ignored, and then a detached aggregate's whole-row `Update` (which marks every column
modified) writes a stale head back over a concurrent writer's — the hazard the ignore closes. Folding EF's columns
into the CTE instead would move the aggregate's change tracking into hand-written SQL.

What reads them:

- **The lock prologue.** The `FOR UPDATE` on the instance row returns `DataSequence`; the head row (with its body)
  is read only when it differs from the head the writer already holds, by `(InstanceId, Sequence)`. An unmoved head
  costs no `InstancesData` read and no extra command.
- **Fingerprints.** The state function (`ResponseShapeVersion` `v16`), data, schema and master fingerprints and the
  parked-gate recheck take the head from the instance row — no join to `InstancesData`. The single instance GET
  answers `304` from a projection of the instance row (`InstanceGetFingerprint`) without loading the data row.
  See [State function cache and ETag](../runtime/state-function-cache-and-etag.md).
- **Pinned reads.** `?version=` on the instance GET and the data function loads the instance latest-only and reads
  the resolved version's row alone (`FindDataByVersionAsync`). The candidates are narrowed in SQL by
  `Major`/`Minor`/`Patch` (`InstanceDataVersionNumbers.CandidatesFor`); `FindBestMatch` still decides among them, so
  the answer equals resolution over the whole history. The artifact form's package fallback (`00.01.417`) and
  requests whose segments do not fit the numbers keep the string path.

`IsLatest` and its partial unique index, the GIN index and the x-indexed projections are unchanged.

Upgrading: migration `20261203162539_InstanceDataSequenceAndHeadVersion` rewrites every `InstancesData` row of each
schema in one transaction (measured locally: about 62 s per million rows for the rewrite, 72 s in all for one million)
and doubles the table on disk until vacuumed. Operator steps (stop hosts, disk headroom, row count against the
DbMigrator command timeout, `VACUUM (ANALYZE)` afterwards): vnext-meta migration `instance-data-sequence-migration`.

Versioning convention:

- Patch: task result or compatible value update.
- Minor: additive schema/data expansion.
- Major: breaking data shape change.

## Merge Semantics — the Sharp Edges (client-facing)

Every transition body is merged into instance data **deeply and unconditionally** — there
is no replace mode, no per-transition opt-out, no schema-level flag
(`CreateTransitionRecordStep` applies it to every body; the merge is
`JsonCanonicalizer.MergeAndCanonicalize`, legacy twin `JsonData.Merge` →
`ObjectMerger.MergeValues`). Three consequences every client team must design for
(finding AB-18, [vnext-client-sdk-core#58](https://github.com/burgan-tech/vnext-client-sdk-core/issues/58)):

- **Objects merge per key, recursively.** A field you did not send survives; a field you
  send overwrites. Sending an *untouched photograph* of a record therefore overwrites every
  field in it with the possibly-stale values you read — send deltas, not snapshots, on
  schema-less transitions.
- **A `null` never clears an existing key.** A `null` in the delta for a key that already exists leaves
  the stored value unchanged (`JsonCanonicalizer`); a `null` for a new key is written. Use an explicit
  sentinel value where "clear" must be expressible (e.g. `defaultVersion: "latest"` in
  [flow default version](../runtime/flow-default-version.md)).
- **Arrays are replaced wholesale, never merged element-wise**
  (`CollectionMergeStrategy` — this is also what allows *removing* items from a list). A
  stale `documents` array in any body silently deletes items a concurrent writer added.
  If two writers touch the same array, serialize them at the workflow level or model the
  collection as a keyed object.

A per-transition `bodyMode: merge | input-only` opt-out has been asked for and is an open
design question — `input-only` interacts with the full-merge invariant above (every version
carries the complete state), so it needs its own decision before any implementation.

### Where One Payload Gets Persisted (storage multiplication)

A transition body — a base64 file included — is stored, verbatim or merged, in each of
(finding AB-21): the transition record (`InstanceTransitions.Body`), the task journal per
task (`InstanceTasks.Request`, potentially `Response`/`InvocationResult`), the merged
snapshot (`InstancesData.Data`, once per version row — one per hop), and — for an async accept — the
background-job row Aether persists it in (`sys_queues.BackgroundJobs.Payload`; the scheduler
itself is armed with a reference to that row, not the body, so it is not a further copy). All of these
are `jsonb`, and base64 TOAST-compresses poorly: a 1 MiB file costs several MiB of storage
per transition that carries it. Prefer uploading bytes to a document store and passing a
reference through the workflow; a platform-level document-offload story (store once,
reference everywhere) is an open ask on the same finding.

A flow with `attributes.history: "none"` (vnext#1006) drops most of these copies: no transition
record, no task journal, and the merged snapshot is buffered across the stage's inline hops and written
once (at Finish, at a SubFlow handoff, at rest or on a fault) — one `InstancesData` row per instance without SubFlow, at most
`1 + 2·N` with N SubFlow states. See [History Mode](../runtime/history-mode.md).

## Failure Modes

- Invalid JSON schema input fails before unsafe data is persisted.
- Duplicate version sequence is guarded by database uniqueness.
- Out-of-order readers should use ETag or `sequence` rather than timestamps alone.
- Scripts that mutate a copied `ScriptContext` must apply changes back to the live
  `TransitionExecutionContext`.

## Observability

Data changes affect state/data function ETags. Data sink and monitoring components can
observe instance and transition persistence without changing the domain write model.

## Change Safety

- Do not mutate historical rows to repair current state.
- Do not expose internal `CurrentState` when external clients need `EffectiveState`.
- When adding query filters, keep JSON-path filtering consistent with schema validation rules.
- Treat data shape changes as contract changes for SDK and client teams.

## References

- `src/BBT.Workflow.Domain/Instances/Instance.cs`
- `src/BBT.Workflow.Domain/Instances/InstanceData.cs`
- `src/BBT.Workflow.Domain/Execution/Transitions/Context/TransitionExecutionContext.cs`
- `src/BBT.Workflow.Infrastructure/Data/InstancesModelCreatingExtensions.cs`
- `orchestration/BBT.Workflow.Orchestration.HttpApi.Host/Controllers/Functions/Handlers/DataFunctionHandler.cs`


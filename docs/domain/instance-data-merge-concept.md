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
6. The new row receives `IsLatest`, `VersionNo`, `ETag`, `DataHash`, and history ordering.

## Contracts

| Field | Contract |
| --- | --- |
| `Version` | Semantic version string incremented by version strategy. |
| `VersionNo` | Instance-global monotonic sequence assigned by database trigger. |
| `IsLatest` | Exactly one latest row per instance. |
| `ETag` | Conditional-read token for state and data functions. |
| `DataHash` | Normalized JSON hash for content change detection. |
| `Data` | Full merged JSON snapshot for that version. |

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
- **The body must be a JSON object.** Instance data is a JSON object, and a body is merged into
  it key by key. A body that is an array, a string, a number or a boolean has no keys to merge, so
  a transition or start **without a mapping** refuses it before admission with **400
  `Instance:100058`** and nothing is touched (`TransitionValidationService`). Before this guard,
  such a body replaced the whole document (`{"attributes": [1, 2, 3]}` left the instance with the
  data `[1, 2, 3]`) or faulted the instance under a master schema. A top-level non-object body
  sent without `x-vnext-payload-mode: raw` cannot be bound to the envelope and gets the same 400.
  A transition with a mapping (script or declarative `output` block) still takes any JSON body: the
  mapping builds the object that is written. Outputs follow the same rule: a task output (or its output
  mapping) that is not an object fails that task — its error boundary decides, an unhandled one faults
  the instance (`TaskExecutionEngine`; a response that already failed keeps its own failure); a
  transition mapping that returns one fails the step; a start mapping fails the start with 400 (with
  `history: none` it runs in the start hop and faults the instance). The write funnel keeps the
  invariant for every writer (`InstanceDataWriteService` refuses a non-object delta), and a JSON `null`
  output writes nothing. A retry with a non-object body is refused before the instance is unfaulted.

**Removing a key, clearing a value with `null` or editing one array element** is what a merge cannot
express. A flow can declare its `updateData` transition with `inputFormat: { type: json-patch }` and take an
RFC 6902 JSON Patch document instead of a merge body: `add` / `remove` / `replace` applied to the stored data
under the row lock, with index-based array edits — see [JSON Patch Input](json-patch-input.md). Every other
transition keeps the merge.

A per-transition `bodyMode: merge | input-only` opt-out has been asked for and is an open
design question — `input-only` interacts with the full-merge invariant above (every version
carries the complete state), so it needs its own decision before any implementation.

### Where One Payload Gets Persisted (storage multiplication)

A transition body — a base64 file included — is stored, verbatim or merged, in each of
(finding AB-21): the transition record (`InstanceTransitions.Body`), the task journal per
task (`InstanceTasks.Request`, potentially `Response`/`InvocationResult`), the merged
snapshot (`InstancesData.Data`, once per version row), and — for an async accept — the
background-job row Aether persists it in (`sys_queues.BackgroundJobs.Payload`; the scheduler
itself is armed with a reference to that row, not the body, so it is not a further copy). All of these
are `jsonb`, and base64 TOAST-compresses poorly: a 1 MiB file costs several MiB of storage
per transition that carries it. Prefer uploading bytes to a document store and passing a
reference through the workflow; a platform-level document-offload story (store once,
reference everywhere) is an open ask on the same finding.

A flow with `attributes.history: "none"` (vnext#1006) drops most of these copies: no transition
record, no task journal, and the merged snapshot is buffered in memory and written once (at Finish,
at a SubFlow handoff or on a fault) — one `InstancesData` row per instance without SubFlow, at most
`1 + 2·N` with N SubFlow states. See [History Mode](../runtime/history-mode.md).

## Failure Modes

- Invalid JSON schema input fails before unsafe data is persisted.
- A non-object body for a transition, start or retry without a mapping is a 400 (`Instance:100058`);
  a non-object task or mapping output fails that task or step with the same code. Instance data never
  stops being a JSON object.
- A JSON Patch `updateData` refused at the apply changes nothing and never faults the instance: a sync caller
  gets the refusal (400 / 409 / 503), an async hop is closed as failed with Warning `10294`
  ([JSON Patch Input](json-patch-input.md#when-the-apply-refuses)).
- Duplicate version sequence is guarded by database uniqueness.
- Out-of-order readers should use ETag or `VersionNo` rather than timestamps alone.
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


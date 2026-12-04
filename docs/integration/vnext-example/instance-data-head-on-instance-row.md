---
product: vnext-example
milestone: v0.0.109
status: pending
---

# Instance data head on the instance row (`sequence`, instance GET 304, pinned reads) — Handoff for vnext-example

## Context

- vNext PR: not opened yet (branch `claude/single-commit-hop-phase5a-d5cb28`, single-commit hop Phase 5A).
- Milestone: v0.0.109. Whether this ships under v0.0.109 or under 1.0.0 is not decided yet.
- Needs this runtime built locally; the schema migration `20261203162539_InstanceDataSequenceAndHeadVersion` runs on
  the next DbMigrator start (stop the hosts first; old hosts fail on the renamed column).

## What changed in the runtime

- `InstancesData.VersionNo` (ordinal within one version string) is now `Sequence`, the per-instance write order
  1, 2, 3 … across every version; data-history items serve `sequence` instead of `versionNo`.
- `Instances` carries the head: `DataMajor`, `DataMinor`, `DataPatch`, `DataSequence`, always equal to the `IsLatest`
  row (same transaction, every write path).
- State / data / master / schema ETags are computed from `DataSequence` (state body `v16`); they change once, and the
  state ETag now moves on a data-only write.
- `GET …/instances/{instance}` answers `If-None-Match` with `304` from one projection of the instance row.
- `?version=` (instance GET, data function) loads the instance latest-only and reads one data row.

Source of truth: `vnext-meta/unreleased/instance-data-head-on-instance-row.json`,
`docs/domain/instance-data-merge-concept.md` § Head on the instance row,
`docs/runtime/state-function-cache-and-etag.md` § Single instance GET.

## What this product must do

- **Existing scripts that read the old column break** (read-only search of the main checkout):
  `api-tests/data-integrity-lab/integrity-lab-test.py` (lines ~295–320) and
  `api-tests/subflow-orchestration/updatedata-concurrency-test.py` (lines ~246–254) query `"VersionNo"` and assert
  it is contiguous *within each version*. Rewrite to `"Sequence"`: contiguous and unique **per instance**
  (`1..COUNT(*)`), and the `IsLatest` row is the one `Instances."DataSequence"` names (the old "IsLatest sits at its
  line's MAX(VersionNo)" check no longer applies). The comment in `core/Workflows/data-integrity-lab/src/LabParStep*Mapping.csx`
  ("VersionNo stays sequential") becomes "Sequence stays sequential per instance".
- **Integration tests** (README + `TEST-SCENARIOS.md` row; extend an existing data scenario if one fits):
  - `sequence` field: start, three `updateData` → `data/history` items carry `sequence` = 4, 3, 2, 1 (newest first,
    unique, no `versionNo` key); a published/seeded lower version gets the next sequence and is not the head.
  - Head invariant (DB, in the api-tests that have `psql`): after start, a hop with task outputs, `updateData`, a
    SubFlow output mapping and a lower-version publish, for every touched instance
    `Instances.DataSequence = InstancesData.Sequence` and `DataMajor/Minor/Patch = Major/Minor/Patch` of the
    `IsLatest` row (exactly one).
  - State ETag on a data-only write: poll state → ETag E; `updateData` that does not change the state; poll with
    `If-None-Match: E` → `200` (was `304` before `v16`), body `entityEtag` changed.
  - Instance GET: GET → ETag G; GET with `If-None-Match: G` → `304`; `updateData` → GET with `G` → `200`.
    With row security: a request whose row rule excludes the instance, sending a matching `G`, gets `404`, never
    `304`. With a `Global` extension whose output changes between calls (a MockLab counter) and no instance write: GET
    with `G` → `200` with the fresh extension value and a new ETag (a read that runs an extension takes the full path,
    `InstanceGetEtagLab` test E flips from `304` to this). Repeating with the new ETag while the counter does not
    move → still `200` with the data and the extension output (a read an extension applies to is never a `304`).
  - Pinned read: after 1.0.0 → 1.0.1 → 1.1.0, `GET …?version=1.0.1` and `functions/data?version=1.0` return the
    1.0.1 data; `?version=9.9.9` → not found as before.
- **DbCostLab:** five new rows (Db.* spans per request; no row security; flow without extensions except `get-instance-304-extended`):

  | Row | Before (master) | After (this runtime) | Note |
  |---|---|---|---|
  | `get-instance-304` (latest, matching `If-None-Match`) | 2 (instance + latest row, open correlations) plus the full body build | 1 (instance-row projection) | +1 row-security probe when the flow declares `rowSecurity`, both columns |
  | `data-function-304` | 1 fingerprint (joined the `IsLatest` row) | 1 fingerprint (instance row only, no `InstancesData`) | count unchanged; the SQL no longer touches `InstancesData` |
  | `state-function-304` | baseline (measure) | same as before | count unchanged; ETag changes once on upgrade |
  | `get-instance-304-extended` (latest, matching body-hash `If-None-Match`, flow with an applicable extension, unchanged output) | `304` after 2 plus the full body build and the extension run | `200` with data and extension output; flow-defined extension: 3 (instance-row projection, then the same full path); core `Global` extension: 2 (decided before the projection) | status flips from `304` to `200`; the extension decision reads the component cache only; this read never gets the 1-command path |
  | `get-instance-version` (`?version=` older than latest, instance with N data rows) | 3 (instance, **all N data rows with bodies**, correlations) | 4 (instance + latest row, correlations, candidate version strings, the one row) | +1 command, bodies read N → 2; set the ceiling from the measured value |

  Existing rows: unchanged Db.* counts expected — the data write keeps its two round trips
  (`Db.LockAndReadHead`, `Db.InsertInstanceData`). Inside them: the lock batch no longer transfers the head row's
  body when the head did not move, and `updateData` sends one statement fewer (its `ModifiedAt` touch rides in the
  data INSERT's statement).

## Contract and examples

```json
{ "items": [ { "id": "…", "version": "1.0.1", "sequence": 3, "enteredAt": "…", "eTag": "…", "isLatest": true } ],
  "page": 1, "pageSize": 20, "hasNext": false }
```

```sql
SELECT i."Id" FROM "<schema>"."Instances" i
JOIN "<schema>"."InstancesData" d ON d."InstanceId" = i."Id" AND d."IsLatest"
WHERE i."DataSequence" IS DISTINCT FROM d."Sequence" OR i."DataMajor" IS DISTINCT FROM d."Major"
   OR i."DataMinor" IS DISTINCT FROM d."Minor" OR i."DataPatch" IS DISTINCT FROM d."Patch";   -- must return no row
```

## Acceptance

- The two api-tests scripts pass against this runtime with the `Sequence` assertions.
- The new scenarios pass; DbCostLab rows recorded with ceilings from the measured values.

## Out of scope

- Large-schema migration timing (measured in the runtime repo; see migration `instance-data-sequence-migration`).

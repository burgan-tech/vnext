---
product: vnext-docs
milestone: v0.0.109
status: pending
---

# Instance data head on the instance row (`sequence`, version numbers, instance GET 304) — Handoff for vnext-docs

## Context

- vNext PR: not opened yet (branch `claude/single-commit-hop-phase5a-d5cb28`, single-commit hop Phase 5A).
- Milestone: v0.0.109. **Open question:** whether this ships under v0.0.109 or under the 1.0.0 release is not decided
  yet; the frontmatter follows the rest of the single-commit hop series until it is.
- Follows [single-commit-hop-cross-request-guards](single-commit-hop-cross-request-guards.md).

## What changed in the runtime

- **`versionNo` → `sequence` (breaking).** Every instance data row gets a per-instance write order 1, 2, 3 … across
  all versions. The data-history items (`GET …/instances/{instance}/data/history`, `…/data/history/{rowId}`) serve
  it as `sequence`; `versionNo` (an ordinal within one version string) is gone.
- **The instance row carries its data head:** the head's numeric `MAJOR.MINOR.PATCH` and its `sequence`, written in
  the same statement as the data row. Nothing a client sends changes.
- **ETags change once.** The state, data, master and schema function ETags are computed from the instance row's head
  instead of the head row's ETag; the state body moves to `ResponseShapeVersion` `v16`. A client holding an old ETag
  gets one `200`. From now on the **state** function's ETag also moves on a data-only write (`entityEtag` no longer
  lags behind a `304`).
- **Instance GET 304 without loading data.** `GET …/instances/{instance}` with `If-None-Match` (latest read) answers
  `304` from the instance row, after the row-security check (a caller who may not see the instance still gets `404`).
  This applies only when no extension runs for the read. When at least one does (a core `Global` extension, one the
  flow defines, or a requested one), the GET is always a `200` with the data and the extension output, even when
  nothing changed: `If-None-Match` is not evaluated (before this release such a read was a `304` on a matching
  body hash). The response still carries an ETag (the body's hash). A domain-wide core `Global` extension therefore
  turns the `304` off for every instance GET of the domain. The latest-read
  ETag of a read without extensions changes once.
- **The entity ETag does not change.** `X-Entity-ETag`, `entityEtag` in bodies and the history items' `eTag` keep the
  data row's own ETag, same value and format; no write takes it as a precondition.
- **`?version=` reads one row.** A pinned read (instance GET, data function) no longer loads the whole data history;
  the version resolution rules are unchanged.
- **Database migration** `20261203162539_InstanceDataSequenceAndHeadVersion` renumbers every data row per schema;
  stop the domain's hosts before it runs and plan time and disk for large schemas.

Source of truth: `vnext-meta/unreleased/instance-data-head-on-instance-row.json` (migrations
`instance-data-history-sequence`, `instance-data-head-etag-material`, `instance-get-304-from-instance-row`,
`instance-data-sequence-migration`), `docs/domain/instance-data-merge-concept.md` § Head on the instance row,
`docs/runtime/state-function-cache-and-etag.md` § Single instance GET.

## What this product must do

- `docs/api-reference/rest-api.md` (data history, line ~502, and the English twin): item fields
  `id`, `version`, **`sequence`**, `enteredAt`, `eTag`, `isLatest`, `data`; say what `sequence` means and that it
  replaced `versionNo`.
- `docs/components/workflow.md` (line ~1047, and the English twin): the data row identity sentence
  ("`MAX(VersionNo)+1`") becomes "the next per-instance `sequence` (`MAX(Sequence)+1` under the instance row lock)".
- Instance GET page: a conditional-read paragraph (`If-None-Match` → `304`, a read that runs extensions is always a `200`, pinned
  `?version=` keeps the body-hash ETag).
- State function / long-poll page: since `v16` the ETag moves on a data-only write; one-time ETag change on upgrade.
- Release notes / breaking-changes blog: the four migration entries above, with the operator steps of
  `instance-data-sequence-migration` (stop hosts, disk headroom, row count per schema vs the DbMigrator command
  timeout, `VACUUM (ANALYZE)` afterwards).

## Contract and examples

```json
{ "items": [ { "id": "…", "version": "1.2.0", "sequence": 7, "enteredAt": "2026-12-03T10:00:00Z",
               "eTag": "01J…", "isLatest": true } ],
  "page": 1, "pageSize": 20, "hasNext": false }
```

Before → after for one instance that wrote 1.0.0, 1.0.0, 1.0.1, then published an older 0.9.0:

| Row | `versionNo` (before) | `sequence` (after) |
|---|---|---|
| 1.0.0 (first) | 1 | 1 |
| 1.0.0 (second) | 2 | 2 |
| 1.0.1 | 1 | 3 |
| 0.9.0 (published later, not the head) | 1 | 4 |

## Acceptance

- No page describes `versionNo` as a current field; the data-history example carries `sequence`.
- The ETag and `304` paragraphs above are on the instance GET and state function pages.

## Out of scope

- Internal columns (`Major`/`Minor`/`Patch`, `DataSequence`) are not client contract; mention them only on an
  operator/upgrade page.

---
product: vnext-forge
milestone: v0.0.109
status: pending
---

# Data-history `versionNo` → `sequence` — Handoff for vnext-forge

## Context

- vNext PR: not opened yet (branch `claude/single-commit-hop-phase5a-d5cb28`, single-commit hop Phase 5A).
- Milestone: v0.0.109 (whether it ships under v0.0.109 or 1.0.0 is not decided yet).

## What changed in the runtime

The data-history items of `GET …/instances/{instance}/data/history` and `…/data/history/{rowId}` carry `sequence`, the
row's per-instance write order (1, 2, 3 … across every version), instead of `versionNo` (an ordinal that restarted
for every version string). `versionNo` is no longer sent. Source of truth:
`vnext-meta/unreleased/instance-data-head-on-instance-row.json` (migration `instance-data-history-sequence`).

## What this product must do

Found by a read-only search of the vnext-forge main checkout:

- `packages/services-core/src/services/quickrun/quickrun-schemas.ts:348` — `dataHistoryItemSchema` requires
  `versionNo: z.number().int()`. Against this runtime every data-history response fails validation, so the Instance
  Monitor's Data tab breaks. Replace it with `sequence: z.number().int()` (accept both during a mixed-version period
  if Forge must talk to older runtimes too).
- `packages/designer-ui/src/modules/instance-monitor/model/dataAttribution.ts:62-64` — `rowLabel` builds
  `v{version} #{versionNo}` because the ordinal restarted per version; `sequence` alone now identifies a row
  (for example `#{sequence} · v{version}`).
- `packages/designer-ui/src/modules/instance-monitor/components/DataTab.tsx:74` and `compareOrder` — ordering by
  `enteredAt` with list-position tie-break was a workaround; order by `sequence`.
- Fixtures and tests: `test/fixtures/quickrun/getDataHistory.json`, `getDataHistoryRow.json`,
  `test/quickrun-service.test.ts:345`, `data.vitest.test.tsx`, `dataHistoryState.vitest.test.ts`,
  `dataAttribution.vitest.test.ts`.

## Contract and examples

```json
{ "id": "…", "version": "1.0.1", "sequence": 3, "enteredAt": "…", "eTag": "…", "isLatest": true }
```

## Acceptance

- The Instance Monitor Data tab loads history from this runtime; rows are labelled and compared by `sequence`.

## Out of scope

- No other Forge surface reads the renamed field (search covered `vnext-forge`; `vnext-client-view-renderer` has no
  `versionNo` use).

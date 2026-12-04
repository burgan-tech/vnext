---
product: vnext-docs
milestone: v0.0.109
status: pending
---

# JSON Patch input for updateData — Handoff for vnext-docs

## Context

- vNext PR: the vnext#1233 PR of milestone v0.0.109
- Milestone: v0.0.109
- Issue: https://github.com/burgan-tech/vnext/issues/1233
- Prepared change: vnext-docs branch `docs/json-patch-update-data` (from `main` 87accbe, commit 3deaad9), pushed; no PR yet

## What changed in the runtime

A workflow's `updateData` transition can declare `inputFormat: { "type": "json-patch", "scope"? }` and then takes an
RFC 6902 JSON Patch document (`add`, `remove`, `replace`) as the top-level array body of
`PATCH …/transitions/{key}`, sync or async, applied all or nothing to the stored data under the row lock. Field
security is decided from the operations; a refusal at the apply never faults the instance; a retry takes no body.

Source of truth: `docs/domain/json-patch-input.md` (runtime rules and error codes), `vnext-meta/unreleased/json-patch-input.json`.

## What this product must do

- A concept page (TR default locale + EN): declaring it, the request, operations on objects and arrays, the rules on
  top of the RFC, field security, what happens sync vs async, retry, error codes `Instance:100059`–`100066`,
  configuration.
- Sidebar entry after Instance Data; a JSON Patch paragraph in the workflow component page (updateData section) and
  a sentence in the Instance Data page; a note on the REST API page's transition PATCH.

The prepared branch has all of these (`docs/concepts/json-patch-input.md`, its EN twin, `sidebars.ts`, the workflow
and instance-data pages, the TR REST API page; the EN tree has no REST API page). The pages carry
"<sup>New</sup> v0.0.109" — correct it if the milestone changes.

## Acceptance

- `npm run build` and `npm run typecheck` pass on the branch (both locales build; the broken-anchor warnings are in older blog posts).
- The page's example request round-trips against a runtime with the feature.

## Out of scope

- Client SDK usage (the SDK's own docs cover `startTransition({ jsonPatch })`).

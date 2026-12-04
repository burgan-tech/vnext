---
product: vnext-schema
milestone: v0.0.109
status: pending
---

# JSON Patch input for updateData — Handoff for vnext-schema

## Context

- vNext PR: the vnext#1233 PR of milestone v0.0.109
- Milestone: v0.0.109
- Issue: https://github.com/burgan-tech/vnext/issues/1233
- Prepared change: vnext-schema branch `feature/json-patch-input-format` (from `master` b3f6172, commit 4578f85), pushed; no PR yet

## What changed in the runtime

A workflow's `updateData` transition can declare `inputFormat: { "type": "json-patch", "scope"?: "<JSON Pointer>" }`.
That transition then takes an RFC 6902 JSON Patch document (`add`, `remove`, `replace`) instead of a merge body.
Publish refuses `json-patch` on any transition but `updateData`, beside a `mapping` or an `output` block, or with a
`scope` that is not a camelCase JSON Pointer below the root.

Source of truth: `docs/domain/json-patch-input.md`, `TransitionInputFormat` and `WorkflowValidator` in vnext,
`vnext-meta/unreleased/json-patch-input.json`.

## What this product must do

- `schemas/workflow-definition.schema.json`:
  - `updateDataTransition.properties.inputFormat` → `$ref: #/definitions/transitionInputFormat`;
  - a new definition `transitionInputFormat`: `type` enum `merge | json-patch` (required), `scope` string (max 1024,
    a JSON Pointer of camelCase segments, never `""`, no `-` segment), `additionalProperties: false`; `scope` is not
    allowed with `merge`;
  - on `updateDataTransition`: `json-patch` excludes `output` and a non-null `mapping`.
- `test/validate-workflow-documents.js`: valid and invalid `inputFormat` cases.
- `docs/components/workflow-definition.md`: the `inputFormat` row and a `transitionInputFormat` section.

The prepared branch has all three; `npm test` passes there (278 cases) and eslint is clean.

## Contract and examples

```json
"updateData": {
  "key": "update",
  "target": "$self",
  "triggerType": 0,
  "versionStrategy": "Minor",
  "inputFormat": { "type": "json-patch", "scope": "/documents" }
}
```

Invalid: `inputFormat` on a state transition, `"scope": ""`, `"scope": "/Documents"`, `"scope": "/list/-"`,
`json-patch` with `mapping` or `output`, `scope` with `type: merge`.

## Acceptance

- A definition with the example above validates; each invalid example fails.
- The schema package version that carries it is released before or with runtime v0.0.109.

## Out of scope

- `inputFormat` on any transition but `updateData` (the runtime refuses it at publish).

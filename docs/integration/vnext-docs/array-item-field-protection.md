---
product: vnext-docs
milestone: v0.0.107
status: pending
---

# Field protection inside array items — Handoff for vnext-docs

## Context

- vNext PR: burgan-tech/vnext — `fix(authorization): apply x-roles, x-masking and x-encryption inside array items`
- Milestone: v0.0.107
- Issue: https://github.com/burgan-tech/vnext/issues/1261 (source: https://github.com/burgan-tech/vnext-client-sdk-core/issues/106)

## What changed in the runtime

- `x-roles` declared on a property inside an array's `items` used to be published and **ignored**: the field was served
  to every caller. It is now removed from every element the caller may not see, on every guarded read (instance GET,
  list, `functions/data`, sync response, Get* tasks, transition history), at any depth.
- `x-masking` and `x-encryption` inside `items` (refused at publish until now) are accepted: masking per element on read,
  `hash` / `encrypt` per element on write, a scalar `items` schema included. Every encrypted element is its own token;
  the exempt caller reads every element's plaintext, everyone else each element's token. A script opens one element with
  `context.Instance.DecryptAsync("documents[0].ssn")`.
- Grants are evaluated per path, never per element: `x-roles` removes a **field** from every element; it never drops
  elements, and a `$.context` grant cannot vary by element.
- Publish now **warns** (the publish still succeeds) about `x-roles` where the runtime ignores it (under `$defs`/`$ref`,
  combinators, conditionals, `additionalProperties`, `patternProperties`, `prefixItems`, a tuple `items`, on an `items`
  schema itself, a non-array value, two declarations on one path). It refuses a malformed grant inside items and a
  masked or encrypted item field below an ancestor with a filter keyword.
- A Manual transition without a data mapping whose body writes an array whose element fields the caller cannot see or
  sees masked is refused with **400 `Instance:100056`** (an array is replaced whole on write).
- List queries refuse filter / sort / groupBy / aggregation on a masked or encrypted item path or any ancestor
  (400 `Validation:900010`).
- A client may send an array's tokens and digests back at other positions (reorder, delete), each stored value at most as
  often as it is stored (400 `Instance:100041` otherwise).

Source of truth: `docs/domain/field-masking.md` § Inside array items; vnext-meta migrations
`x-roles-inside-array-items-applied` and `field-protection-placement-and-array-write-rules`, known issues
`item-field-protection-getstar-writeback`, `item-field-protection-rollout-floor` and `item-field-encryption-token-move`.

## What this product must do

- Field-protection page (`x-roles` / `x-masking` / `x-encryption`): a section "Inside array items" with the rule-key
  table (array path + field, no index) and the "fields, not elements" rule.
- Schema authoring guide: the placement rules (where each keyword takes effect, which placements publish warns about).
- Encryption page: the per-element token, the concrete path for `DecryptAsync`, and the echo rule inside arrays.
- Error-code reference: `Instance:100056` (400), the widened `Validation:900010` and `Instance:100041`.
- Client guidance: a caller that reads an array's elements incompletely edits it through a transition with a mapping;
  a direct body that resends such an array is refused.
- Release notes for v0.0.107: a fix (not breaking): fields that were wrongly visible inside arrays are now protected.

## Contract and examples

```json
"documents": { "type": "array", "items": { "type": "object", "properties": {
  "title":   { "type": "string" },
  "addedBy": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } }
```

A caller without `auditor` reads `documents: [ { "title": "…" }, … ]`; `PATCH …/transitions/edit-documents` with a
`documents` body from that caller → `400 Instance:100056`.

## Acceptance

- The docs say that `x-roles` inside items hides a field in every element and never filters elements.
- The placement warnings, the per-element encryption and the three error codes are documented.

## Out of scope

- Selecting elements by content and `additionalProperties` dictionaries.

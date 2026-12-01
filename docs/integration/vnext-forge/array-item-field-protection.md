---
product: vnext-forge
milestone: v0.0.107
status: pending
---

# Field protection inside array items — Handoff for vnext-forge

## Context

- vNext PR: <https://github.com/burgan-tech/vnext/pull/1377>
- Milestone: v0.0.107
- Issue: <https://github.com/burgan-tech/vnext/issues/1261>

## What changed in the runtime

- `x-roles`, `x-masking` and `x-encryption` declared on a property inside an array's `items` now protect that field in
  every element, at any depth (arrays of objects, arrays inside elements, arrays of arrays). `x-masking` and
  `x-encryption` also work on a scalar `items` schema (`items: { "type": "string" }`). Until this release `x-roles`
  there was published and ignored, and `x-masking` / `x-encryption` there were refused at publish.
- Publish **warns** (the publish still succeeds) about `x-roles` where the runtime never reads it: under `$defs`/`$ref`,
  combinators, conditional schemas, `additionalProperties`, `patternProperties`, `prefixItems` or a tuple `items`, on an
  `items` schema itself, a non-array value, or two declarations on one runtime path.
- Publish **refuses** a malformed grant inside items, and an `x-masking` / `x-encryption` inside items below an ancestor
  (the array included) that declares `x-filterOperators`, `x-sortable` or `x-indexed`.
- A Manual transition without a data mapping whose body writes such an array, from a caller who reads its elements
  incompletely, is refused with 400 `Instance:100056`.

Source of truth when this page and the engine disagree: `docs/domain/field-masking.md` § Inside array items, the
publish rules in `src/BBT.Workflow.Domain/Definitions/Schemas/FieldMaskingDefinition.cs`, and the vnext-meta fragment
`vnext-meta/unreleased/array-item-field-protection.json`.

## What this product must do

- Schema designer: offer `x-roles`, `x-masking` and `x-encryption` on properties inside an array's `items` (and
  `x-masking` / `x-encryption` on a scalar `items` schema); stop flagging them there.
- Schema designer: do not offer `x-filterOperators`, `x-sortable` or `x-indexed` on an array, or an ancestor of it,
  whose items hold a masked or encrypted field.
- Publish result: show the new `x-roles` placement warnings next to the field, and the two new errors above.
- Script editor: `context.Instance.DecryptAsync` takes a concrete path with element positions
  (`"documents[0].ssn"`, `"grid[1][0].cell"`, `"codes[2]"`).
- Transition form or guidance: a client that edits an array it reads incompletely needs a transition with a data
  mapping (the mapping reads `context.Instance.Data`, the stored data, and appends or edits there).
- Error-code reference: `Instance:100056` (array write refused), and the widened `Instance:100041` and
  `Validation:900010`.

## Contract and examples

```json
"documents": { "type": "array", "items": { "type": "object", "properties": {
  "title":   { "type": "string" },
  "addedBy": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] },
  "iban":    { "type": "string", "x-masking": { "operator": "mask",
               "params": { "keepFirst": 2, "keepLast": 4 },
               "roles": [ { "role": "auditor", "grant": "allow" } ] } },
  "ssn":     { "type": "string", "x-encryption": { "type": "encrypt",
               "roles": [ { "role": "auditor", "grant": "allow" } ] } } } } }
```

- The rule key is the array path plus the field, never an element position: `documents.addedBy`, `documents.iban`,
  `documents.ssn`.
- A caller without `auditor` reads `documents` without `addedBy`, with every `iban` masked and every `ssn` as a token.

## Acceptance

- The example above can be authored and published from the designer without a designer-side error.
- `x-roles` placed under `$defs` or a combinator is shown as a warning that it has no effect there.
- `x-filterOperators` cannot be added to `documents` while `documents.iban` is masked.

## Out of scope

- Selecting array elements by their content (for example a role-based menu that shows some elements only):
  `x-roles` hides a field in every element, it never drops elements.
- `additionalProperties` dictionaries.

---
product: vnext-docs
milestone: v0.0.107
status: pending
---

# Protected fields in list queries — Handoff for vnext-docs

## Context

- vNext PR: burgan-tech/vnext — `fix(authorization): refuse list queries on fields the caller cannot read` (link added when opened)
- Milestone: v0.0.107 (to confirm at release)
- Council: `2026-11-30-query-leak-protected-fields` (Chair ruling pending)

## What changed in the runtime

- The instance list (and the GetInstances task) used to compute group keys and aggregates from the raw stored value
  (whatever `EnforceMasterSchemaFiltering` said), and with that setting off to accept any filter or sort. Only `encrypt` paths were refused,
  so a caller read the raw value of a field that every read surface masked or hid for it.
- Now a filter (every operator), sort, group key or aggregate on an `x-roles` / `x-masking` field the caller cannot
  read on every instance — or on an ancestor or descendant of it — is refused with **400 `Validation:900010`**,
  whatever `EnforceMasterSchemaFiltering` says. The message names the field only.
- Only grants made of static roles or `$Everyone` can open such a field to a query; a caller allowed or mask-exempted
  only through `$InstanceStarter`, `$PreviousUser`, `$user.`, `$userBehalfOf.` or `$role.` grants is refused.
- Hash fields stay queryable (everyone reads the digest). `x-masking` is ignored while `SchemaMasking:Enabled` is off.
- In a GetInstances task, a master-schema query refusal is now a validation failure (previously a Failure).

Source of truth: `docs/domain/field-masking.md` § Queries; `docs/contracts/instance-query-validation-breaking-changes.md`
§ 9; vnext-meta migration `list-query-protected-fields-refused`, known issue `list-query-guard-default-version-schema`
(the old `list-filter-probes-guarded-fields` is closed).

## What this product must do

- Field-protection page: a "Queries" section — which query parts are refused, the static-grant rule, the ancestor rule.
- Instance list / GetInstances task reference: the refusal and its error code; how to query a protected field (a
  credential whose static role may read it).
- Error-code reference: the widened meaning of `Validation:900010`.
- Release notes: breaking for callers that relied on the leak, callers allowed only through instance-bound grants, and
  GetInstances tasks that query such fields under a credential that cannot read them.

## Contract and examples

```json
"iban": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 },
          "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } }
```

`GET …/instances?groupBy={"fields":["id","attributes.iban"]}` as a viewer → `400 Validation:900010`
("Field 'iban' cannot be grouped or aggregated."); as `morph-idm.auditor` → 200 with the groups.
`filter={"attributes":{"iban":{"startsWith":"TR"}}}` as a viewer → 400, whatever `EnforceMasterSchemaFiltering` says.

## Acceptance

- The docs state which query parts are refused, for whom, and that only static-role grants open a field to queries.

## Out of scope

- Event selectors (`FindByFilterAsync`) — not guarded, already documented.

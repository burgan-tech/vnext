---
product: vnext-docs
milestone: v0.0.109
status: pending
---

# Non-object request body refused — Handoff for vnext-docs

## Context

- vNext PR: burgan-tech/vnext — `fix(instance-data): refuse a non-object body instead of replacing the instance data`
- Milestone: v0.0.109
- Issue: https://github.com/burgan-tech/vnext/issues/1398 (found while analysing vnext#1233, JSON Patch input)

## What changed in the runtime

Instance data is a JSON object that every request body is merged into key by key. A body that is an array, a string,
a number or a boolean has no keys to merge: before this change a transition or start **without a mapping** stored it
as the whole document (`{"attributes": [1, 2, 3]}` left the instance with the data `[1, 2, 3]`), or faulted the
instance when the flow has a master schema. It is now refused with **400 `Instance:100058`** before admission and
nothing is touched. A top-level non-object body sent without `x-vnext-payload-mode: raw` answers the same 400 (it
answered 500). A transition with a mapping still takes any JSON body. A task or mapping output that is not an object
fails that task or step instead of replacing the data.

Source of truth: `docs/domain/instance-data-merge-concept.md` (Merge Semantics — the body must be a JSON object),
`docs/contracts/api-and-service-contracts.md` (Request body shape), `vnext-meta/unreleased/non-object-body-refused.json`.

## What this product must do

- Error-code reference: add `Instance:100058` (400, `target: attributes` or `body`; for a task output the
  `target` is the task key and the task fails instead of an HTTP answer).
- Note that the rule covers every hop that carries a body — Event, Scheduled and Automatic hops too, not
  only client calls: a transition without a mapping refuses a non-object payload.
- Client guidance on request bodies (transition, start, retry): the body — or its `attributes` — must be a JSON
  object; a non-object body goes only to a transition with a mapping, sent with `x-vnext-payload-mode: raw` or as
  `{ "attributes": [ … ] }`.
- Flow-author guidance on mappings and task outputs: a mapping or task output must return an object; a `null` output
  writes nothing.

## Contract and examples

```http
PATCH /api/v1/core/workflows/orders/instances/{id}/transitions/update?sync=true
Content-Type: application/json

{ "attributes": [1, 2, 3] }
```

```json
{ "status": 400, "errorCode": "Instance:100058",
  "detail": "The request body is a JSON array, but instance data is a JSON object that a body is merged into key by key. …" }
```

## Acceptance

- The error-code reference lists `Instance:100058` with its three targets (`attributes`, `body`, task key).
- The request-body page states the object rule and the mapping exception.

## Out of scope

- JSON Patch input (vnext#1233), whose bodies are arrays, is a separate change with its own handoff.

---
product: vnext-helm-charts
milestone: v0.0.109
status: pending
---

# JSON Patch input for updateData — Handoff for vnext-helm-charts

## Context

- vNext PR: the vnext#1233 PR of milestone v0.0.109
- Milestone: v0.0.109
- Issue: https://github.com/burgan-tech/vnext/issues/1233

## What changed in the runtime

A workflow's `updateData` transition can take an RFC 6902 JSON Patch document. Two optional keys control it; both
have code defaults, so no environment needs a value to get the feature.

Source of truth: `WorkflowExecutionOptions.InstanceDataWriteOptions` in vnext, `docs/domain/json-patch-input.md`
§ Configuration.

## What this product must do

- Expose as overridable values on the **Orchestration** host (the transition pipeline runs there); do not hard-code
  different defaults:
  - `WorkflowExecution__InstanceDataWrite__JsonPatchInput` — `true`. The switch: `false` refuses every JSON Patch
    request with `400` `Instance:100063`; the body is never read as a merge instead.
  - `WorkflowExecution__InstanceDataWrite__JsonPatchMaxOperations` — `100`. Most operations per document; the
    runtime clamps it to 1–1000.

## Acceptance

- Both keys render into the Orchestration deployment only when set in values.

## Out of scope

- Execution, Inbox and Outbox hosts: they do not read these keys.

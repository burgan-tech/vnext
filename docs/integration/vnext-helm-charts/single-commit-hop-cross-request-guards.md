---
product: vnext-helm-charts
milestone: v0.0.109
status: pending
---

# Single-commit hop: SubProcess pending-correlation TTL — Handoff for vnext-helm-charts

## Context

- vNext PR: https://github.com/burgan-tech/vnext/pull/1397 (stacked on https://github.com/burgan-tech/vnext/pull/1396)
- Milestone: v0.0.109

## What changed in the runtime

A SubProcess task now records the relation it is about to create in the system cache (Redis) before it
starts the child, so a child that finishes before its parent's transition commits is redelivered instead
of dropped. The record lives for a configurable time and is never removed explicitly.

New key: `Workflow:SubProcess:PendingCorrelationTtlSeconds` (env
`Workflow__SubProcess__PendingCorrelationTtlSeconds`), integer seconds, default `210`, must be positive
(startup fails otherwise). Read by the Orchestration host (writer: the SubProcess task; readers: the
sub-item terminal and state-change receivers).

Source of truth: `vnext-meta/unreleased/single-commit-hop-cross-request-guards.json` (feature
`subProcessPendingCorrelationGuard`), `docs/architecture/subflow-execution.md` § SubProcess pending
correlation.

## What this product must do

- Expose the key as an optional value for the Orchestration deployment (for example
  `orchestration.subProcess.pendingCorrelationTtlSeconds`), rendered only when set; unset means the
  runtime default `210`.
- Document in `RESOURCE_TUNING.md`: the default 210 s covers the inbox redeliveries at about 0, 60 and 180 s
  (default `Aether:Inbox:RetryBaseDelay` 1 min, doubling); a domain that changes the inbox backoff sizes the
  TTL to its attempt times (the attempt at about 420 s needs about 450 s; beyond the attempt that
  dead-letters, about 900 s with the defaults, a stray delivery dead-letters instead of being dropped).
- The guard needs one cache shared by every Orchestration replica of a domain — the chart's default Redis
  system cache. No change if the chart already wires Redis for the system cache.

## Contract and examples

```yaml
orchestration:
  env:
    - name: Workflow__SubProcess__PendingCorrelationTtlSeconds
      value: "210"
```

## Acceptance

- `helm template` with the value unset renders no `Workflow__SubProcess__PendingCorrelationTtlSeconds`.
- With the value set it renders the env var on the Orchestration container only.
- `RESOURCE_TUNING.md` describes the key and its relation to the inbox retry settings.

## Out of scope

- Inbox retry settings themselves (unchanged).
- Execution, Inbox and Outbox workers: they do not read the key.

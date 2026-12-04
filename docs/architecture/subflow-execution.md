# Subflow Execution

## Purpose

Subflows let one workflow instance start and coordinate another instance. The runtime supports
blocking SubFlow (`S`) and non-blocking SubProcess (`P`) relationships. Both create a distinct child
instance and an `InstanceCorrelation`; their parent-continuation behavior differs.

**The two are started from different places, and that is a platform rule, not a preference.** A
**state** starts a SubFlow and only a SubFlow: `state.subFlow.type` must be `S`. A **SubProcess** is
started by its own task, `SubProcessTask` (`TaskType.SubProcess = 14`), which starts the child and
creates the correlation itself. The convention is that a SubProcess may not start another SubProcess,
though — as noted under *Authoring rule* below — nothing currently enforces that half. Everything below
about state-level subflow machinery therefore describes `S`; see *Authoring rule* under
[`S` and `P` Semantics](#s-and-p-semantics).

Runtime-generated child start and child retry calls use `sync=true`, regardless of the parent
request mode or the authored `S`/`P` type. An active-child forward goes through the
[transition proxy](subflow-transition-proxy.md) in the parent's resolved mode (an async request stays
async); only the legacy forward job forces `sync=true`. Here, synchronous
means the command awaits the child's current pipeline activation until it reaches a rest point; it
does not wait through future human input or external events.

## Start Flow

The credential headers a child is started with (`sub`, `act_sub`, `position`, `client_id`, `role`) follow one rule,
shared by the SubFlow start and by the `SubProcess`, `Start` and `DirectTrigger` tasks: the input mapping decides, a
blank value included, and only an absent credential is filled from the caller. The rule, its scope and the identity a
same-domain child is stamped with are in
[Caller credential on instance calls](../domain/role-grant-authorization.md#caller-credential-on-instance-calls).

1. `HandleSubFlowStep` creates the correlation and queues `StartSubflowJob` as post-commit work.
2. `TransitionRunner` commits and disposes the parent stage.
3. `StartSubflowJobHandler` reloads the parent through `FindForSubflowStartAsync`, builds the mapping
   context, and enters a child trace lane. The reload is one statement: the parent row joined with its
   latest data row and the one correlation by id, both at most one row, so a split query would only add
   two round trips.
4. `SubflowStarter` evaluates input mapping and calls `IInstanceCommandGateway.StartSubAsync` with
   `sync=true` and `StrictIdempotency=true`.
5. The routed gateway executes locally for the same domain or uses Dapr service invocation for a
   different domain.

The child receives fixed parent metadata in `ExtraProperties`: parent id/key/domain/flow/version,
parent state and transition, flow type, and root instance id. Input mapping may supply attributes,
key, tags, headers and route values; framework-owned parent/root headers replace mapping values.

## `S` and `P` Semantics

| Type | Started by | Parent behavior | Child terminal behavior |
| --- | --- | --- | --- |
| SubFlow (`S`) | A state (`state.subFlow`), via `HandleSubFlowStep` → `StartSubflowJob` | Parent remains Busy with an open correlation and hands continuation ownership to the child. | Completion applies output mapping, closes correlation, then resumes the parent from `ClearBusyOnResumeStep` (order 79). Fault/cancellation propagate through their terminal services. |
| SubProcess (`P`) | `SubProcessTask` (`TaskType.SubProcess = 14`), which creates the correlation itself | Parent continues; the relationship never marks the parent Busy. | Correlation is completed and persisted; normal completion does not resume the parent pipeline. |

### Authoring rule

`state.subFlow.type` must be `S`. A `P` relationship is authored as a **task**, never as a state. The
platform convention is also that a SubProcess may not start another SubProcess — but that half is not
enforced anywhere today: `WorkflowValidator.ValidateStateSubFlowType` inspects only `state.SubFlow` on
the workflow being validated, and detecting a `SubProcessTask` inside a workflow that some other
definition uses as a `P` child would need cross-workflow analysis a single-workflow validator cannot
do. Treat it as a convention authors must follow themselves, not a guarantee the runtime gives you.

This rule explains why the runtime reads `S` wherever a *state-level* relationship is meant, and those
readers are correct rather than narrow — do not widen them to include `P`:

| Reader | Filter |
| --- | --- |
| `Instance.HasActiveSubFlow` | open correlations with `SubFlowType.SubFlow` |
| `Instance.Subflow` | first open correlation with `SubFlowType.SubFlow` |
| `Instance.AddCorrelation` | marks the parent Busy only for `S` |
| `HandleSubFlowStep.HasActiveCorrelationForSameState` | reads `Instance.Subflow` |

A SubProcess correlation is deliberately invisible to all four: the parent is not blocked on it, so it
must neither hold the parent Busy nor be mistaken for the state's own child.

**Enforced at definition time.** `WorkflowValidator.ValidateStateSubFlowType` rejects any state whose
`subFlow.type` is not `S`, so the shape fails validation at publish rather than at runtime. Before that
rule, such a definition was authorable and behaved inconsistently by caller mode — the parent
continuation it produces is admitted on the async path, where a job re-entry carries `IsPreReserved`,
and rejected on the sync path with `409 Instance:100031`, leaving the parent Busy and not Faulted with
no automatic recovery. The supported fix for an existing definition is to model the SubProcess as a
task.

`HandleSubFlowStep` still branches on `SubFlowType.SubProcess` (queuing `StartSubflowJob` with
`PostCommitContinuationBehavior.ContinueParent`), which has no other producer — so that cross-stage
continuation path is now unreachable from a valid definition. It is left in place deliberately;
deleting it is a separate change.

**A SubProcess is started by its own task**: `SubProcessTask` (`TaskType.SubProcess = 14`). That
executor starts the child and creates the correlation itself —
`SubProcessTaskExecutor.CreateCorrelationAsync` builds an `InstanceCorrelation` stamped
`SubFlowType.SubProcess` and calls `AddCorrelation` — inside a transition hop on the running hop's aggregate
(`HopDataView.RunningHopOf`), so the hop's flush writes it and a discarded hop leaves none; outside a hop (a
function or extension task list) on the tracked parent, saved at once. That is the only sanctioned path to a `P`
relationship.

### SubProcess pending correlation

The child is started — and may finish — before the parent's hop commits the correlation row. A terminal
receiver (`SubflowCompletionService`, `SubflowFaultService`, `SubflowCancellationService`) or the sub-state
receiver (`SubflowStateService`) that finds no correlation row used to drop the delivery, and the correlation then
stayed open for good. So, before the start, the executor records the pending relation
(`IPendingSubItemCorrelationStore`, record `PendingSubItemCorrelation`: parent id, child id, correlation id, type,
parent state, child domain/flow/version) in the system cache (`IDistributedCacheService`, Redis in a deployment)
for `Workflow:SubProcess:PendingCorrelationTtlSeconds` (default 210 s). Nothing removes it — its expiry does (one
`SET` per SubProcess start; a failed write is logged, 40143, and the start proceeds).

| Correlation row | Pending record | Receiver |
| --- | --- | --- |
| found | — | settles as before |
| missing | present | `SubItemCorrelationPendingException` → 503 `Instance:100057`; the inbox redelivers (log 40142) |
| missing | absent or expired | drops the delivery, as before |

**Coverage, precisely.** Redelivery is paced by the Aether inbox: after the n-th failed attempt the next comes
`RetryBaseDelay × 2^(n-1)` later, and the attempt that reaches `MaxRetryCount` dead-letters the message. With the worker
defaults (1 min, 5) the inbox attempts a delivery at t ≈ 0, 60, 180, 420 and 900 s after its first one (the fifth
failure dead-letters); the post-commit relay tries once at ≈ 0 and only logs a failure. The record's age at an
attempt is t + d, where d = time from the record write (just before the start) to the first delivery — the child's
own run plus outbox/broker latency. The default 210 s (user decision 2026-12-03) covers the attempts at ≈ 0, ≈ 60 and
≈ 180 s while 180 + d < 210: the guard covers a parent hop that commits within about three minutes of the child's
first terminal delivery. Still dropped: a delivery whose parent has not committed by the ≈ 180 s attempt (the next,
≈ 420 s, finds the record expired), and any delivery whose d exceeds about 30 s at the third attempt (a child that
ran long — by then its parent has normally committed). Covering the fourth attempt (≈ 420 s) would need about 450 s;
a TTL beyond ≈ 900 s turns a stray delivery into a dead letter instead of a drop. A parent that never commits (its hop was discarded) or a delivery for a
relation that never existed cannot loop: the record expires and the delivery is dropped. The `GET` runs only on a
delivery that found no row.

**What a dropped terminal leaves.** For a `P` relation the four receivers are the only writers that close a
correlation (`CompleteCorrelation`); nothing re-emits a `P` terminal event and no sweep closes an open one. A dropped
delivery therefore leaves the correlation open for good: the parent's state function keeps listing it among the
active correlations, `context.Related` reports `CorrelationCompleted = false`, and a parent that waits on its
SubProcess children never sees this one finish. The parent itself is not blocked (`P` never marks it Busy).

**Cross-domain.** The record is written and read on the PARENT's runtime: the executor runs in the parent's hop,
and every sub-item event names the parent's domain and instance, so the receiver is the parent domain's
Orchestration (relay or inbox). The child's runtime never touches it, and the key holds only the two instance ids.
Every replica of the parent's runtime must share the cache (Redis); with a per-process cache a replica that did
not start the child sees no record and drops the delivery, as before.

### SubProcess child that finishes inside its start

A same-process child (same domain, or a co-hosted one) usually reaches its terminal inside its own start: the
start runs the child's pipeline, and the child's post-commit relay calls the parent's terminal receiver inline,
while the parent's hop is still running and its correlation exists nowhere yet. Without help, the receiver finds no
row, the pending record answers 503 (log 40142), and the Inbox backup closes the correlation once the parent has
committed: an extra open row, an extra `UPDATE` and a redelivery cycle for every such child.

So the running hop records the children it is starting (`HopDataView.ExpectChild`, under `InstanceWriteGate`)
right before the local start, with the ids the executor already generated. A terminal receiver — completed,
faulted or canceled — first asks the parent's running hop (`RunningHopChildTerminal`, under the gate); when the
hop has a record for that child it stores the terminal there (outcome, child state, time; log 40146) and returns
without touching the database. `PostProcessAsync` then creates the correlation exactly as before (same
`CreatedAt`, joining the aggregate at the same moment, same resolved-version pin), applies the stored terminal —
`UpdateSubFlowState`, `CompleteCorrelation`, `MarkSettled`, what the receiver writes on a persisted row — and adds
it; the hop's flush writes the row closed (log 40144). No 40142 for that child.

| Case | Path |
| --- | --- |
| Child this hop is starting, same process, terminal while the start runs | stored on the record, correlation written closed by the hop's flush |
| Child finished after its start returned (the record is gone) | durable database path, as before |
| Correlation that exists in the database — a child started by an earlier hop, even while the parent runs another hop that loaded it | durable database path: probe, lock, load, `UPDATE`, Inbox redelivery |
| Delivery from outside the hop (the Inbox backup of the same terminal) | database path; once the hop committed, the probe finds it settled |
| Cross-domain child (remote start) | never recorded; database path with the pending record |
| Start returns a failure after the child finished | no correlation is created; the stored terminal is dropped with the record (log 40145) — the child keeps its own terminal state, the Inbox backup of its terminal finds no row and drops once the pending record expires, as before |
| Parent hop discarded | the record and the closed correlation go with the hop (no correlation, as for any discarded hop) |

The record lives on the hop's `HopDataView` scope: it answers only while the scope is open (`Enter` … dispose), only
for the hop's own instance, and only in the process that started the child. The Phase 4 pending record is still
written before every start and still answers the deliveries that reach the database path.

**No P branch on `sub:state-changed`.** A SubProcess child never publishes `sub:state-changed`:
`Instance.PublishPendingSubStateChange` and the upward effective-state propagation both require `IsSubFlow` (an
`S` child). `SubflowStateService` therefore needs no in-hop branch; only the three terminal receivers have one.

**Correlation version**: `SubFlowVersion` on the correlation holds the child's RESOLVED version, taken
from the `flowVersion` of the start response, not the authored reference (`1.0` or `latest`). An older
remote runtime, or a SubProcess started through the remote-invoker path, returns no version and keeps
the authored reference. The pin is best-effort: it lands right after the start returns (a sync child's
own resume inside the start still sees the authored value), and a failed pin only logs a warning.
The pin is one single-column `UPDATE` (`TryPinSubFlowVersionAsync`), because a sync child has already
closed this correlation in its own scope by then. The handler pins its tracked copy too, so a later
whole-graph save cannot put the authored value back; the repository then accepts that copy's two
pinned columns as persisted, so the unit of work's final save does not write them a second time. A child
that runs exactly the authored version (a full version reference such as `1.0.0`) has nothing to pin, and
no `UPDATE` is sent.

The council session `2026-09-22-sync-subprocess-continuation-admission` closed `VOID` on this rule:
the sync/async divergence was a **symptom of the invalid definition**, not a runtime defect to patch
in admission.

## Forwarding to an Active Child

When a parent receives a transition while it has an active `S` SubFlow correlation, the **transition
proxy** (`SubflowProxyService`, called from `InstanceCommandAppService.TransitionAsync` before the parent
pipeline) forwards a forwardable key straight to the child via
`IInstanceCommandGateway.ForwardTransitionAsync`, in the mode the parent resolved (`executionType`, else
the caller's `sync`). The parent takes no lock, flips no Busy and enqueues no job; it answers with its
own id and the child's status, and the leaf admits, validates (and swaps x-storage files) and runs the
transition itself. An async request pre-stamps the parent's `EffectiveStatus` `Busy` so polling never sees
a stale `Active`. Full contract, limits and the old-parent compatibility path:
[SubFlow Transition Proxy](subflow-transition-proxy.md).

`ForwardToActiveSubflowStep` (order 10) and `ForwardToSubflowJobHandler` remain for the rare request the
proxy declines but the pipeline still forwards (a snapshot/aggregate race) and for a parent job an older
runtime's accept enqueued. They create a child `TransitionInput` with `sync=true`. Cross-domain, an
older parent's chain-reserve claim still travels only in the internal request body
(`internal/subflow-forward`), never a public header; see
[the LEGACY reserve page](subflow-chain-reserve.md).

A nested chain forwards one level at a time: every level proxies (or, on the legacy path, re-runs its
own pipeline up to order 10) and awaits the level below. On the way back up, an **intermediate** level skips its post-commit
settlement (`TransitionRunner.IsSettleFreeForwardRelay`) when three things hold: its caller is an
identity-only relay (`WorkflowExecutionContext.IdentityOnlyResponse`, set from
`SuppressResponseEnrichment`), its only post-commit job was the forward, and the child's own
status (`ClientResponse.SubflowStatus`) is non-terminal. Its blocking correlation is then still
open, so the settle could flip nothing, emit no verdict and publish nothing; the level answers
`Busy` instead of paying a status lock, a reload and a commit. The client-facing root always
settles, and a terminal child always forces the fresh reload. The span awaiting the relay carries
`vnext.settle.skipped=true`. Measured on vnext-example `subflow-depth-lab`: a depth-5 transition
went from 4 settles, 5 lock pairs and 39 SELECTs to 1, 2 and 30.

The same short-circuit applies to an **intermediate level of a nested start chain**
(`TransitionRunner.IsSettleFreeStartSubflowHandoff`): an identity-only caller (the level above's
`SubflowStarter`, which reads only the child's resolved version) whose only post-commit jobs are
`StartSubflowJob`. The hop that entered the SubFlow state was marked terminal, so no status was
deferred (`ContinuationSet.ResolvedStatus` is null; every inline hop gets fresh directives), and the
settle could schedule no notification, flip nothing and publish nothing — whether the child is still
running or completed inline and resumed this parent in its own scope. `StartSubflowJobHandler`
no longer re-reads the parent after a sync child either: that `ClientResponse` had no reader past the
barrier. Measured on morph-idm `zeebe-approval` (test, 2026-11-03): nine `PostCommit.Settle` spans of
58 ms average and four discarded re-reads of ~100 ms in one depth-4 start request.

The **client-facing root** of such a handoff skips its settlement too
(`TransitionRunner.IsSettleFreeClientHandoff`) when its only post-commit jobs are `StartSubflowJob` /
`ForwardToSubflowJob` and no status was resolved — the same reason it could write nothing — and the
caller builds its response from its own re-read of the row (`WorkflowExecutionContext.ResponseRereadsInstance`:
a client `sync=true` start or transition without `SuppressResponseEnrichment`). The runner hands back a
placeholder `Busy` marked `InstanceOutputBase.StatusFromResponseRead`, and the sync enrichment — which
re-read a Busy parent anyway — takes the status from that read. The response's `status` therefore comes
from the same read as the rest of its body (before, it came from the settlement's earlier reload and
could say `B` beside a `currentState` the child had already moved on), and the request no longer takes
the status lock after its commit, so it cannot answer `409 InstanceLockConflict` for work that is
already committed. Jobs, runtime relays and async accepts keep the locked settle: they read the output's
status themselves. Measured on the core suite (council session 2026-11-29, item 4): 148 such settles,
every one `vnext.settle.cas=skipped`; skipping them removed the status lock pair, the settlement reload
and an empty commit from each such request, with identical suite results.

## Completion and Parent Resume

Child terminal events use two delivery paths:

- the event is stored in the transactional outbox;
- after commit, `PostCommitRelayDispatcher` immediately invokes the parent command locally or through
  Dapr, while the Inbox handler remains a durable backup — for a parent in the same domain only; a
  cross-domain relay that fails has no backup ([event-publish-modes](../runtime/event-publish-modes.md)).

`ISubItemTerminalGuard` deduplicates the two paths. For blocking `S`, completion prepares output
mapping before the terminal lock where possible, reloads the authoritative parent/correlation under
the required scope, applies the mapping, closes the correlation, persists, and resumes the parent.
If resume fails, the correlation is reopened in a new UoW so the terminal event can be retried.

Terminal relay DTOs preserve the terminal event's `Sync` flag. Runtime-generated child starts are
synchronous, so their normal terminal chain remains synchronous; externally supplied terminal
commands still keep their explicit contract value.

### Resume mechanics and runtime-internal child calls

- **SubFlow (S)**: completion → output mapping → `ResumePipelineAsync` (`ExecMode.Resume`, `ResumeFrom = ClearBusyOnResumeStep`, `IsSubFlowResume = true`). Parent resumes from step 79.
- **SubProcess (P)**: completion → correlation complete + persist → no parent resume (fire-and-forget).
- On resume failure, correlation reverted in a new UoW.
- Start: `CreateInstanceInput` with parent metadata in `ExtraProperties`, `StrictIdempotency: true`.
- `SubflowStarter`, `ForwardToSubflowJobHandler` and descended subflow retry force `sync=true`.
  `S` versus `P` controls parent terminal-resume behavior, not the child-call mode.
- Those runtime-internal child calls also set `SuppressResponseEnrichment` (SERVER-ONLY flag on
  `StartInstanceInput` / `TransitionInput`, same posture as `ChainReserved`; set locally by the
  starter/handler and cross-domain by the `sub/instances/start` and `internal/subflow-forward`
  endpoints themselves — it is not carried in a body). The child still awaits its pipeline but
  answers identity-only (`Id`, `Key`, `Status`): the starter reads `IsSuccess`, the relay reads
  `Status`, and the client's attributes/extensions come from the **parent's** own
  `EnrichOutputCoreAsync`. Do not read attributes off a sub-start or forward response.

**Completion window.** If subflow is in terminal status (`Completed`/`Faulted`/`Passive`) while parent correlation is still open, State function shows **parent** main-flow transitions instead of subflow terminal view.

A SubFlow state can shape its start request and file the child's result with declarative `input` / `output` blocks instead of a `mapping` script (`S` only, `output` on completion and fault): [Blocks outside task bindings](../runtime/declarative-task-mappings.md#blocks-outside-task-bindings).

## Carried Headers from the Child

The child's terminal event carries the headers of the request that settled it; the contract, deny
floor, caps and switches live in
[Event Publish Modes](../runtime/event-publish-modes.md#carried-headers-on-sub-item-terminal-events).

- **Output mapping.** On both the completion and the fault path the parent's output mapping reads them
  as `context.Headers` (when `ExposeToOutputMapping`, default on), re-filtered on the parent side. With
  nothing carried the dictionary is empty.
- **Resume.** Completion, fault and cancel resumes apply them (`ApplyToResume`, default on; a domain
  that wants the stricter behaviour sets it to `false`), so the resumed hop's conditions, tasks and the
  next subflow's input mapping see the finisher's request. `Actor` stays `System`.
- **Timer and cascade.** A timeout, timer, job-timeout recovery or downward cancel/fault cascade has no
  caller request, so its event carries `null` and the mapping sees an empty set. An upward parent fault
  (parent load or output-mapping failure) forwards the child's set to the grandparent after re-filtering
  it through the local policy (`Emit=false` yields `null`). Only sub-item instances capture headers.

## Retry

When retry descends from a faulted parent into its active child, `InstanceRetryAppService` builds
the child `RetryInstanceInput` with `Sync=true`. The same-domain/cross-domain routed retry gateway
then awaits the child's retry activation.

## Persistence and Fresh-Read Boundaries

Subflow post-commit work deliberately does not reuse the parent's pre-commit tracked aggregate.
The stage that created or forwarded the relationship has already committed and disposed its scope;
the handler reloads the narrow authoritative shape it needs.

A synchronous child can complete and resume the parent in another scope before the outer handler
returns. Where a response needs the settled parent status, the handler performs a slim no-tracking
read. Do not replace these reads with the old parent object: it may still say Busy.

## Failure and Idempotency

- Child start uses strict idempotency with a preassigned child instance id.
- Creating a child is all or nothing: its row, initial data version and creation-time
  `sub:state-changed` event commit together, only when every creation step succeeded — validation,
  file offload, the INSERT, the start mapping and the initial data append
  (`InstanceCommandAppService.PrepareInstanceAsync`). A child whose start mapping throws therefore
  leaves no row: the parent faults, and its retry finds no child and restarts the start with the same
  preassigned id. Before, the failed child stayed committed in its initial state without its data. The
  parent's fault faulted it too, so the retry found a faulted child, unfaulted the parent and handed the
  retry to that child, which could not succeed: the parent was left Active, with no incident, waiting on
  a dead child. A leftover no parent fault reached stayed Busy: a SubProcess child (a parent's fault
  cascades only to its SubFlow children) or a direct `sub/instances/start` call.
  The child's start transition runs after that commit, and its own failure keeps the committed child, as
  before: faulted when one of its steps fails, unstarted when it fails before its first step (context,
  admission, an async enqueue).
- Nothing orders the parent's `ChildSubflowFaultRequestedEvent` (Outbox → Inbox, not relayed) against
  a retry that re-creates the child under the same preassigned id: `ChildSubflowFaultService` skips
  only a missing or terminal child, so an event delivered after the re-creation faults the new child. A
  cascaded fault does not notify the parent, which is then left Busy on a faulted child with no incident.
  The window is the same for every child-start failure (input mapping, gateway, start mapping); known
  issue `late-child-fault-can-fault-recreated-child`.
- Durable correlations identify parent, child, relationship type and terminal outcome.
- Terminal settlement uses a durable settled marker/guard to absorb relay/Inbox duplicates. For a
  completion the marker (`InstanceCorrelation.SettledAt`) is written by the resume hop itself, in its
  own unit of work (`ClearBusyOnResumeStep`, handed `ExecutionInfo.SubFlowResumeTerminalOutcome` by
  `SubflowCompletionService`); the service opens a separate best-effort write only when the resume
  stopped before its first step (no matching automatic transition, parent completed meanwhile). A
  resume that fails later reverts the correlation, which clears the marker again.
- Resume failure reopens the correlation and republishes/rearms terminal delivery subject to its
  retry cap.
- A proxy pre-stamp of the parent `EffectiveStatus` is reverted (compare-and-set) if the forward fails.
  An older accept's chain reservation is still compensated if its forward cannot hand ownership to the child.
- Cross-domain calls must retain parent/root identity, correlation, lane and activation fields.

## Change Safety

- Keep start, legacy-path forward and descended retry calls synchronous unless this runtime contract is changed
  together with polling, ownership and terminal propagation tests.
- Do not move child work back under the parent transition transaction or status lock.
- Do not carry an EF-tracked parent across the post-commit boundary.
- Keep `S` resume behavior separate from `P` fire-and-forget completion behavior.
- Preserve terminal-event dual delivery and idempotent settlement.
- Treat the subflow completion window as a normal state: child may be terminal while parent
  correlation is still open.

## References

- `src/BBT.Workflow.Application/Execution/Transitions/Pipeline/Steps/HandleSubFlowStep.cs`
- `src/BBT.Workflow.Application/Execution/PostCommit/Handlers/StartSubflowJobHandler.cs`
- `src/BBT.Workflow.Application/SubFlow/Services/SubflowStarter.cs`
- `src/BBT.Workflow.Application/Execution/PostCommit/Handlers/ForwardToSubflowJobHandler.cs`
- `src/BBT.Workflow.Application/SubFlow/Services/SubflowCompletionService.cs`
- `src/BBT.Workflow.Application/Execution/PostCommit/Relay/PostCommitRelayDispatcher.cs`
- `src/BBT.Workflow.Application/SubFlow/Services/Relays/`
- `src/BBT.Workflow.Application/Instances/InstanceRetryAppService.cs`
- [Event Publish Modes](../runtime/event-publish-modes.md)
- `src/BBT.Workflow.Application/SubFlow/Headers/`
- [Inline Auto-Chain Context Reuse](inline-chain-context-reuse.md)

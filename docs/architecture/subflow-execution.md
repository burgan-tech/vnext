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
| SubProcess (`P`) | `SubProcessTask` (`TaskType.SubProcess = 14`), which creates the correlation itself | Parent continues; the relationship never marks the parent Busy. | Correlation is completed and persisted; the parent pipeline is not resumed. When the state the parent rests in lists the child flow in `wakeOnSubProcessEnd`, that state's automatic transitions are re-evaluated once ([SubProcess fan-in wake](#subprocess-fan-in-wake)). |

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
executor creates the correlation itself, **before** it starts the child (vnext#1259), as the SubFlow step
does for an `S` child: `ISubProcessCorrelationRecorder.RecordAsync` builds an `InstanceCorrelation`
stamped `SubFlowType.SubProcess`, calls `AddCorrelation` on the tracked parent and saves it at once (a
hop's writes are not transactional, so the row is visible to the child's end before the child exists).
That is the only sanctioned path to a `P` relationship. The order matters because a child can end before
the start call answers — inside a sync start that runs straight to a final state, or as an async child
faster than the answer — and its end must find the correlation on its first delivery: across domains the
relay is the only one. A start that fails, throws, is cancelled or times out **withdraws** the
correlation (`WithdrawAsync`: one `DELETE` guarded by `IsCompleted = false`, log 10291), so a failed start
leaves no record, as before; one an end already closed is kept, since the child ran (log 10292). A record
whose own save failed starts no child and is taken back from the shared context, so no later save of the
hop writes it. Record, pin and withdraw take the parent's `InstanceWriteGate`: fan-out items launching
children off one parent share one database context. A SubProcess task in a start transition's
`onExecute` (before the instance has a state) fails before it starts the child: the correlation needs
the state that started it.

**Correlation version**: `SubFlowVersion` on the correlation holds the child's RESOLVED version, taken
from the `flowVersion` of the start response, not the authored reference (`1.0` or `latest`). An older
remote runtime, or a SubProcess started through the remote-invoker path, returns no version and keeps
the authored reference. The pin is best-effort: it lands right after the start returns (a sync child's
own resume inside the start still sees the authored value), and a failed pin only logs a warning.
The pin is one single-column `UPDATE` (`TryPinSubFlowVersionAsync`), because a sync child has already
closed this correlation in its own scope by then; a SubProcess correlation is written with the authored
reference before the start and pinned the same way after it (no write when the two are equal). The handler pins its tracked copy too, so a later
whole-graph save cannot put the authored value back; the repository then accepts that copy's two
pinned columns as persisted, so the unit of work's final save does not write them a second time.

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
- **SubProcess (P)**: completion, fault or cancel → correlation complete + persist → no parent resume
  (fire-and-forget) — except the opt-in fan-in wake below.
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

## SubProcess fan-in wake

A fan-in — "go on when every child I started has ended" — is a waiting state whose automatic transition's `rule`
counts the parent's ended children. The state opts in by naming the SubProcess child flows it waits on (vnext#1259,
council `2026-11-30-subprocess-parent-reevaluation`):

```json
{ "key": "waiting", "stateType": 2, "wakeOnSubProcessEnd": ["doc-upload"],
  "transitions": [{ "key": "all-done", "target": "collected", "triggerType": 1, "rule": { "location": "./src/AllDone.csx" } }] }
```

```csharp
var expected = GetPropertyValue<int>(context.Instance?.Data, "expected", 0);
var children = await context.Related.SubCorrelationsAsync("doc-upload");   // rows only: no child read, no cap
return expected > 0 && children.Count >= expected && children.All(c => c.CorrelationCompleted);
```

Completed, faulted and cancelled children all close their correlation; a gate that wants "every child completed"
checks `TerminalOutcome`. Counting against an `expected` from the parent's own data keeps the gate shut when a spawn
failed (no correlation was ever written). Publish refuses a blank or repeated key and a state without an automatic
transition. Without `wakeOnSubProcessEnd` nothing changes: a `P` end only closes its correlation.

**How it runs** (`ISubProcessParentWakeService`):

1. **Doorbell.** A `P` end whose flow is named by a state of the live parent's flow closes the correlation but leaves
   `SettledAt` null — a wake is owed. Any other `P` end is settled at close, as before. The duplicate probe answers
   `WakeOwed` for a closed-but-unsettled `P` end, and a redelivery only runs the wake again — before the terminal lock,
   and also after a lock wait the holder ended (the other delivery of the same end closed it).
2. **Wake**, after the terminal lock, on every delivery — a sync relay included, as the `S` resume does. A child's
   sync caller therefore waits for the parent's evaluation and, when a transition fires, for its chain. Leaving the
   wake of a sync end to the Inbox backup was measured unsafe: a cross-domain end has no backup (the child domain's
   Inbox drops an event whose parent is hosted elsewhere, [event publish modes § Failure semantics](../runtime/event-publish-modes.md)),
   and a same-domain backup is lost while the Inbox worker is down. Per pass, from one snapshot of the parent:
   - parent Completed / Faulted / Passive → settle every owed end;
   - ends the current state does not wait on → settle them (a later hop's step 80 reads them, already closed — hop
     writes commit at once);
   - an open `S` correlation, or Busy **without** the parked marker → defer: a hop owns the parent;
   - Active, or Busy **with** the parked marker → evaluate: a resume from `ClearBusyOnResumeStep` with
     `IsSubProcessWake`, admitted `Unconditional` (owns nothing, writes no transition record, data or status, profile
     `SubProcessWake` re-arms no timer). A winner is handed off at the continuation boundary — a reserve from Active
     guarded by the state (`ReserveInStateAsync`), or the claim of the parked row (`TryClaimParkedAsync`) — and runs
     as an ordinary automatic hop, validated in full. Neither possible → the winner is dropped and the ends stay owed
     for the owner's rest re-check — or are settled, when the parent ended in the meantime. A winner whose hop cannot be
     built undoes the handoff: a reserve is released, a claimed row is parked again.
   A pass that evaluated settles the ends it covered; after a handoff it looks again for ends that closed while the
   winner's chain ran. After five passes with ends still owed the wake fails (log 10289), so the delivery is retried
   rather than acknowledged with no trigger left. The evaluation runs under an empty transition key and passes the
   state-machine policy through `ResumeModeSpecification`, like the `S` resume. A fan-in rule that throws counts as not
   satisfied, as on any automatic transition (log 10270 `Condition script failed`): the gate stays shut, the end is
   settled, the parent is neither faulted nor given an incident, and it can still be cancelled.
3. **Rest re-check.** When a run of the transition runner that owned the parent of a flow declaring
   `wakeOnSubProcessEnd` ends — on every exit: rest, post-commit settle or fault, or a failed stage that released or
   faulted the parent — the runner runs the wake once more for any end a wake deferred while that run owned the parent.
   Wherever the parent came to rest the wake covers the end: it evaluates a waiting state, settles an end the rest
   state does not wait on, and settles every end of an ended parent. Together with the write order (an owner marks its
   rest before it re-checks; an end closes before it tries to acquire) whichever acts second sees the other, so the
   last child's end is never lost.

**The parked marker** (`Instances.ParkedAt`) is what tells a parked Busy row (no owner) from one a running hop holds —
the job-row probe cannot see a sync owner. Who sets and clears it, and how a takeover meets a wake's claim:
[status locking](../runtime/status-locking.md).

**A child that ends inside its own start.** `SubProcessTask` writes the correlation before it starts the child (above),
so an end that arrives while the start call is still running — a child that ends inside a sync start, or an async one
faster than the call's answer — closes it on its first delivery, in one domain or across, and the wake handles it like
any other end (the parent is Busy under the spawning hop, so the end is deferred to that hop's rest re-check). A child
that faults there (its task fails) is faulted by the pipeline's own fault path, whose fault the runner relays when the
child's stage ends ([event publish modes § Relay semantics](../runtime/event-publish-modes.md#relay-semantics)) —
before vnext#1259 A-5 that fault travelled the outbox alone and never crossed a domain boundary. Before
2026-12-01 the task wrote the correlation after the start: such an end found nothing, and across domains, where the
relay is its only delivery, it was lost (measured: 3 open correlations per parent, gate shut, `updateData` no help).
An end that still finds no correlation on a live parent — a child started by a pod of an older release (which writes
after the start), or one whose start answer was lost and whose record was withdrawn — is retried for a parent whose
flow declares `wakeOnSubProcessEnd` (`SubProcessEndNotYetCorrelatedException` → Inbox redelivery, log 10287) instead
of acknowledged. The completion and cancel events carry no sub-item type, so the rule covers every end such a parent
receives. The Inbox retry budget bounds it (`AetherInboxOptions.MaxRetryCount`, 5 by default, with exponential
backoff); every other flow acknowledges it, as before. A parent definition that cannot be read counts as opted in,
both for the doorbell (the wake then decides once it can read it) and for this retry. Across domains that retry has
no second delivery to work with.

**Known windows.** A crash between an owner's rest and its re-check, with every delivery of the deferred end already
spent, leaves the gate shut until something else moves the parent (`updateData`, cancel) — a reconciler is a follow-up.
A cross-domain end has one delivery, the relay: a wake that fails there (or a relay that fails) leaves the end owed
until the parent's next rest re-check or another end's wake, as for any cross-domain terminal relay. A fault raised
outside the pipeline's fault path (a parent faulted by its own child's fault, a job-timeout recovery, a failed
post-commit mutation) still travels the outbox alone, so it does not cross a domain boundary (follow-up; the list
lives in [event publish modes § Relay semantics](../runtime/event-publish-modes.md#relay-semantics)).
A runner exit by exception (not a returned failure) skips the re-check; the caller's own retry re-runs the hop.
A start whose answer is lost (a timeout, a broken connection) while the child runs on withdraws the record — nothing
says the child exists — so that child's later end finds none: acknowledged, or retried and then dead-lettered for a
parent that waits (measured with a partner child whose start outlasts the orchestration's 60 s remote-invocation
timeout: the parent faults on the failed spawn, no open record is left, the child finishes later and changes nothing).
A SubProcess task's own `timeoutSeconds` bounds only the URL path; the Dapr path ignores it (measured; follow-up).
During a rolling upgrade an older pod settles `P` ends at close, writes a `P` correlation after the child's start
and parks without the marker; enable
`wakeOnSubProcessEnd` once every pod runs this release. An instance parked before the upgrade carries no marker until
its next rest. The component cache shape is `s4` from this release (`ComponentCacheShape`): an older pod re-writes a
cached definition without `wakeOnSubProcessEnd`, and without the separate shape a newer pod reading that entry would
silently stop waking the state (measured with a master pod on the same Redis).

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
- Keep `S` resume behavior separate from `P` fire-and-forget completion behavior. The `P` fan-in wake is NOT a
  resume: never route it through `IsSubFlowResume` / `OwnerReentry`, which take a Busy parent over without asking.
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

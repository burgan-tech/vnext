# Workflow Execution Pipeline

## Purpose

The transition pipeline is the deterministic state machine executor. It takes a
`WorkflowExecutionContext`, builds a `TransitionExecutionContext`, validates it, applies
an execution profile, and runs ordered steps until the transition chain is complete.

## Boundaries

The pipeline owns ordering, locking, flow control, auto-chain continuation, post-commit
jobs, and fault marking. Individual steps own one lifecycle concern. Steps should not
load unrelated state or make policy decisions that belong to profile resolution.

## Architecture Flow

| Order | Step | Responsibility |
| --- | --- | --- |
| 5 | Preflight | Cancel/exit detection and already-completed guard. |
| 10 | Forward to active subflow | Queue a post-commit forward to an active subflow when the transition reaches the pipeline. Normally the [transition proxy](subflow-transition-proxy.md) has already forwarded it before the pipeline; this step covers the proxy-declined race and legacy jobs. Does not forward `updateData` or a parent shared transition available in the current state. |
| 19 | Set Busy | Mark the instance Busy during transition execution. |
| 20 | Create transition | Create the transition record (staged on the hop's change set) and run the duplicate-key guard. |
| 21 | Parent update-data data-only | When a parent has an open SubFlow correlation, persist update data and skip state lifecycle/epilogue. |
| 25 | Resource lock | Acquire, release, or extend business resource locks. |
| 30 | OnExecute | Run transition tasks before leaving the state. |
| 38 | Apply timeout state | Apply timeout target into context before exit. |
| 39 | Cancel scheduled jobs | Cancel timer jobs for the leaving state. |
| 40 | OnExit | Run leaving-state tasks. |
| 50 | Change state | Change current/effective state on the tracked instance (written by the hop flush). |
| 60 | OnEntry | Run target-state tasks. |
| 70 | SubFlow | Add the correlation (written by the hop flush) and enqueue subflow start work. |
| 75 | Long-poll termination | Pause after state entry and arm an acknowledgment fallback job when configured. |
| 79 | Clear busy on resume | Clear parent Busy state on subflow resume path. |
| 80 | Auto | Evaluate automatic transitions and request the next transition. |
| 90 | Schedule | Enqueue scheduled transitions. Skipped when Auto already selected a next transition. |
| 100 | Finish | Complete or cancel terminal instances (in memory; written by the hop flush). |
| 110 | Finalize | Complete the transition record in memory and clear script cache. |
| 112 | Resolve available | Resolve deferred Active status. |

There is no step at order 9 (`HandleUpdateDataPreflightStep` was removed). Parent `updateData`
handling is: neither the proxy nor `ForwardToActiveSubflowStep` forwards it, and `HandleUpdateDataDataOnlyStep`
(21) skips to Finalize when the parent has an open SubFlow correlation.

`StepOutcome` controls execution:

- `Continue()` moves to the next step.
- `Stop()` exits the current pipeline run.
- `SkipTo(order)` replans from the requested order.
- `SkipToFinalize()` jumps to finalization.
- `With(Action<PipelineDirectives>)` mutates typed directives.

Profiles remove irrelevant steps:

| Profile | Trigger | Notes |
| --- | --- | --- |
| Manual | Manual | Full pipeline. |
| AutoChain | Automatic | Skips preflight, active-subflow forwarding, Busy marking and timeout application. ResourceLock still runs. |
| Scheduled | Scheduled | Skips preflight and active-subflow forwarding. |
| Event | Event | Skips preflight and active-subflow forwarding. |
| ErrorBoundary | Error boundary | Skips preflight, active-subflow forwarding and ResourceLock; `AllowAutoChain=true` (Auto is not excluded). |

### Error-boundary profile: what it does not exclude

The error-boundary profile skips Preflight, ForwardToActiveSubflow and ResourceLock. It does **not**
disable subflow handling and does not remove the Auto step: the plan is built from
`ExcludedStepOrders` alone (`TransitionExecutor.BuildExecutionPlan`), and `LifecycleOrder.SubFlow`
(70) is in no exclusion set. A profile-level "allow subflow" flag used to exist and was never read;
it was deleted rather than given teeth, because enforcing it would have been an unrequested
behaviour change.

Resolution: `IPipelineProfileResolver.Resolve(workflowContext, transitionContext)` — if
`IsErrorBoundaryTransition` → ErrorBoundary; else by the **workflow context's** `TriggerType` (not
the transition definition's — the two can disagree and the inbound trigger is authoritative).

A sixth profile is **composed on top of** the trigger's profile rather than selected instead of it.
For an `updateData` transition, `PipelineExecutionProfile.ForSelfTarget` layers the state-lifecycle
exclusions onto the base profile (`Manual+Self`, `AutoChain+Self`, …):

| Excluded for updateData | Why |
| --- | --- |
| CancelScheduledJobs (39) | The state is not left; tearing its timers down would lose them. |
| OnExit (40) | No state is left. |
| OnEntry (60) | No state is entered; the hooks already ran when the instance first arrived. |
| Schedule (90) | Re-arming the state's timers would silently restart every timeout. |

`ChangeState (50)` deliberately still runs — it is the only step that sets `context.Target`, which
`RunAutomaticTransitionsStep (80)` needs in order to evaluate the state's auto transitions against
the freshly written data. `OnExecute (30)` also still runs: that is the transition's own work, not
the state's lifecycle. `ChangeStateStep` suppresses its state-change metric, log and span event on
this path, since reporting a change from a state to itself is a false signal there.

This is what makes `updateData` behave as intended: write the data, evaluate the auto transitions,
and chain on if one is satisfied — without re-running the current state's entry hooks.

**`updateData` is the only transition that gets it.** The variant's name says "self" because
`updateData`'s target *is* `$self`, but the selection is a policy in `PipelineProfileResolver`
(`TransitionExecutionContextExtensions.SkipsStateLifecycle`), not a property of the target. Any
other transition declaring `target: $self` — a **shared transition** being the real case — keeps the
trigger's base profile and runs the state's **full** lifecycle: OnExit and OnEntry fire, and the
state's scheduled transitions are cancelled and re-armed. Declaring `$self` says "do not move the
instance"; it does not say "skip the state's hooks". Note the consequence for timers: a frequently
invoked `$self` shared transition on a state with a short timeout pushes that timeout out on every
call.

**Only the authored `$self` keyword qualifies** for the target check itself. A literal target that
happens to equal the current
state does not, because that comparison is a coincidence produced by three unrelated mechanisms and
means "no state change" in only one of them (two, historically):

- **Start** — `InstanceCommandAppService` pre-positions a new instance into the initial state at
  creation, before dispatching the start transition. The state still needs entering.
- **Retry after a partial commit** (before the single-commit hop) — a failing hop used to be flushed before the
  fault, so a transition faulting in OnEntry left the instance committed in the target state and the retry had
  to redo exactly that step. A failed hop is now discarded (see [Hop flush](#hop-flush)): the retry starts from
  the source state. Instances faulted by an older runtime can still rest in the target state.
- **A genuine self-loop** (`from: A, target: A`) — the one case where it does mean unchanged. Authors
  wanting the no-state-change semantics use `$self`; naming a state reads as "enter that state".

### Self-target composition: invariants

- **`SkipsStateLifecycle() = IsSelfTargetTransition() && IsUpdateDataTransition()`.** Two separate
  claims, deliberately: the first is a fact about the target, the second is the policy. Only
  `updateData` skips the lifecycle.
- **The `+Self` profile name is about the target, not the policy.** Reading `Manual+Self` as "every
  `$self` transition gets this" is the wrong conclusion and has cost real work twice — the selection
  lives in `PipelineProfileResolver`. `ForSelfTarget` is the mechanism; the resolver owns who gets it.
- **Only `$self` counts — never a literal target that happens to equal the current state.** Reading
  it as self killed the initial state's OnEntry entirely and turned retry into a no-op (start
  pre-positions via `InstanceCommandAppService`, `instance.ChangeState(initialState)`). Guarding the
  incidental cases one at a time was tried and is unsound — do not reintroduce the comparison.
- `ChangeStateStep` suppresses its state-change metric/log/span event on this path **only** (it is
  scoped to `SkipsStateLifecycle`, so a `$self` shared transition — which really does re-enter the
  state — still reports its state change). `Instance.ChangeState` separately suppresses
  `sub:state-changed` whenever previous == new, keyed on the states themselves rather than on
  the transition — and it only ARMS that notification; see the coalescing rule below.
- A parent with an open SubFlow correlation short-circuits earlier, at
  `HandleUpdateDataDataOnlyStep (21)` — data only, nothing else.

### Automatic transition order

`RunAutomaticTransitionsStep (80)` evaluates the current state's automatic transitions in the order
`State.AutoTransitions` returns them, and the **first transition whose rule is satisfied wins**; the
rest are not evaluated.

- Transitions that are not the `DefaultAutoTransition` come first, sorted by `Transition.EffectivePriority`
  ascending. `EffectivePriority` is `Priority ?? 100`, so a transition without `priority` sorts as 100.
- The sort is stable: transitions with the same effective priority keep their declaration order. A state
  without any `priority` is therefore evaluated in declaration order with the default auto transition last.
  Earlier runtimes additionally placed a transition with no `triggerKind` ahead of one with an explicit
  `triggerKind: 0`, regardless of array position; that quirk is gone.
- The `DefaultAutoTransition` is the automatic transition with `triggerKind: 10`. It is always last and is
  taken only when no other rule was satisfied.
- `priority` is an integer of at least 1 and is valid only on an automatic transition that is not the
  `DefaultAutoTransition`. `WorkflowValidator` rejects a value below 1, and a `priority` on a manual,
  shared or start transition or on the default one, with a publish error. It warns when automatic
  transitions of a state share an effective priority, but only if at least one of them has an explicit
  `priority`.

Evaluation is sequential, so put cheap and likely-to-match rules at a low priority number: a rule
that is expensive to evaluate is only paid for when everything before it was not satisfied.

If a rule's script throws, the step fails and the lower-priority rules are **not** evaluated; a
throwing rule is not skipped. The failure follows the error boundary like any other step failure.

### Epilogue order: Auto before Schedule

**The epilogue order is Auto → Schedule.** When Auto selected a winner (`Directives.NextTransition`
is set), `ScheduleTransitionsStep` arms no timer — the old churn of "arm, then delete with
CancelScheduledJobs on the chain's next hop" was removed on purpose. If the hop chained with the
winner faults, the timers were never armed either (they would have been useless on a faulted
instance anyway).

## Contracts

| Input | Output | Invariants |
| --- | --- | --- |
| `WorkflowExecutionContext` | `TransitionExecutionContext` | Initial/fresh entry loads workflow and active instance, unless it is handed one: the instance its start just created (`CreatedInstance`) or the one a transition request's intake read (`IntakeInstance`, `LoadForIntakeAsync`), attached Unchanged ([inline-chain-context-reuse](inline-chain-context-reuse.md)); an uninterrupted inline hop reuses the previous workflow/instance. |
| Ordered `ITransitionStep` list | Mutated instance and directives | Steps execute by `LifecycleOrder`. |
| `PipelineDirectives` | Post-commit jobs, deferred events, next transition | Directives are consumed explicitly to avoid repeated work. |
| `WorkflowExecutionContext.InitialDataPersisted` (start only) | Step 20 appends no data | The instance's creation already stored the start payload as its initial version and the start transition maps nothing, so the hop's own append could only dedup to no row. A mapped start, a `history: none` flow, a payload-less start and an async start's job re-entry keep the append. Transport-only, never copied onto a continuation hop. |

The distributed status lock is held only around admission's status check-and-set. The pipeline body
and automatic chain run without a distributed lock lease. The Busy status is the ownership marker;
special admission kinds define how cancel, exit, timeout, updateData and owner re-entry behave.

## Automatic Continuations and Transaction Boundaries

Automatic continuations always run inline and are awaited. `InlineContinuationStrategy` creates an
identity/execution `WorkflowExecutionContext` for the next transition, and `TransitionPipeline`
creates a fresh `TransitionExecutionContext` for that hop. No Dapr Scheduler job is created for an
automatic continuation. For an async client request, only the initial accepted transition uses a
`flow.transition` job; that job awaits the whole uninterrupted auto-chain.

Inside one uninterrupted pipeline/UoW, later hops use the previous hop's tracked `Instance` and
resolved `Workflow` through `TransitionContextFactory.CreateFromPreloaded`. Each hop is flushed before the
next one starts (see [Hop flush](#hop-flush)); the flush does not end the reuse, because it runs on the
same DbContext and leaves the aggregate tracked with its committed values as the new baseline. State/transition
resolution, policy validation, profile resolution and step execution still happen for every hop.
Temporary context state (`Directives`, `Items`, `Cache`) is rebuilt per hop.

A post-commit job is a hard reuse boundary. The runner commits and disposes the current scope,
executes the post-commit work, and starts any parent continuation as a new stage with a fresh
authoritative instance load. Subflow start and forward therefore never receive the old tracked
parent aggregate. See [Inline Auto-Chain Context Reuse](inline-chain-context-reuse.md) and
[Subflow Execution](subflow-execution.md).

## Hop flush

A hop has one writer. Lifecycle steps mutate the change-tracked instance and the transition record; task
outputs, the hop's request body and an agent's summary merge into the hop's **in-memory data**
(`Instance.DataBuffer`, shared by every snapshot of the instance — the script context and parallel task
branches), so later tasks, scripts and rules of the same hop read the merged content; every task's journal
row (`InstanceTasks`, with its `Request`/`Response`) is **staged** on `Instance.TaskJournal`. A parallel task
branch never touches the DbContext for any of this. `IHopCommitter` (`HopCommitter`) writes the hop in
**one** database transaction when the hop ends. No transaction is open while the hop runs its tasks: the
physical transaction is the flush itself. The Busy flag taken at admission, not a database lock, keeps a
second writer out of the hop.

`TransitionPipeline.RunChainAsync` flushes at exactly one point per hop:

| Hop ends with | Flush |
| --- | --- |
| an automatic continuation | `CommitAsync(continuesInline: true)`, before the next hop's context is built on the same instance |
| a post-commit handoff (SubFlow start, forward) | `CommitAsync`, before the runner hands the work off |
| a rest point | `CommitAtRestAsync`: the guarded Busy→Active release (`TransitionSettlement.SettleStatusAsync`, `UPDATE … WHERE "Status" = 'B'`) runs inside the flush transaction. The pipeline decides it before the flush (`TransitionSettlement.PlanBusyRelease`, the settlement's own guard); when the hop writes data, the CAS is the first statement of the data write's lock batch (`Db.LockAndReadHead`) and the settlement reads its outcome (`BusyRelease.Released`) instead of sending it, otherwise it runs first, on its own. The state notification job is armed after the commit |
| a failure that faults | none — the hop is **discarded** (`DiscardAsync`); the fault writes in its own transaction (`CommitFaultAsync`, see below) |
| a rejection (`onConflict: reject`) | none — the change set is discarded |

What one flush sends, in this order inside one transaction:

1. at a rest point, the guarded Busy release;
2. the hop's data as **one** `InstancesData` version: the instance row is locked `FOR UPDATE`, the head is
   read under that lock, the accumulated delta of the hop is merged onto it (encryption, hashing, master-schema
   validation as for any append) and the row is inserted. Its version is **one** bump of the head by the
   strongest strategy the hop's appends carried (Major over Minor over Patch; three patch tasks → head +
   one patch) — decision D2, no version gaps. A head that moved since the hop loaded its data — a concurrent `updateData`, a sub-item write — is
   **detected and kept**: the hop's delta lands on top of it (`InstanceDataBufferDrift` logged), it is never
   overwritten. A merge that changes nothing writes no row;
3. the journal rows: a new one joins the `SaveChanges`, a row a retried hop reused is updated set-based;
4. one `SaveChanges`: the instance `UPDATE` (changed columns only — the long-poll acknowledge marker step 75 arms
   included — `ModifiedAt` stamped by the flush), the transition record `INSERT` — once, already completed by
   `FinalizeTransitionStep`, before the journal rows that reference it — and any other row the hop tracked: a
   SubFlow or SubProcess correlation, incidents, and the `InstanceJobs` row of each job the hop armed (step 75's
   long-poll fallback, step 90's timers).

**Jobs are armed after the commit.** A step that arms a job stages its tracking row on the hop's change set (the job
id is chosen there) and defers the scheduler enqueue with `PipelineDirectives.DeferJobArmUntilFlushed`;
`TransitionPipeline.CommitHopAsync` runs the deferred enqueues only once the flush committed, and Aether calls the
scheduler after the unit of work completes, as for every enqueue. A discarded hop drops them, so it leaves neither
a job row nor a scheduler entry. An enqueue that fails after the commit is logged (`FlushedJobArmFailed`, 10288)
and leaves the row without a scheduler entry; the hop stays written. The enqueue with the stage's unit of work
ambient only ADDS the scheduler's own row (`sys_queues.BackgroundJobs`, `MessagingDbContext`); it is saved by the
stage commit (`TransitionRunner`, `uow.CommitAsync`) and the scheduler is armed after it. So a process that dies
between the hop's flush and the stage commit leaves an active `InstanceJobs` row with no scheduler row: the timer
never fires and a long-poll pause has no fallback. That window ends at the stage commit exactly as before Phase 4
(then the `InstanceJobs` row was even durable earlier, at step 90); nothing re-arms such a row today — the arming
poller only arms existing `BackgroundJobs` rows, the stranded-Busy recovery runs only from a firing transition job.
It closes with the outbox-atomicity work (decision 2026-12-03, option A: an Aether transactional section, so the
scheduler row and the outbox rows commit in the hop's flush transaction); by the same decision no recovery sweep is
added in the meantime. A reader of the hop's own unit of work that
must count the hop's jobs before the flush — the terminal-cleanup probe of a Finish state that armed a timer —
counts the staged rows too (`IInstanceJobRepository.AnyActiveExceptAsync`).

**A SubProcess correlation joins the hop.** A SubProcess task started inside a hop adds its correlation to the
running hop's aggregate (`HopDataView.RunningHopOf`, under `InstanceWriteGate` for parallel fan-out items); the
flush writes it. Outside a hop (a function or extension task list) it is saved at once. The child is started — and
may finish — before that commit; the pending-relation record that keeps its early terminal from being dropped is
described in [SubFlow execution § SubProcess pending correlation](subflow-execution.md#subprocess-pending-correlation).

A column another unit of work wrote set-based during the hop (a sub-state or effective-status projection) is
not overwritten unless this hop changed it too. A lost release CAS writes no status: the run's pending status
change is dropped, so the winner's status stands. What the flush wrote is taken into the aggregate (latest
data row, rebased buffer, cleared journal) only after the commit; a flush that fails writes nothing and is a hop
failure like any other.

Visibility: a task's data output and journal row are visible to other requests (pollers, `GetInstance`,
`functions/tasks`, related-instance reads) only when the hop commits. The intermediate data states of a hop
are not separate versions any more; each task's own output stays on its journal row (`InstanceTasks.Response`).
Inside the hop, a reader that reaches the instance by id instead of through the hop's aggregate — a script's
`GetFileAsync` on its own instance (`InstanceFileAppService`) — sees the hop's pending data through `HopDataView`
(ambient for the hop and its task branches). `GetInstance` / `GetInstanceData` tasks aimed at the hop's own
instance read the database and therefore see the data as it was before the hop; read it from the script
context instead.

A `history: none` stage (vnext#1006) keeps its buffer across its inline hops (`continuesInline: true`, each
completed hop checkpoints it) and writes its data once — at Finish, SubFlow handoff, rest or fault (the fault
writes the data of the stage's completed hops, never the failed hop's appends); it keeps no record and no journal.

**Not hops — the short funnel.** `updateData` (its body and its own tasks' output), SubFlow output mapping,
publish and instance creation write their data at once through `IInstanceDataWriteService.AppendAsync`. Their
task journal rows still ride the hop's flush. Instance creation uses `AppendCreatedAsync`: the row was inserted by
the creation transaction and is not committed, so no other writer can see it and it has no head — the append skips
the row-lock prologue (`Db.LockAndReadHead`) and sends the transaction's timeouts with the INSERT, one round trip
instead of two. Outside its own creation transaction (or with a head already held) it takes the locked path.

### Failure: discard, then fault

A hop that fails — a step or task failure, an abort, a flush that throws — is **discarded**: nothing of its own
work is written. `IHopCommitter.DiscardAsync` clears the flow unit of work's change tracker (that unit of work
commits after the fault and serves this chain alone; every hop before the failed one is already flushed), rolls
the data buffer back to the last completed hop, empties the journal, the aggregate's pending incidents and
domain events; the pipeline drops the hop's deferred events, post-commit jobs, deferred job enqueues and next
transition. The job rows, the long-poll marker and the SubProcess correlation the hop staged go with the change
tracker. The instance stays at its last committed state and data.

The fault then writes, in ONE transaction of its own (`IHopCommitter.CommitFaultAsync`, `PersistFaultAsync`):

1. a `history: none` stage's data of its completed hops (under the row lock, before the reload);
2. the reload — last committed state and data — with **one** incident: the incident the failed hop recorded (a
   boundary's verdict, an unhandled task failure) moved onto it, else one pipeline incident when none is active;
   then `Instance.Fault`;
3. the failed hop's transition record, unfinished (`FinishedAt` null — the record `retry` re-runs), when it was
   not in the database yet; a caller-requested hop failing inside `CreateTransitionRecordStep` stages its record
   for exactly this;
4. the journal rows of the tasks the hop ran, the failing one included — diagnostic evidence of which calls were
   made;
5. the faulted instance and its incident.

The run's `TransitionExecutionContext.Instance` becomes that faulted reload, so the sync response shows what the
database holds. A task step therefore never saves: it records an incident on the aggregate, and either the hop's
flush (a continue-style or rerouting boundary outcome) or the fault write persists it.

**Retry re-runs the whole hop** (decision D3). `POST …/retry` reuses the faulted hop's record and runs every task
of the hop again from the last committed state — nothing is skipped and nothing is probed per task. A record's
journal is the rows of its latest attempt: the retried hop's write (its flush, or its own fault) deletes the rows
the earlier attempt left on the record (`InstanceTaskJournal.ReplaceRowsOf`, `DeleteByTransitionIdAsync`, in the
same transaction) before inserting its own. Task idempotency belongs to the services the tasks call. A task-level
error-boundary `Retry` is unrelated: it re-invokes one task inside the running hop.

#### What a fault leaves — observable consequences

Accepted as the model's behaviour (decision 2026-12-03). Each item: what changed, before → after.

1. **The instance rests at the SOURCE state, with the pre-hop data.** Before: a failure in OnEntry left the instance
   Faulted in the hop's TARGET state, and the data of the hop's tasks that had succeeded stayed on it. After: the
   instance is Faulted in the state the failed hop started from, with the data it had before the hop. The
   incident's `state` still names the state where the failure happened (the target, for an OnEntry failure), and
   each task's own output stays on its task row (`functions/tasks`, `InstanceTasks.Response`).
2. **Only abort and unhandled failures discard the hop.** A failure an error boundary handles — `ignore`, `log`, a
   task-level `retry` that succeeds, a boundary `transition` (reroute) — does not: the hop completes and its flush
   writes its data, its state and any incident it recorded. Before → after: unchanged for handled failures;
   an `abort` (including the one a boundary falls back to when retries run out) and an unhandled failure used to
   commit the succeeded tasks' data and, in OnEntry, the target state; now they commit neither.
3. **A `history: none` flow that faults in its start hop keeps no start-body data.** Before: the failed hop's flush
   wrote the stage's buffered data, the start body included. After: the start body is that hop's own append and is
   discarded; a `none` instance writes no initial row at creation, so the Faulted instance has no data. A fault in a
   later inline hop keeps the data of the stage's completed hops.
4. **Reads of a faulted instance are authorized under the source state's rules.** `queryRoles`
   (`authorize?queryRoles=true`) and every other state-scoped rule read the instance's current state. Before: an
   instance that faulted entering a `queryRoles`-protected state was read under that state's grants. After: it
   rests in the source state and is read under the source state's grants — which may be open.
5. **A flow that needs a failed task's result on the instance must handle the failure.** Before: a task output a
   failing task wrote (for example a 404 answer recorded by its output mapping) reached the instance data together
   with the fault. After: it does not; declare the outcome as handled — an error boundary rule (`ignore`, `log`,
   a reroute `transition`) or the task's accepted status codes — so the hop completes and writes it, or read the
   output from `functions/tasks`.

What a failed hop can still have **done** — it happens mid-hop and a discard cannot undo it:

- `CancelScheduledJobsStep` (39) deletes the source state's timer entries in the scheduler and marks their
  `InstanceJobs` rows processed, set-based, in a unit of work of its own (a hop failing after it rests in its
  source state with those timers gone). It stays there on purpose: the scheduler deletions are external and
  irreversible, so the processed marker must be written with them — moved into the flush alone it would leave
  active rows whose scheduler entries are gone; moving the whole cancel after the commit would let a timer of the
  state being left fire in between;
- anything a called service did, including a SubProcess child the hop started (it keeps running; its terminal
  delivery is dropped once the pending-relation record has expired).

The outbox rows are **not** part of the flush: they live in `MessagingDbContext` (`sys_queues`), a
different DbContext, and are still staged by `TransitionRunner` after the chain, in a commit of their own.
State and its outbox events are therefore not yet atomic.

### Parked gate recheck

A state with automatic transitions none of which is satisfied **parks** the instance Busy (a fan-in gate). Two
writers race on such a gate: the chain that parks it evaluates the rule on the data it holds, and an `updateData`
that brings the awaited data evaluates the automatic transitions of the state it **loaded**. Since the hop writes
its state and data only at its flush, an `updateData` can load the instance before the chain's flush and write its
data after the chain's rule ran — then the chain parks on a rule that never saw the data, the `updateData`
evaluates a state the instance already left (its claim on that state fails), and nobody re-evaluates the gate:
Busy with no owner (ContractSigning, 2026-12-03).

Both writes take the `Instances` row lock, so whichever commits second sees the other; that one asks for a
recheck (`ParkedGateRecheck` on the context, run by `TransitionRunner` after the stage commits, in a fresh scope —
`IParkedGateRecheck`):

| Side | Asks when | Recheck cost on its common path |
|---|---|---|
| The owner that parks | it rests Busy in a gate state (automatic transitions, not AiAgent) | ONE read: the latest data ETag, compared with what its gate saw; a flush that merged onto a moved head skips the comparison |
| A non-owning `updateData` | its data write found the instance (read in the row-lock statement, no extra command) in another state than the one it evaluated | none (the race path itself) |

On a moved head or a moved state the recheck confirms the instance is still Busy in that gate with no open SubFlow
(and, for the `updateData` side, no live owner — the same probe as the updateData continuation), loads it through
the context factory, evaluates the gate's automatic transitions in order, claims the gate
(`TryClaimContinuationAsync`, the same claim the updateData continuation uses) and takes it over. The winner runs
as the runner's next stage, pre-reserved and holding the claim, which its chain releases when it ends. The claim is
what stops the two sides (and an updateData continuation) from all running the winner; a recheck asks only when the
data or the state actually moved, and evaluates on the committed data, so it cannot ask again for the same write.
A failed rule or context load logs `ParkedGateRecheckFailed` (10287) and leaves the instance parked as before.

## Failure Modes

- Validation failure prevents the pipeline from starting.
- Step exceptions are converted to pipeline failures.
- Unhandled pipeline errors mark the instance Faulted and add an incident when needed.
- Post-commit failure can fault the instance if it returns a fault request.
- Chain depth is capped to prevent infinite automatic transition loops.
- A process crash during an inline auto-chain keeps every hop that already flushed: the hop's unit of
  work is not transactional, each hop is its own commit. The hop in progress has written nothing of
  its own, except the mid-hop effects listed under [Hop flush](#hop-flush). A failure is the same as a crash
  for the failed hop (discard), plus the fault write. The initial Dapr job is
  retried for async entry; there is no per-automatic-hop Scheduler checkpoint.
- A hop whose flush fails is a hop failure: the instance is faulted against its last committed state,
  never left Busy with nothing written.
- Stranded Busy (`JobTimeoutRecoveryService`, a transition job that timed out or was cancelled): the recovery
  faults the reloaded row — the last committed state; the stranded hop committed nothing, so there is no open
  record of it and `retry` answers `Instance:100028`; the reserved `cancel` closes it.

## Observability

The pipeline begins a logging scope with domain, flow, flow version, instance id,
instance key, state from/to, transition key, trigger type, chain depth, and profile.
The current trace is enriched with `vnext.chain.depth`, `vnext.pipeline.profile`, and
`vnext.chain.id`.

## Change Safety

- Add new steps with explicit `LifecycleOrder` gaps when possible.
- If a step can alter control flow, use `PipelineDirectives` rather than hidden state.
- Keep profile exclusions synchronized with tests in `PipelineExecutionProfileTests`.
- Use `CreateFromPreloaded` only inside the uninterrupted pipeline/UoW; fresh stages use
  `CreateAsync` and an authoritative load.
- Do not carry an EF-tracked instance across a post-commit, retry or subflow callback boundary.

### PostgreSQL-to-Dapr Lock Cutover

Deployments upgrading from the former PostgreSQL-backed general `IDistributedLockService`
binding to the Dapr-backed binding must not use a rolling update. Old and new orchestration
replicas would coordinate through different stores, so the same logical lock could be acquired
in both. Use a quiesced/Recreate cutover, or blue-green only when the old replicas are fully
quiesced and stopped before the new replicas can execute workflow or background operations.

## References

- `src/BBT.Workflow.Application/Execution/Transitions/Pipeline/TransitionPipeline.cs`
- `src/BBT.Workflow.Domain/Execution/Transitions/Pipeline/LifecycleOrder.cs`
- `src/BBT.Workflow.Domain/Execution/Transitions/Pipeline/StepOutcome.cs`
- `src/BBT.Workflow.Domain/Execution/Transitions/Pipeline/PipelineExecutionProfile.cs`
- `src/BBT.Workflow.Application/Execution/Transitions/Pipeline/PipelineProfileResolver.cs`
- `src/BBT.Workflow.Application/Execution/Transitions/Pipeline/Steps/`
- [Async Transition Execution Modes](async-transition-execution-modes.md) — initial async job routing and the always-inline auto-chain.
- [Inline Auto-Chain Context Reuse](inline-chain-context-reuse.md) — carried values, isolation and reload boundaries.
- [Subflow Execution](subflow-execution.md) — synchronous child calls and post-commit ownership handoff.

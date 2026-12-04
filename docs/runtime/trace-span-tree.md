# End-to-End Trace/Span Tree

## Why this exists

Before 2026-08-25, several time-consuming mechanisms in the transition lifecycle were either
invisible in the trace (script engine work, lock acquire/release, context load, validation,
instance-data persistence) or only visible in **Verbose** mode because their spans were gated
behind `AetherTracingRuntime.IsVerbose` and named with the legacy `[Order] Name` convention —
which Aether's `BusinessSpanFilterProcessor` strips at export in Business mode
(`DisplayName.StartsWith("[")`). A support engineer looking at a slow transition in the default
(Business) detail level saw a shallow, incomplete tree.

This page is the reference for the resulting span tree: every span this plan introduced or
ungated, its `ActivitySource`, its tags, and the registration rule that keeps a new source from
silently going dark in one host.

## Target span tree

```
POST .../instances/start  |  PATCH .../transitions/{key}     the HTTP server span: APM transaction of the
                                                              accept AND the lane anchor of everything below
├─ Instance.Create                        start only — aggregate + start-transition validation + INSERT
│  └─ Instance.AppendData                   + initial data version + RequiresNew commit
├─ Instance.Timeout.Schedule              start only, when the workflow declares a timeout
├─ Transition.Intake                      every transition request — the instance read (LoadForIntakeAsync:
│                                           instance⋈latest data + active SubFlow, 1 Db.SELECT; +1 for another open
│                                           child) + definition resolve + Busy fast-fail (vnext.instance.busy)
├─ Lock.Acquire/vnext:{domain}:{flow}:{id}   async accept — admission lock
├─ Transition.Enqueue                     async accept — job row + gateway path + RequiresNew commit
├─ BackgroundJob.Arm/{type}/{key}         async accept — the Dapr scheduler arm round-trip
├─ TransitionJob.Execute/{key}   (hop 1)  flat-lane siblings under the anchor; each expands as below
├─ TransitionJob.Execute/{key}   (hop 2)
└─ Instance.Activation/{key}              SYNTHETIC — start backdated to the request's arrival, end =
                                            the rest point; emitted by the settling hop after ITS commit,
                                            which it links. One per activation episode.

TransitionJob.Execute/start-login          the transaction (async path)
   └─ or the HTTP server span (sync path — its route already carries the key)
├─ Lock.Acquire/vnext:{domain}:{flow}:{id}   admission / pipeline status lock
├─ Transition.LoadContext                TransitionContextFactory
│  ├─ Cache.Get/{cacheKey}               CacheSet (cache.source = l1|l2|backend)
│  │  └─ Cache.Write/{cacheKey}         write-back, ONLY on a backend miss
│  └─ Instance.Load                      GetActiveAsync — absent when the intake's read or the created
│                                          instance is attached (vnext.context.source = intake | created)
│     ├─ Instance.Query.Prepare          query/include construction
│     └─ Instance.Query.Execute          compile → command(s) → materialize
│     └─ Db.SELECT × 1–2 | × 3           latest-only: instance⋈latest data (+ open correlations if any); else split ×3
├─ Transition.Validate                   schema + policy
├─ Admission.Reserve | Admission.TakeOver   Busy CAS (sync path), vnext.admission.outcome
├─ Step.SetBusy … Step.FinalizeTransition   steps that DID something
│  ├─ Step.ResourceLock
│  │  └─ Script.Execute                  lock script
│  ├─ Step.RunOnExecuteTasks             group span
│  │  └─ Task.Execute.{taskKey}          BBT.Workflow.Tasks (TaskExecutionEngine)
│  │     ├─ Task.PrepareInput
│  │     │  ├─ Script.Compile/{identity}  cache-hit tag, identity in the name
│  │     │  └─ Script.Execute            input mapping
│  │     ├─ Task.Invoke
│  │     └─ Task.ProcessOutput           → Script.* children
│  ├─ Step.ChangeState
│  │  └─ Instance.AppendData             data persist
│  ├─ Step.RunOnEntryTasks / Step.RunOnExitTasks   tasks visible one by one
│  └─ Step.HandleSubFlow → Subflow.*     → Script.* mapping children
├─ Transition.{key}                      ONLY for a chained hop (2nd+ in one call)
│  └─ Step.* …                           that hop's own steps
├─ Transition.Settle                     end of the chain: the Busy→Active CAS (vnext.settle.cas; sent in the
│                                          data write's Db.LockAndReadHead batch when the hop writes data),
│                                          `instance.available` event on a real flip — pre-commit
├─ Instance.Fault                        failure path only: status lock + fresh UoW + reload + commit;
│                                          the `faulted` Instance.Activation is emitted inside it, after the commit
├─ Lock.Release/{lockKey}
├─ Events.PublishDeferred                staging deferred events onto the bus before the commit
├─ Uow.Commit                            transaction commit — then `instance.available.committed`
└─ PostCommit.{jobType}                  → post-commit job children
```

Five things worth calling out that the diagram doesn't show directly:

- **The transaction names the transition.** The job span is
  `TransitionJob.Execute/{transitionKey}`, so APM groups by transition instead of showing every
  job under one `TransitionJob.Execute` name. There is no `transition/{key}` span underneath any
  more: it carried nothing its parent lacked, so `TransitionExecutor.ExecuteOneAsync` lost its
  `[Trace]` aspect and `EnrichTelemetry` no longer renames its parent. Its tags still land on the
  transaction. A side benefit: the shape no longer depends on PostSharp weaving being active —
  with weaving off, the old rename landed on the ambient job/server span.
- **A chained hop still gets a node.** When one call runs several transitions (an inline
  auto-chain, or a sync request whose continuations run in-process), hop 2 onwards gets a
  `Transition.{key}` group span from `TransitionPipeline` — the transaction's name only describes
  the first hop. That span is also what `EnrichTelemetry` tags for those hops, so they no longer
  overwrite the transaction's tags.
- **Only steps that did something appear.** A step whose applicability guard did not match
  (no lock defined, no OnEntry tasks, not a subflow state, …) reports
  `StepOutcome.ContinueNoWork()` and its span is dropped from export. Flow control is unchanged —
  `NoWork` behaves exactly like `Continue`. Deliberately still recorded:
  `RunAutomaticTransitionsStep`'s no-winner exit, because it evaluated rules (scripts ran).
- **Names carry their subject.** `Cache.Get/{cacheKey}` and `Lock.Acquire/{lockKey}` put the
  operation's subject in the span name so the tree is readable without opening spans; the
  `cache.key` / `vnext.lock.key` tags stay for querying. A step's children (task spans, subflow
  starts, job enqueues, HttpClient calls) parent to that step's span, which is why the
  parenting/lane invariants (see [Trace Lanes](trace-lanes.md)) are re-verified on every change
  here. `Cache.*` spans appear anywhere a `CacheSet<T>` read/write runs, not only under
  `Transition.LoadContext`.
- **The episode span is a sibling, not a parent.** `Instance.Activation/{key}` is parented to the
  lane anchor exactly like the hops it covers, with its start backdated to the episode's trigger
  (the anchor's own start for an HTTP entry point); the final `Uow.Commit` that made the rest point
  durable is attached as an `ActivityLink`, not the longer-lived settling job. See
  [Activation episode](#activation-episode-why-the-span-is-synthetic).

## Reading the descent ladder

A built-in function that lands on an instance with an open subflow correlation forwards the whole
request to the child, and repeats that at every level. Each level gets one `Subflow.Descend` span, so
the chain reads as a ladder and each level's `Cache.*` and `Db.*` spans nest under the level that
paid for them:

```
GET .../instances/{id}/functions/state    server span (level 0)
├─ Auth.ResolveRoles
├─ Cache.Get/state-fn:v7:…                level 0's own cache read
└─ Subflow.Descend/chain-busy-middle      depth=1  transport=local
   ├─ Cache.Get/state-fn:v7:…
   └─ Subflow.Descend/chain-busy-leaf     depth=2  transport=local
      └─ Cache.Get/state-fn:v7:…
```

Three things this is built to answer, none of which were answerable before:

- **Which level paid for a cache miss or a `Db.SELECT`.** Before these spans a three-level read was
  one flat region under the server span, and the only way to attribute a cache read was to decode its
  key by hand.
- **Whether the hop was in-process or over the network** (`vnext.descent.transport`). A same-domain
  descent produced no spans at all, while a cross-domain one was visible through HttpClient
  instrumentation — so the cheap hop was the invisible one and the expensive hop was the traced one.
- **How deep the chain went** (`vnext.subflow.depth`). Nothing bounds the descent, so an unexpected
  depth is itself the finding.

`vnext.subflow.depth` is carried in-process by an `AsyncLocal` (`SubflowDescentContext`) and across a
domain boundary by the `X-Subflow-Depth` header — stamped on the way out by
`CurrentUserForwardHeadersHelper` and read on the way in by `ParentInstanceIdEnrichmentMiddleware`.
An absent or malformed header degrades to 0, so an older peer keeps working and only the numbering
restarts.

**Implicit parenting is load-bearing here.** These spans use the `StartActivity(name, kind)` overload,
not the one taking an explicit `ActivityContext`. The explicit overload sets `ParentSpanId` but leaves
`Activity.Parent` null, and baggage is inherited through the Activity *chain* — so an explicitly
parented descent span severs baggage for everything under it, including the cross-domain read one
level down that forwards `X-Root-Instance-Id` by reading that baggage back out. A test pins it
(`ADescent_InheritsTheCallersBaggage`).

## Span reference

All tag names live in `TelemetryConstants.TagNames` (`BBT.Workflow.Domain/Logging/TelemetryConstants.cs`)
unless noted otherwise. Every span with `span.category=business` renders in the default detail
level; nothing in this table is gated behind `AetherTracingRuntime.IsVerbose`.

### Identity tag hierarchy

OpenTelemetry attributes are physically flat key/value pairs; the diagram below is the logical
drill-down order to use when filtering a trace. A child node does not imply that every span repeats
all ancestor tags. The lane/transaction span owns the broad execution identity, while narrower
business spans add their own transition, step, task, job, or activation discriminator.

```mermaid
flowchart TD
    traceId["Trace: trace.id and x_request_id"]
    lane["Lane: vnext.trace.lane.anchor and vnext.lane.seq"]
    workflow["Workflow: vnext.domain, vnext.flow.key, vnext.flow.version"]
    rootInstance["Business root: vnext.root.instance.id"]
    instance["Instance: vnext.instance.id and workflow.instance.id"]
    transition["Transition: vnext.transition.key"]
    pipeline["Pipeline operation: Transition.*, Uow.Commit, PostCommit.*"]
    step["Step: vnext.step.order and vnext.step.outcome"]
    task["Task: vnext.task.key, vnext.task.type, vnext.task.trigger"]
    jobType["Job class: vnext.job.type"]
    jobState["Job source: vnext.state.from"]
    jobName["Scheduler identity: vnext.job.name"]
    activation["Episode: vnext.activation.transition.key, trigger, outcome"]

    traceId --> lane --> rootInstance --> workflow --> instance --> transition
    transition --> pipeline
    transition --> step
    transition --> task
    transition --> jobType --> jobState --> jobName
    instance --> activation
```

The practical query path is therefore `trace.id` → `vnext.root.instance.id` →
`vnext.instance.id` → `vnext.transition.key`. From there, choose the leaf discriminator relevant
to the operation. `vnext.job.name` is intentionally the final, high-cardinality scheduler identity;
group jobs by `vnext.job.type` or `vnext.transition.key` first. For an arm operation the waterfall
name is also readable as `BackgroundJob.Arm/{type}/{key}`, but the full unique name remains only in
`vnext.job.name`.

| Span name | ActivitySource | Key tags | Notes |
|---|---|---|---|
| `TransitionJob.Execute/{transitionKey}` | `BBT.Workflow.BackgroundJobs` | lane tags (`vnext.trace.lane`, `.anchor`, `vnext.hop.predecessor`, `vnext.lane.seq`) + the payload's job tags | The transaction on the async path (`TransitionJobHandler`). Naming it after the transition is what made the old `transition/{key}` child redundant. |
| `Transition.{key}` | `BBT.Workflow.Pipeline` | `span.category=business` + everything `EnrichTelemetry` stamps (flow, instance, correlation, chain depth) | Group span for a CHAINED hop only — `TransitionPipeline` opens it from hop 2 onwards. Hop 1 needs none: the transaction is already named after it. |
| `Step.{Name}` | `BBT.Workflow.Pipeline` | `vnext.step.order`, `vnext.step.outcome` (continue / stop / skipTo:{order}), `vnext.transition.key`, `span.category=business` | One per pipeline step **that did work** (`PipelineStepActivityHelper.StartStepActivity`). The transition tag identifies the owning hop. A step reporting `StepOutcome.ContinueNoWork()` has its span dropped from export (Recorded cleared), so non-applicable steps leave no trace. Trailing `Step` trimmed from the class name for display. |
| `Transition.LoadContext` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key` | Wraps `TransitionContextFactory`; child `Cache.Get`/`Instance.Load` spans attach automatically. `CreateFromPreloaded` is deliberately left unwrapped (no fresh load happened). |
| `Instance.Load` | `BBT.Workflow.Pipeline` | `span.category=business` | Wraps `instanceRepository.GetActiveAsync`. |
| `Instance.Query.Prepare` | `BBT.Workflow.Pipeline` | `span.category=business` | Wraps detailed-query/include construction (`WithDetailsAsync`) before execution. Child of `Instance.Load`; immediately followed by `Instance.Query.Execute`. Uses implicit parenting so baggage flows through. |
| `Instance.Query.Execute` | `BBT.Workflow.Pipeline` | `span.category=business` | Wraps EF query compilation/setup, lazy connection acquisition, all `Db.SELECT` children and materialization. Emitted by the detailed identifier/key finders and the focused subflow-start loader. This is the span that closes the residual gap between `Instance.Query.Prepare` and the first database command. |
| `Transition.Validate` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key`, `ActivityStatusCode.Error` + message on failure | Wraps schema validation + `TransitionExecutionPolicy`. |
| `Schema.Validate` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key`, `ActivityStatusCode.Error` + message on failure | Wraps the synchronous JSON-schema evaluation after the schema definition has been resolved from cache. Separates schema parsing/evaluation CPU from the preceding cache lookup. |
| `Instance.Persist` | `BBT.Workflow.Pipeline` | `span.category=business` | Wraps initial instance insertion, including EF change tracking / SaveChanges preparation and its `Db.INSERT` child. |
| `Files.Offload` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key` (the start transition's key on a start); `ActivityStatusCode.Error` + error code on failure | The x-storage swap at admission (`FileAdmission` on the sync validation point and the async accept; `InstanceCommandAppService.OffloadStartFilesAsync` before `Instance.Persist` on start): validation of every `x-storage` node, then the binding `create` calls. Appears **only** when the payload is an object and the flow's master schema declares an `x-storage` field, and never for a request the parent forwards to its active SubFlow — otherwise no span. The same span (Trusted mode, defence in depth) also wraps the swap of a transition **mapping** output in `CreateTransitionRecordStep` (with `vnext.transition.key`) and of every delta in the InstanceData write funnel (`InstanceDataWriteService.AppendAsync` / `AppendExplicitAsync`, before the write gate and the row lock, no transition key), but only when the element actually carries a `content` member at an `x-storage` path (read-only probe, no mutable DOM): no `x-storage` field, or only handles / no file nodes ⇒ no span — so the funnel pass after a mapped transition's swap leaves no span. |
| `Instance.AppendData` | `BBT.Workflow.Pipeline` | `vnext.data.version`, `vnext.data.size_bytes` | Wraps the v2 append/persist funnel. Size is the serialized UTF-8 byte count — the payload itself is never attached to a span. |
| `Db.LockAndReadHead` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.instance.id` | The append's lock prologue as ONE round-trip (`NpgsqlBatch`, outside EF so no `Db.*` children): `SET LOCAL` timeouts, `SELECT … FOR UPDATE` on the parent `Instances` row, the locked row's `DataSequence`, and the head row only when it differs from the head the writer already holds (joined by `(InstanceId, Sequence)`). Precedes `Instance.AppendData` inside the append transaction. A lock wait past `lock_timeout` ends it with 55P03. |
| `Db.InsertInstanceData` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.instance.id` | The append's write as ONE round-trip: the `IsLatest=false` demote (when a head exists) pipelined with the hand-written `INSERT` of the new row. Child of `Instance.AppendData`. |
| `TransitionRecord.Persist` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key` | Wraps the instance update plus transition-record insert/update in `CreateTransitionRecordStep`, including EF preparation before the provider command spans. |
| `Lock.Acquire/{lockKey}` | `BBT.Workflow.Pipeline` | `vnext.lock.key`, `vnext.lock.acquired` (false on Busy/409), `vnext.lock.lease_seconds`, `vnext.lock.kind` (`status` \| `chain`), `vnext.lock.attempts` (chain locks: attempts made; equal to the configured maximum with `acquired=false` is a retry exhaustion) | Emitted by both `InstanceStatusLock` (`kind=status`) and `TransitionLockScopeFactory` (`kind=chain`). A failed acquire is a span with `acquired=false`, not an exception span. |
| `Lock.Release/{lockKey}` | `BBT.Workflow.Pipeline` | `vnext.lock.key`, `vnext.lock.kind` (`status` \| `chain`) | Fires from the shared `TransitionLockScope.DisposeAsync`. `kind` is carried on the scope from whichever funnel constructed it. |
| `Transition.Continuation/{mode}` | `BBT.Workflow.Pipeline` | `vnext.transition.key`, `vnext.continuation.mode`, `vnext.continuation.has_next`, error status on failure | What happens between one hop finishing and the next starting. Current execution emits `Inline`, which hands the next context to the loop; `Enqueue` is a legacy enum/implementation and is not registered. |
| `Transition.Settle` | `BBT.Workflow.Pipeline` | `vnext.transition.key`, `vnext.settle.status`, `vnext.settle.cas` (`flipped` \| `lost` \| `skipped`), `vnext.activation.emitted`; ActivityEvent `instance.available` (tags `vnext.instance.id`, `vnext.state.to`) **only** when the CAS flipped | The resting-status flip that closes a transition — status write, its lock, the state notification. `vnext.settle.status` is stamped whether the hop flipped, lost the race or never tried; `vnext.settle.cas` is what tells them apart: `flipped` — this hop made the instance Active; `lost` — the row was no longer Busy, a concurrent settler did; `skipped` — the guard did not apply (non-owner, no resolved status, Busy-subtype target, open SubFlow correlation). The `instance.available` event marks the flip **pre-commit**; the durable counterpart is `instance.available.committed` (below). `vnext.activation.emitted=true` means this settlement recorded an `ActivationVerdict` and an `Instance.Activation` span follows the commit. |
| `Uow.Commit` | `BBT.Workflow.Pipeline` | `vnext.transition.key` when transition-owned | The transaction commit in `TransitionRunner` and its transition-owned recovery/mutation paths. After it returns, on a flipped CAS, `TransitionRunner` adds the ActivityEvent `instance.available.committed` to `Activity.Current` — the **transaction** (job span or server span), since this span is already closed. |
| `Instance.Activation/{key}` | `BBT.Workflow.Pipeline` | `vnext.activation.outcome` (`active` \| `completed` \| `canceled` \| `faulted` \| `busy.parked` \| `busy.subtype`), `vnext.activation.trigger` (`http` \| `start` \| `manual` \| `event` \| `retry` \| `ack` \| `scheduled` \| `timeout` \| `ack-timeout` \| `trigger` \| `job`), `vnext.activation.transition.key`, `vnext.activation.hops` (the settling hop's `vnext.lane.seq`), `vnext.activation.duration_ms`, `vnext.activation.partial` (only when true), `vnext.activation.clock_skew` (only when true), `vnext.settle.cas` (`flipped` \| `n/a`), `vnext.instance.id`, `workflow.instance.id`, `vnext.domain`, `vnext.flow.key`, `vnext.transition.key` (the settling hop's), `vnext.state.to`, `vnext.layer=orchestration`, `span.category=business` | **Kind `Internal`, one per activation episode, and SYNTHETIC**: its start is **backdated** to the episode start carried on the lane (`WorkflowTraceLane.Episode.StartedAt` — the server span's start for an HTTP entry point, the callback span's for a timer/timeout/ack-timeout fire), its parent is the **episode trace root** (`EpisodeTraceRoot`; the lane anchor is a legacy fallback), and the final `Uow.Commit` that made the rest point durable is attached as an **`ActivityLink`**. Emitted **after that UoW commit** (`ActivationActivity.Emit`, from `TransitionRunner`, `PostCommitParentMutationService.MutateFreshAsync`, `TransitionPipeline.MarkInstanceFaultedAsync`, `JobTimeoutRecoveryService`) — never at Settle, whose flip is not yet durable. `{key}` = the settling hop's transition key, else the episode's first-hop key, else `resume`; `vnext.activation.transition.key` retains that first-hop key. A parent with a live SubFlow does not emit a false `busy.subflow` completion; the child inherits the episode and emits for the surface that becomes available. `vnext.activation.partial=true` when the start was not carried (older producer, or an entry point that seeded none) — the span then covers only the settling hop. An anchor from another trace is never trusted as parent (falls back to the ambient span). See [Activation episode](#activation-episode-why-the-span-is-synthetic) below and [Trace Lanes § Activation episode](trace-lanes.md#activation-episode) for who emits and who never does. |
| `Instance.Create` | `BBT.Workflow.Pipeline` | `vnext.flow.key`, `vnext.flow.version`, `vnext.instance.data.appended` (the start request carried attributes ⇒ an initial data version was appended), `vnext.instance.id` (on success); `ActivityStatusCode.Error` + message on failure | Wraps `InstanceCommandAppService.PrepareInstanceAsync`: aggregate construction, start-transition validation, the INSERT, the initial `Instance.AppendData` and the `RequiresNew` commit that makes them durable — or, when a step failed, the rollback that leaves no instance. Previously only the inner `Instance.AppendData` was visible in the start transaction. |
| `Instance.Timeout.Schedule` | `BBT.Workflow.Pipeline` | `vnext.instance.id`, `vnext.job.name`; `ActivityStatusCode.Error` + message when scheduling throws (the exception stays swallowed — a start never fails on it) | Wraps `ScheduleWorkflowTimeoutIfConfiguredAsync` **after** its `effectiveTimeout == null` early return, so it only appears when the workflow declares a timeout: schedule resolve (possibly a script), the Dapr scheduler round-trip and the job row — the start request's previously unnamed tail. |
| `Instance.Fault` | `BBT.Workflow.Pipeline` | `vnext.transition.key`, `error.code`, `ActivityStatusCode.Error` + the pipeline error's message | Wraps `TransitionPipeline.MarkInstanceFaultedAsync`: the status lock, a fresh `RequiresNew` unit of work, the reload, `instance.Fault(...)` and its commit — which used to run unnamed after the failing step's span had closed. The `faulted` `Instance.Activation` is emitted inside it, after the commit, regardless of `OwnsStatus`. |
| `Admission.Reserve` / `Admission.TakeOver` / `Admission.ReserveSubflowChain` | `BBT.Workflow.Pipeline` | `vnext.transition.key`, `vnext.instance.id`, `vnext.admission.outcome` (`marked` \| `already_busy` \| `skipped` \| `lock_conflict`) | The Busy CAS with ancestor propagation in `TransitionAdmissionService` (sync path). `Admission.ReserveSubflowChain` is **legacy**: the async accept no longer reserves the SubFlow chain (a forwardable transition is proxied to the leaf, see [SubFlow Transition Proxy](../architecture/subflow-transition-proxy.md)), so current runtimes never emit it; it can only appear in traces from an older runtime. Before it the flip was visible only as bare `Db.UPDATE`s, so a sync `409 Instance:100031` had no span saying why — that is `already_busy`. A rejection is a tag, not an error status: the CAS worked and answered. |
| `SyncTransitionStrategy.ExecuteAsync` | `BBT.Workflow.Pipeline` | `vnext.transition.key`, `vnext.domain`, `error.code` on failure | The sync strategy envelope. Same name as before, **source changed from `BBT.Aether.Aspects`** for the same reason as `Task.Execute.{taskKey}`: the aspect overwrote the error with `Ok`. |
| `LongPoll.AckResume` | `BBT.Workflow.Pipeline` | `vnext.instance.id`, `vnext.flow.key`, `vnext.domain`, `vnext.longpoll.ack_resume.outcome` (`resumed` \| `not_awaiting` \| `instance_not_found`), error status on failure | Envelope for `LongPollAckResumeService`: the pre-check load plus the resume. An ack skipped because the other trigger already resumed used to leave no trace of that decision. |
| `Instance.Retry` | `BBT.Workflow.Pipeline` | `vnext.instance.id`, `vnext.flow.key`, `vnext.domain`, error status + `error.code` on failure | Envelope for `InstanceRetryAppService.RetryAsync` (load, unfault CAS, re-run or subflow restart). The restart-subflow branch calls its handler directly rather than through `PostCommit.*`, so nothing named the operation before. |
| `TransitionTimerJob.Execute` / `TimeoutJob.Execute` / `LongPollAckTimeout.Execute` | `BBT.Workflow.BackgroundJobs` | job tags from `BackgroundJobActivityHelper.EnrichActivity`, error status + `error.code` / `error.type` + exception event on failure | The deferred job transactions (timer fire, workflow timeout, ack fallback). Each starts its own trace and activation episode. The timer handler used to discard the transition's `Result` and close `Ok` unconditionally. |
| `python.execute` | `BBT.Workflow.Execution.Python` | `task.key`, `task.type` (not the `vnext.task.*` convention) | Execution-host Python task span (`PythonTaskInvoker`); it has no `Invoke.Prepare` child. |
| `Inbox.Forward` | `BBT.Workflow.Workers.Inbox` | kind `Client`, `span.category=business`, `vnext.domain`, `vnext.flow.key`, `vnext.instance.id` | `DaprOrchestrationForwarder`: the Inbox worker's only outbound call, to the orchestration endpoint that does the work. Separates a delayed delivery from a deliberately dropped one. The enclosing `*.Handle` consumer span now ends in `Error` (`error.type` + exception event) when the handler throws — an isolated delivery is its own trace, so the error Aether records on `Inbox.Process` never reached it. |
| `Event.Intake` | `BBT.Workflow.Pipeline` | `vnext.domain`, `vnext.flow.key`, `vnext.event.action`, `vnext.transition.key` (when given) | `EventAppService` entry for an event delivery: definition resolve, the mapping script (`Script.Execute`, `vnext.script.kind=eventMapping`) and correlation. `Event.ResolveInstance` is its child when the mapping yields a selector and no key — a filtered scan of the instance store. |
| `Schedule.Start` | `BBT.Workflow.Pipeline` | `vnext.domain`, `vnext.flow.key` | `InstanceScheduleAppService` entry for one scheduler tick (`POST .../instances/schedule`): the tick-derived key and the delegated start. Takes no lock of its own — the endpoint assumes Dapr delivers a tick to a single replica (see `docs/domain/scheduled-workflow-start.md` § Delivery assumption). |
| `Transition.Intake` | `BBT.Workflow.Pipeline` | `vnext.transition.key`, `vnext.instance.busy` (the Busy flag the fast-fail projection read) | Head of `InstanceCommandAppService.TransitionAsync`: `LoadForIntakeAsync` (the instance, handed to the execution, and the admission snapshot from the same row) + the definition resolve + the Busy fast-fail verdict. Runs for **every** transition request (sync and async); a Busy rejection still produces the span. |
| `Transition.Enqueue` | `BBT.Workflow.Pipeline` | `vnext.transition.key`, `vnext.job.name`, `vnext.enqueue.path` (`Direct` \| `Outbox` — which delivery path the enqueue gateway took) | `AsyncTransitionStrategy.EnqueueAndSaveJobAsync`: the durable half of the async accept — job row, gateway decision, `RequiresNew` commit — run under the status lock. Was the unnamed remainder of the 202 server span. |
| `BackgroundJob.Arm/{type}/{key}` | `BBT.Workflow.BackgroundJobs` | `vnext.job.name`, `vnext.job.type`, `vnext.transition.key`, `vnext.state.from`, `span.category=business`; `ActivityStatusCode.Error` + message when `ArmAsync` throws (rethrown) | `BackgroundJobActivityHelper.StartArmActivity` around `IBackgroundJobArmHandle.ArmAsync` in `AsyncTransitionStrategy`: the controlled-cardinality type and transition key are visible in the waterfall, while the unique scheduler job name remains a tag. Aether's own `BackgroundJob.Schedule*` spans are Verbose-gated. Automatic continuations do not arm jobs. |
| `Events.PublishDeferred` | `BBT.Workflow.Pipeline` | `vnext.transition.key` | Staging deferred domain events onto the transactional outbox before the commit. The removed `EventHook.*` model is documented only as historical evidence in [Event Trace Chain](event-trace-chain.md). |
| `Subflow.Descend/{targetFlow}` | `BBT.Workflow.Instances.Read` | `vnext.subflow.depth`, `vnext.descent.transport` (`local` \| `remote`), `vnext.descent.function` (`state` \| `master` \| `schema` \| `view` \| `extensions` \| `authorize` \| `matrix` \| `ack`), target `vnext.domain`/`vnext.flow.key`/`vnext.instance.id`, `vnext.parent.instance.id`, `vnext.descent.outcome` (only when the descent produced no usable answer) | One level of a built-in function's walk into an active subflow. Emitted by the five `InstanceQueryAppService` descent helpers, `AuthorizeAppService`'s subflow forward and its authorization-matrix forward, `ViewContentResolutionService`'s cross-domain resolve, `InstanceCommandAppService.AcknowledgeLongPollAsync`'s chain descent and `InstanceRetryAppService`. See "Reading the descent ladder" below. |
| `Auth.ResolveRoles` | `BBT.Workflow.Authorization` | `vnext.auth.provider`, `vnext.auth.memo.hit`, `vnext.auth.roles.count`, `vnext.auth.outcome` (`resolved` \| `empty` \| `failed`), `vnext.auth.position`, `sub`, `act.sub` | Caller-role resolution through an external provider. Emitted on BOTH the provider call and the request-scope memo hit, with the difference in `memo.hit` — the compile cache's rule. Only providers that do I/O are instrumented; the default provider reads `ICurrentUser` in-process. |
| `Instance.Read/{kind}` | `BBT.Workflow.Instances.Read` | `vnext.domain`, `vnext.flow.key`, `vnext.layer=orchestration`, `span.category=business` | Envelope for one built-in instance read; `{kind}` is a closed set (`InstanceReadKinds`). **The only thing that can carry per-function latency**: built-in and custom functions share one route template (`FunctionController.cs:187`), so the APM transaction name is identical for a state poll, a view read and a custom-function call. Opened in `InstanceQueryAppService`, not the controller — a descent re-enters the service once per level, so a controller-level envelope would count one read where the request performed three. The five kinds that also name a descent reuse the descent vocabulary's exact strings. `state` and `data` open it on the BUILD branch only; the 304 / cache-hit branch creates **no span at all**, and the discriminator travels instead as `vnext.function.key` + `vnext.read.fastpath` (`notModified` \| `cacheHit` \| `build` \| `disabled`) on the TRANSACTION, written on every branch at zero span documents. Pinned by `GetInstanceStateAsync_304Branch_CreatesNoSpansAndTagsTheTransaction`. |
| `Instance.Read.BuildGate` | `BBT.Workflow.Instances.Read` | `vnext.buildgate.outcome` (`build` \| `coalesced`), `vnext.buildgate.contended`, `span.category=business` | The wait on the per-key gate that coalesces concurrent active-subflow state builds. A parent's own row cannot see subflow-internal status flips, so this read bypasses the long-poll fast path and descends live; the gate is what stops N simultaneous polls on one parent from performing N descents. The span covers the wait **and** the double-check after it, because the double-check is what the wait was for — `coalesced` means the holder's descent answered this request too. `contended` is measured with a non-blocking acquire first: without it an uncontended acquisition and a short wait are the same number. Opened on the gate path only, which is already the build branch, so it adds nothing to the hot path. Pinned by `GetInstanceStateAsync_ActiveSubflowBuild_OpensTheBuildGateSpan` and `…_TagsTheWaitAsCoalesced`. |
| `Auth.Decide` | `BBT.Workflow.Authorization` | `vnext.auth.decision` (the verdict), `vnext.auth.roles.count`, `span.category=business` | The authorization decision itself, in `AuthorizeAppService`. Role resolution had a span and the subflow forward had a span, while the verdict they exist to produce had neither — so a denial could be seen arriving and never explained. **Carries no grant expression, role name or caller identity** beyond the `sub`/`act.sub` the platform already propagates: a span is exported to a system with a different access boundary than the workflow's. |
| `Auth.FilterTransitions` | `BBT.Workflow.Authorization` | `vnext.auth.keys.evaluated`, `vnext.auth.keys.allowed`, `vnext.auth.evaluator.creations`, `span.category=business` | One transition role-filtering pass in the state function. **One span for the pass, never one per key**: the parent-override branch filters key by key and builds a fresh evaluator each time, and a span per key would turn an O(N) latency problem into an O(N) telemetry problem inside the very trace meant to reveal it. Building an evaluator serializes the instance's full latest data, so `evaluator.creations` is the number to read — one is healthy, a count tracking the key count is the defect. Opened only when there are keys to filter. |
| `Auth.PreviousUserLookup` | `BBT.Workflow.Authorization` | `span.category=business` | The conditional previous-manual-transition read, the one database round trip an authorization evaluation can add. Opened **inside** the branch that performs it, so its presence means the query ran — a span outside the guard would report a lookup that never happened and "no `PreviousUserLookup` in this trace" would stop meaning "no extra query was needed". |
| `HumanTask.Scan/{flow}` | `BBT.Workflow.Instances.Read` | `vnext.flow.key`, `vnext.humantask.candidates`, `span.category=business` | One workflow schema's candidate query in the `human-task` fan-out — the selection, and nothing else. One per schema, opened in parallel branches, so a branch's `Db.*` children are attributable to it: without it every schema's database work hangs directly off the read envelope and a slow schema cannot be told from a slow endpoint. Selection and descent are timed separately on purpose; their cost shapes are unrelated. |
| `HumanTask.Descend/{flow}` | `BBT.Workflow.Instances.Read` | `vnext.flow.key`, `vnext.humantask.roots`, `vnext.humantask.resolved`, `vnext.humantask.authorized`, `span.category=business` | One workflow schema's entire leaf descent: every level, local and remote, for all of that flow's candidates. The per-hop `Subflow.Descend/{targetFlow}` spans nest under it, so the ladder stays readable while this carries the branch total — a domain boundary is one hop for a whole branch, so the gap between this span and the sum of its children is the local work. `roots` minus `resolved` is the branch's silent-drop count (the same figure `WorkflowLogs` 20450-20456 explain). |
| `HumanTask.Authorize/{flow}` | `BBT.Workflow.Instances.Read` | `vnext.flow.key`, `vnext.humantask.leaves`, `vnext.humantask.authorized`, `span.category=business` | Leaf-side authorization at ONE level of a descent: evaluator construction plus grant evaluation for every leaf found there. One span for the level, not one per leaf — a branch can carry hundreds of candidates and the cardinality would swamp the trace for what the counts already say, the same rule `View.Resolve` follows for its rule walk. Opened lazily: a level that only descends authorizes nothing and leaves no span. This is where evaluator construction becomes visible, which can serialize an instance's full latest data. |
| `View.Resolve` | `BBT.Workflow.Instances.Read` | `vnext.view.rules.evaluated`, `vnext.view.selected`, `span.category=business` | The ordered walk through a state's or transition's `views` array until a rule matches. Each rule is a compiled C# script and is invisible on the warm path — `Script.Compile` appears only on a cold compile, so a request that evaluated four rules and one that evaluated none look identical. One span for the walk with the count and the winner as tags, not one span per rule. |
| `Schema.Validate` (function path) | `BBT.Workflow.Pipeline` | `span.category=business` | JSON-schema evaluation of a function request body. The transition path has carried this span since the trace-tree work while the function path did the same work unmeasured, so the two surfaces disagreed about whether schema evaluation is visible. Wraps evaluation only — the schema cache read before it is already a `Cache.Get`. |
| `Remote.Send/{clientType}` | `BBT.Workflow.Gateway` | `vnext.remote.transport` (`dapr` \| `http`), `vnext.remote.host`, `vnext.dapr.app_id` (Dapr only), error status on throw | The one outbound cross-domain call every `Remote*` service makes, at `RemoteTransportRouter.SendAsync`. Kind `Client`. **One span per logical call, never per attempt** — per-attempt spans multiply export volume during the very outage they describe, and the client instrumentation already draws each attempt; this span therefore covers retries, circuit-breaker waits and the sidecar's `ERR_DIRECT_INVOKE` normalization, which were invisible before. The relative path is neither named nor tagged: it carries instance ids. The router's public method stays synchronous (its two contract throws are synchronous) and awaits inside a private core — a `using` span in the old non-async body would have been disposed before the first attempt ran. |
| `SubFlow.ChildFault/{domain}/{flow}` | `BBT.Workflow.SubFlow` | `vnext.subflow.operation=child_fault`, `vnext.subflow.result` (`faulted` \| `not_found` \| `already_terminal`), subflow/parent instance ids | One child terminated by a parent's downward fault cascade (`ChildSubflowFaultService`). Its cancel twin has had a span since the subflow work; this leg had none, so a fault cascade was the one child-termination path invisible in a trace. The `result` tag exists because the two early returns are otherwise indistinguishable from a completed fault. |
| `Cache.Get` / `Cache.Set` (function response cache) | `BBT.Workflow.Cache` | `cache.key` (tag only), `cache.hit`, `cache.component_type=function-response` | The function response cache in `StateStoreCacheGateway`. The only cache in the runtime whose hit/miss was invisible: it reaches its store through the Execution service, so it appeared as an `Invoke.*` span with nothing marking it a cache — while a hit there skips the function's entire task set. **Its key is authored by the domain, so it stays out of the span name** and is carried as a tag; the existing `Cache.Get/{key}` names are already unbounded enough to need a query-time runtime field to normalise them. |
| `Cache.GenerationGet/{redisKey}` | `BBT.Workflow.Cache` | `cache.component_type`, `cache.store` | The generation-token read that precedes EVERY component resolution. The caller's `Cache.Get` sits after it, not around it, so this round trip was previously attributed to nothing. |
| `Db.{VERB}` | `OpenTelemetry.Instrumentation.EntityFrameworkCore` | `db.statement` (text, `@p0` placeholders — parameter VALUES stay behind `OTEL_DOTNET_EXPERIMENTAL_EFCORE_ENABLE_TRACE_DB_QUERY_PARAMETERS`, false unless set) | One span per EF Core command, so a DB region resolves into the commands it actually ran. `VERB` is `SELECT`/`INSERT`/`UPDATE`/`DELETE`/`MERGE`, or `Query` when the first token is none of those. Renamed from the default DisplayName, which is the **database name** — a single transition showed fifteen siblings all called `Aether_WorkflowDb`. Reads as a check on the documented include strategy: `Instance.Load` should contain one `Db.SELECT` child under `WorkflowExecution:LatestOnlyInstanceLoading` when the instance has no open child correlation (instance joined with its at most one latest data row and an `EXISTS` for an open correlation), and two when it has one (the open `ChildCorrelations` follow as an explicit collection load — joining them too would repeat the data's jsonb per correlation), and three otherwise (instance + full `DataList` + `ChildCorrelations`, split queries). |
| `Transition.ValidatePolicy` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key`, error status + message on failure | Wraps `ValidatePolicyAsync`. No I/O, but it runs on every auto-chain hop — the transition tag identifies which hop was validated without increasing span-name cardinality. |
| `Discovery.Resolve/{domain}` | `BBT.Workflow.Pipeline` | `vnext.discovery.domain`, `vnext.discovery.endpoint_kind`, `span.category=business`; error status + message on disabled discovery, 404, or a transport/HTTP failure | Wraps `DomainDiscoveryResolver.GetEndpointAsync`, called from 32 sites (the trigger task executors, the `RemoteInstance*AppService`s, `RemoteAuthorizeAppService`, `RemoteRelatedInstanceReader`). Reuses the pipeline's `ActivitySource` rather than a new one — parents to whatever is ambient at the call site with no per-call-site edits, and turns the discovery HTTP call from an unattributed HttpClient span into this span's child. The endpoint cache was deliberately removed, so discovery is queried on **every** resolution — this span's rate IS the true cross-domain resolution rate, not a cache-miss rate. |
| `Invoke.{taskType}/{taskKey}` | `BBT.Workflow.Execution.Invokers` | `vnext.task.key`, `vnext.task.type`, error status on a failed invocation | Execution-side, at `TaskInvokerRegistry.InvokeAsync` — the one place every task type passes through. A CacheAside source task runs through its own executor, so a source that routes Remote gets its span here like any other task. |
| `Execution.HandleInvoke` | `BBT.Workflow.Execution` | `vnext.task.key`, `vnext.task.type`, `vnext.layer=execution`, `span.category=business` | Execution-service span in `TaskInvokeHandler.HandleAsync` (shared by the HTTP controller and the gRPC service, so both transports trace identically) wrapping identity-claim normalization, trace/tag restoration onto the ambient transaction, and the `TaskInvokerRegistry.InvokeAsync` call — parent of `Invoke.{taskType}/{taskKey}`. Opened *inside* the already-captured transaction `Activity.Current` (so `SetTag`/`SetBaggage` calls made alongside it still land on the transaction, not this child) — what remains of the transaction's own head after this span closes is pure transport work (model binding / protobuf parse / middleware), measurable by subtraction. |
| `Invoke.Prepare` | `BBT.Workflow.Execution.Invokers` | `vnext.task.key`, `vnext.task.type` | Covers everything an invoker does BEFORE its outbound call — binding deserialization, client construction, header/URL/body prep. Disposed immediately before the outbound I/O call (HTTP/Dapr client span) so the trace separates "our prep" from "their latency". Present in every invoker (`InvokerActivityHelper.StartPrepareActivity`). |
| `Cache.Get` / `Cache.Set` (CacheAside task) | `BBT.Workflow.Cache` | `cache.key` (tag only), `cache.hit`, `cache.component_type=cacheaside` | `CacheAsideTaskExecutor` reads and writes through the same `StateStoreCacheGateway` as the function response cache, so the hit/miss decision and the best-effort write-back after a miss are `Cache.Get`/`Cache.Set` spans distinguished only by `cache.component_type`. They replace the former `CacheAside.Read/Write` spans, which belonged to the removed invokers. |
| `Task.Resolve` | `BBT.Workflow.Tasks` | `vnext.task.key`, error status on a resolve failure | Component-ref resolution + clone inside `TaskFactory` / `PooledTaskFactory.CreateExecutionTaskAsync` — the previously unattributed head of `Task.Execute.{key}`. Lives INSIDE the factory (not at the `TaskExecutionEngine` call site) so FanOut and CacheAside resolutions get it too. |
| `Task.PrepareInput` | `BBT.Workflow.Tasks` | `vnext.task.key`, `vnext.task.type` | Always-on since Task 4. Nests under `Task.Execute.{key}`. |
| `Task.Invoke` | `BBT.Workflow.Tasks` | `vnext.task.key`, `vnext.task.type` | Same as above. |
| `Task.ProcessOutput` | `BBT.Workflow.Tasks` | `vnext.task.key`, `vnext.task.type` | Same as above; its own `Script.*` children (output mapping). |
| `Task.Journal.Complete` | `BBT.Workflow.Tasks` | `vnext.task.key`, `vnext.task.type` | Wraps the journal-row completion persist (`TaskExecutionEngine.PersistCompletionAsync`), after output has been applied to the context. For a task with data output it runs **inside** the data append's transaction — after `Db.InsertInstanceData`, before the commit — and its child is the single `INSERT InstanceTasks` (or the retry's `UPDATE`); see [instance-task-and-action-history § One write per task](instance-task-and-action-history.md#one-write-per-task). |
| `Task.Execute.{taskKey}` | `BBT.Workflow.Tasks` | `vnext.task.key`, `vnext.task.trigger` (OnExecute \| OnEntry \| OnExit \| Extension \| …), `vnext.instance.id`, `vnext.flow.key`, `vnext.domain`, `vnext.transition.key`; `ActivityStatusCode.Error` + `error.type`/`error.code` when the task fails without a continuing boundary | Started by `TaskExecutionActivityHelper.StartExecuteActivity` in `TaskExecutionEngine.ExecuteAsync`; the parent that `Resolve`/`PrepareInput`/`Invoke`/`ProcessOutput`/`Journal.Complete` nest under (`Task.Journal.Create` is gone: with no per-task journal probe there was nothing left to wrap). **Source changed from `BBT.Aether.Aspects`** (it used to come from Aether's `[Trace]` aspect): the aspect sets `Ok` on every normal return, and the engine reports failure through its `Result`, so every error it recorded was overwritten and a failed task always rendered green. A saved query filtering on the old source must be updated. The phase spans (`Task.PrepareInput`/`Invoke`/`ProcessOutput`) now also end in `Error` + `error.code` when their phase fails. |
| `FanOut.Item` | `BBT.Workflow.Tasks` | `vnext.fanout.item.key`, `.index`, `.alias`, `.queue_wait_ms`; the batch's own `Task.Invoke` span carries `vnext.fanout.item.count`, `.succeeded.count`, `.failed.count`, `.timed_out` | Pre-existed; one span per fan-out batch item. |
| `Trigger.Local` | `BBT.Workflow.Tasks` | `vnext.task.key`, `vnext.task.type`, `vnext.trigger.target.domain/flow/instance` | Pre-existed; not gated — the remote branch of the same task type already produces an HTTP/Dapr client span, so this covers the local (in-process) branch, which otherwise leaves no trace at all. Also the intended `WorkflowTraceLane` child-lane anchor for whatever the invocation enqueues. |
| `Script.Compile/{identity}` | `BBT.Workflow.Scripting` | `vnext.script.cache.hit`, `vnext.script.key` (miss-only, see below), `span.category=business` | Covers one compile call, hits included (sub-ms, tagged rather than skipped). **Reverses** the 2026-08 script-perf decision — see "Compile-span decision reversal" below. Named `Script.Compile/{identity}` on every compile (miss, wait, and hit alike) so a trace with several rules evaluating in one transition shows WHICH script is behind each span without opening it — `identity` is `ScriptCode.TraceIdentity`, resolved authored-first: an explicit `location` wins when present; a reference-encoded script with no `location` falls back to the `Reference.ToString()` (`{Domain}/{Flow}/{Key}/{Version}`); only a truly anonymous inline script falls through to an `inline:{hash8}` prefix. The raw-string `CompileToInstanceAsync(string, ...)` overload has no `ScriptCode` to draw an identity from and keeps the bare `Script.Compile` name. **`identity` is a readable LABEL, not a unique key** — `Location` is a component-relative path, not namespaced by domain or flow, so two unrelated scripts can produce the same span name: in vnext-example today, `./src/AlwaysTrueRule.csx` resolves to two distinct script bodies (`subflow-orchestration` vs. `chain-busy`/`contract-signing`, the latter two identical to each other), and `./src/UserSessionMapping.csx` likewise resolves to two distinct bodies (`account-opening`'s Extension vs. its Workflow) — two confirmed location-string collisions with differing content in that repo alone. Do not treat the span NAME as a cache or dedup key. The mitigation already exists on the miss path (where the cost is): `vnext.script.key` still disambiguates precisely there, because it IS the evaluator's cache key (or a source hash prefix) — so a miss span can always be told apart exactly, even when two miss spans share the same name. The NAME can afford to carry identity on every compile (not just misses) because `Location` is already a materialized string — no hashing, no allocation beyond the interpolation. `vnext.script.key` is unchanged by this: still miss-only, still the precise evaluator cache key (or a source hash prefix) — the tag stays the exact cache identity, while the name stays the cheap, readable one; the two serve different purposes. `vnext.script.key` (the evaluator's precomputed cache key when the caller has one, else a SHA-256 prefix of the source) is tagged **only when `compilation.Compiled` is true** (an actual cache miss) — the hit hot path never computes or sets it, keeping it allocation-free. |
| `Script.ResolveHelpers` | `BBT.Workflow.Scripting` | `vnext.script.helper.count` | Covers a helper-set resolve + compile — the previously-invisible ~2s cold cost noted in the script-perf work. |
| `Script.Execute` | `BBT.Workflow.Scripting` | `vnext.script.kind` ∈ `lockKey` \| `subflowInputMapping` \| `subflowOutputMapping` \| `functionOutput` \| `condition` \| `timer` \| `transitionMapping` \| `workflowOutput` \| `eventMapping`; `ActivityStatusCode.Error` when the script fails | Wraps compile plus invocation at a call site with no existing delimiting span. Task input/output mappings are deliberately **not** wrapped separately — `Task.PrepareInput`/`Task.ProcessOutput` already delimit them. For subflow input mappings, `Script.Compile/{identity}` and `Script.Invoke` children split cold compilation from execution. The `subflowOutputMapping` span also covers the downstream `AppendAsync`/`UpdateAsync` persistence; Task 9's `Instance.AppendData` child now makes that timing decomposable. The `functionOutput` kind covers the function's `IOutputHandler` script invocation in `FunctionAppService`, nested under `Function.BuildResponse`. **Controller ruling**: `Script.Execute` deliberately carries no `vnext.script.key` — the `vnext.script.kind` tag plus the parent span's context (the enclosing step/subflow/function span) are enough to identify which script ran; `Script.Compile` carries identity in its NAME on every compile, and its `vnext.script.key` tag remains cold-path-only (see above). |
| `Script.Invoke` | `BBT.Workflow.Scripting` | `span.category=business` | Child of a subflow-input `Script.Execute`; covers only the already-compiled mapping delegate call. This prevents cold traces from showing the post-compile execution time as an unexplained blank region. |
| `SubFlow.Start/{domain}/{flow}` | `BBT.Workflow.SubFlow` | `vnext.subflow.operation=start`, `vnext.subflow.type`, parent/subflow/root instance identifiers | Covers the complete subflow-start operation, including the optional input mapping, request construction and local/remote start call. The input mapping's `Script.Execute` is a child, so time between compile, invocation and dispatch stays contained rather than rendering as sibling gaps. |
| `SubFlow.StateChange/{domain}/{flow}` | `BBT.Workflow.SubFlow` | `vnext.subflow.operation=state_change`, parent/subflow instance identifiers, `vnext.subflow.new_state`, `vnext.subflow.result`, `vnext.subflow.notification_seq` (the sub-item's counter; the creation-time notification is 1), `vnext.subflow.delivery` (`relay` \| `inbox` \| `start-response`: a cross-domain child's creation state read off its start response), `vnext.subflow.changed_at` (child's publish time, ISO 8601 UTC) | One `sub:state-changed` applied to the parent by `SubflowStateService`. Its child `Lock.Acquire/…:sub:{subId}` is the per-sub-item lock the terminal paths (`SubFlow.Completion` / fault / cancel) also take, so the seq and delivery tags name which notification held it while a terminal path waited; span start minus `changed_at` is the delivery latency. |
| `Cache.Get/{cacheKey}` | `BBT.Workflow.Cache` | `cache.key`, `cache.hit`, `cache.l1.hit`, `cache.source` (`l1` \| `l2` \| `backend`), `cache.negative`, `cache.coalesced`, `cache.generation`, `cache.store=dapr`, `cache.component_type`, `span.category=business` | `CacheSet<T>.GetByVersionAsync`/`GetLatestByNameAsync` read path (`GetResolvedAsync` / `GetFullVersionAsync`). See "Cache span verification" below. |
| `Cache.Write/{cacheKey}` | `BBT.Workflow.Cache` | same shape as `Cache.Get`; `ActivityStatusCode.Error` + the exception when the distributed write fails | The **write-back of a cache-aside miss** (`CacheSet<T>.TryWriteAsync`), so it appears as a child of the `Cache.Get` that missed. Deliberately a different name from `Cache.Set`: this is traffic the cache creates for itself on the read path, not a caller publishing. The write failure is swallowed by design — a cache that cannot be written is still a correct read — and this span is the only signal of it outside the log. |
| `Cache.Set/{cacheKey}` | `BBT.Workflow.Cache` | same shape as `Cache.Get` plus `cache.generation` from the bump | `CacheSet<T>.SetAsync`. Also covers the warm-resolutions pass (no separate `Cache.Warmup` span — see note below). |
| `Cache.Remove/{cacheKey}` | `BBT.Workflow.Cache` | `cache.generation` | `CacheSet<T>.InvalidateAsync`. |
| `Subflow.*` | `BBT.Workflow.SubFlow` | subflow-specific | Pre-existed (`SubFlowActivityHelper`: start/forward/complete/fault/cancel). Own `Script.*` children for input/output mapping. |
| `PostCommit.{jobType}` | `BBT.Workflow.BackgroundJobs` | `span.category=business`, `vnext.instance.id`, `vnext.transition.key`; `ActivityStatusCode.Error` + `error.code` when the handler fails | The per-job span (`PostCommit.StartSubflowJob`, `PostCommit.ForwardToSubflowJob`, …) lives on the **BackgroundJobs** source, not Pipeline — a query filtered on `BBT.Workflow.Pipeline` misses it. A failed handler used to leave it `Unset` (only a log line). A real child of the transition that just committed (`PostCommitExecutor`). This keeps the work filling the interval after `Uow.Commit` adjacent to that commit in Elastic's tree. Owns its subflow/forward children. |
| `PostCommit.Coordinate` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key`, error status on failure | Wraps creation of the fresh post-commit scope and `PostCommitTransitionCoordinator`. The scope reuses the committed context's definition (`resolvedWorkflow`), so there is no `Cache.Get/sys-flows:…` child any more; the `PostCommit.*` job spans are its children, so the interval immediately after `Uow.Commit` is fully owned. |
| `PostCommit.Settle` / `PostCommit.Fault` | `BBT.Workflow.Pipeline` | `span.category=business`, `vnext.transition.key`, `vnext.instance.id`, error status when the mutation fails | The fresh-parent mutation that follows coordination (`TransitionRunner.MutateParentAsync` → `PostCommitParentMutationService.SettleAsync` / `FaultAsync`): a `HandoffToChild` (or a `ContinueParent` with nothing left to continue) settles the parent from an authoritative reload; a post-commit failure carrying a `PostCommitFaultRequest` faults it. Its children are the phase that used to land on the transaction as unrelated siblings after `PostCommit.Coordinate`: `Lock.Acquire/{lockKey}` (`kind=status`), the settlement reload's `Db.SELECT`s (`FindForPostCommitSettlementAsync`, split query: instance + open correlations always, the latest data row only for a sync caller or a fault — see the decision matrix on `PostCommitParentMutationService.NeedsLatestDataForSettle`), `Transition.Settle`, `Uow.Commit`, `Lock.Release/{lockKey}`. The scope reuses the snapshot's definition — no `Cache.Get`. The job handler's final `Db.UPDATE` (`InstanceJobs` mark-as-processed, `TransitionJobHandler` `finally`) is **not** inside it: that write belongs to the job, not to the settlement. Absent at the intermediate levels of a nested forward or start chain, and on a client `sync=true` request whose hop only started or forwarded to a SubFlow, where the awaiting span carries `vnext.settle.skipped=true` instead (`TransitionRunner.IsSettleFreeForwardRelay` / `IsSettleFreeStartSubflowHandoff` / `IsSettleFreeClientHandoff`, [subflow-execution](../architecture/subflow-execution.md)). |
| `StateNotify.Execute` | `BBT.Workflow.BackgroundJobs` | lane tags (`vnext.trace.lane`, `.anchor`, `vnext.hop.predecessor`) + the payload's job tags | The `state.notify` job. Now a **flat-lane item** (`StateNotifyJobHandler` → `WorkflowTraceLane.Reset(payload.TraceRoot, payload.ParentTraceRoot)` + `StartFlatLaneActivity`): parented to the lane anchor beside the transition hops, with the scheduling hop tagged as predecessor. A payload without `TraceRoot` (older build) degrades to the previous continue-the-predecessor parenting. |
| `Function.Execute/{key}` | `BBT.Workflow.Functions` | `vnext.layer=orchestration`, `vnext.domain`, `span.category=business` | Envelope span for one function execution (`FunctionAppService.ExecuteFunctionAsync`), parent to the three phase spans below. Previously the function path produced no phase spans of its own — authorization, request validation, and response building were all unattributable inside the endpoint transaction. |
| `Function.Authorize` | `BBT.Workflow.Functions` | `vnext.layer=orchestration`, `span.category=business` | Wraps `functionAccessPolicy.AuthorizeAsync` — the function's access-policy check, before contract (verb/schema) enforcement. |
| `Function.ValidateRequest` | `BBT.Workflow.Functions` | `vnext.layer=orchestration`, `span.category=business` | Wraps `functionRequestValidationService.ValidateRequestAsync` — verb + input-schema validation; may run schema rule scripts against the lazily-built `ScriptContext`. |
| `Function.BuildResponse` | `BBT.Workflow.Functions` | `vnext.layer=orchestration`, `span.category=business` | Wraps response building — representation building or the function's `IOutputHandler` script. Contains the `Script.Execute` (`vnext.script.kind=functionOutput`) child above when the function declares an output handler. |
| `Instance.EnrichResponse` | `BBT.Workflow.Pipeline` | `vnext.instance.id`, `vnext.flow.key`, `vnext.enrich.source` (`pipeline` \| `reload`), `span.category=business` | Envelope for the sync response projection (`InstanceCommandAppService.EnrichOutputCoreAsync`): reload-or-reuse of the instance, schema field filter, and — only when the workflow has output mapping code and the instance is not a subflow — script context plus workflow output mapping. Its children (`Instance.Query.*`, the schema `Cache.Get`, `ScriptContext.*`) used to land on whatever was ambient — `SubFlow.Start`, `SubFlow.Forward`, the server span — as unrelated siblings. **No `Extension.Process` child since 0.0.93**: the write path stopped evaluating extensions (`extensions` is an always-empty map on the response), which also removed the `vnext.extensions.requested` tag and left output mapping as the only consumer of the script context — hence the gate, so a workflow without an output script builds none. `vnext.enrich.source=reload` is the read-only re-read: on the idempotent start hit (no pipeline ran), on a start or transition whose pipeline instance still read Busy, and on a start or transition the definition forced to sync (`executionType: S`) for a caller that sent `sync=false` — a hop that entered a SubFlow hands back the post-commit settlement's reload, which loads the data row by the caller's mode, so it has none to project (`InstanceCommandAppService.ReusableForResponse`). Since 2026-11-27 the start path carries the run's `PipelineInstance` like the transition path does — for a start that entered a SubFlow that is the settlement's own reload, data included — so a sync start that settles to Active or Completed projects it without a second read. **Absent on runtime-internal child calls**: sub-start and subflow-forward set `SuppressResponseEnrichment` (their responses are read for `IsSuccess`/`Status` only), so a `SubFlow.Start`/`SubFlow.Forward` subtree no longer contains this phase at all. |
| `Extension.Process/{scope}` | `BBT.Workflow.Extensions` | `vnext.flow.key` (workflow key), `vnext.layer=orchestration`, `span.category=business` | Envelope span for one instance-data extension enrichment pass (`InstanceExtensionService.ProcessExtensionsAsync`), named after the `ExtensionScope` being processed. Previously the extension path produced no spans at all — cache reads like `sys-extensions` were orphaned on the root transaction. |
| `Extension.Resolve` | `BBT.Workflow.Extensions` | `vnext.extension.ref.count`, `span.category=business` | Wraps extension component-ref resolution (the parallel cache fetches for the resolved extension references). `vnext.extension.ref.count` records how many references the resolve covered. |

### Activation episode: why the span is synthetic

`Instance.Activation/{key}` answers "how long from the request until the flow was available" — the
one number the trace could not previously give, because the APM transaction (the server span)
closes at the 202 and every later hop starts under an already-ended parent
([Trace Lanes § Async timing shape](trace-lanes.md#async-timing-shape)).

**Why it cannot be a real parent span.** A .NET `Activity`'s span id is minted at `Start()`. A span
that is the real parent of the hops must exist — with a known id — at accept time; a span that
measures the episode must be stopped at the rest point, which is usually reached in **another
process** after a Dapr scheduler round-trip, and sometimes on another replica. No single `Activity`
can be both. So the hops stay parented to the lane anchor exactly as before, and the episode span is
**created at the rest point** with `startTime` = the carried episode start
(`ActivitySource.StartActivity(name, kind, parentContext, tags, links, startTime)`), parented to the
same anchor, so it lands beside the hops and covers all of them. The final `Uow.Commit` span is
attached as an `ActivityLink`, so the durable rest point stays discoverable without linking a job
whose cleanup can outlive availability. The start is a
`DateTimeOffset` carried on `WorkflowTraceLane.Episode` and, across async boundaries, as
`EpisodeStartedAt` / `EpisodeTrigger` / `EpisodeTransitionKey` / `EpisodeTraceRoot` beside `TraceRoot` in every lane
carrier — the full carrier list and the emission rules are in
[Trace Lanes § Activation episode](trace-lanes.md#activation-episode).

**Why kind is `Internal`.** apm-server classifies `Consumer` and `Server` spans as transactions. A
synthetic transaction per episode would inflate the transaction list and skew the latency
distribution alerting reads. `Internal` renders as an ordinary bar in the waterfall; in Elastic the
axis extends to the latest-ending span, so the bar is fully visible even though it outlives the
transaction that parents it.

**Why it is the one explicit-parent span outside the lane helpers.** It must parent to the anchor,
not to whatever is ambient at the rest point. An explicit parent leaves `Activity.Parent` null, so
`Stop()` would replace `Activity.Current` with null for the rest of the caller's frame;
`ActivationActivity.Emit` saves and restores it (`Emit_restores_Activity_Current`). An anchor from
a different trace is never trusted — the span falls back to the ambient parent, the same posture as
`FlatLaneActivity`.

**Two ActivityEvents mark the flip.** `instance.available` on `Transition.Settle` — the exact
instant the Busy→Active CAS succeeded, **pre-commit**; and `instance.available.committed` on the
transaction (job span or server span), added by `TransitionRunner` **after** `Uow.Commit` — the
instant a client polling the state function could first observe Active. Only a flipped CAS produces
either; `vnext.settle.cas` (`flipped` | `lost` | `skipped`) says what the CAS did on every settle.

**Emitted after the commit, once per episode.** The settlement records an `ActivationVerdict` on
`PipelineDirectives.Activation`; the runner emits after the commit. Intermediate hops of a chain
(`chainSettled: false` — a next transition was enqueued), non-owning executions, a lost CAS and a
fresh post-commit parent that is no longer Busy all record **no** verdict, so one episode produces
exactly one span. A parent handing off to a live SubFlow does not emit while it is still Busy; the
child inherits that episode and emits `active` for the leaf. A later child-terminal trigger starts
the resume episode that emits when the parent becomes Active.

**Fleet percentiles come from a metric, not the span.** `WorkflowMetrics.ActivationDurationMs` —
histogram `workflow_activation_duration_ms` on the `BBT.Workflow.Telemetry` meter (registered in
every host's `Telemetry:Metrics:AdditionalMeters`), tagged `vnext.domain`, `vnext.flow.key`,
`vnext.activation.transition.key`, `vnext.activation.outcome`, `vnext.activation.trigger`.
**Partial episodes and clock-skewed episodes are not recorded**, so the histogram only ever holds
genuine trigger-to-rest values; the tags on the span (`vnext.activation.partial`,
`vnext.activation.clock_skew`) are what to alert on for those.

### Reading the `Instance.Query.Prepare` span

**Why it exists.** Live measurement across 300 `Instance.Load` spans found the gap to its
`Db.SELECT` children almost entirely **leading** (mean lead 0.60ms, between-children 0.26ms,
**trail 0.03ms**) — not materialization, not a miscalculation. `Db.SELECT` is EF's
command-level instrumentation (`CommandExecuting`→`CommandExecuted`) and simply does not start
until the command is issued, so everything before the first command — DbContext/connection
acquisition — was invisible. The lead was p50 0.63ms but p90 2.40ms and max 88ms, with the large
values scattered over time rather than clustered at startup, consistent with connection
acquisition under pool pressure — a hypothesis the spans up to this point could not confirm.
`Instance.Query.Prepare` wraps query/include construction (`WithDetailsAsync()`).
`Instance.Query.Execute` begins immediately afterwards and wraps the complete materialization call,
including EF query compilation, lazy connection acquisition, every `Db.SELECT`, and result shaping.

**How to read a measurement once this span is live:**

- **`Instance.Query.Prepare` dominates** → query/include construction is expensive.
- **The leading self-time inside `Instance.Query.Execute` dominates** → EF compilation/setup or
  lazy connection acquisition is expensive; inspect compiled-query usage and Npgsql pool metrics.
- **Its `Db.SELECT` children dominate** → the cost is in PostgreSQL/network execution.
- **The trailing self-time inside `Instance.Query.Execute` dominates** → result materialization and
  EF fix-up/change tracking are expensive.

**Baseline (record here so a future reader can tell whether things moved):** measured 2026-08-28,
300 live `Instance.Load` spans, pre-`Instance.Query.Prepare` — lead p50 **0.63ms**, p90
**2.40ms**, max **88ms**; trail **0.03ms**. Once this span has meaningful production volume, redo
the same percentile breakdown on `Instance.Query.Prepare` itself (not just the residual lead) and
update this baseline with the split.

### A constant that doesn't mean a span

`CacheActivityHelper` also declares `OperationWarmup` and `OperationGenerationSet` string
constants, which are used only as the `operation` label on `ComponentCacheOperationFailed` log
lines. (`OperationGenerationGet` is the exception: `ComponentGenerationProvider` does start a span
with it — see its row above — and marks it `Error` when the read or bootstrap write fails.) The work
they name (warm-resolutions pass, generation get/bump) runs entirely inside an already-open
`Cache.Get`/`Cache.Set`/`Cache.Remove` span, so it is timed as part of that span rather than as a
child. This is intentional (spec §5 item 8: "no new store-level span … double-wrapping is noise"),
not a gap — noted here only so the constant names don't mislead a reader grepping for a
`Cache.Warmup` span that will never appear in a trace.

## Span helpers switched to implicit-parent baggage propagation

`TaskExecutionActivityHelper`, `ScriptActivityHelper`, `InvokerActivityHelper`,
`SubFlowActivityHelper`, `CacheActivityHelper`, and `PipelineStepActivityHelper` all create their
spans with the plain `ActivitySource.StartActivity(name, kind)` overload — no explicit
`parentContext` argument — so `Activity.Parent` stays populated on every span they start, and any
baggage set on an ambient activity is inherited by every helper-created child underneath it. This
covers every span in this document that goes through one of those helpers, including
`Instance.Query.Prepare` and `Discovery.Resolve` (both via `PipelineStepActivityHelper`). A
concrete case this matters for: `TaskInvokeHandler` captures the Execution-side transaction reference, opens `Execution.HandleInvoke`, then applies baggage (`vnext.instance.id`, `correlation.id`, `sub`, `act_sub`) to the captured transaction; because the helper chain stays intact, that baggage is visible on `Invoke.{taskType}/{taskKey}` and `Invoke.Prepare` underneath it without those spans needing to re-read or re-set it. `SpanHelperBaggageTests`
(`test/BBT.Workflow.Application.Tests/Telemetry/SpanHelperBaggageTests.cs`) pins the contract
directly: it starts an ambient activity carrying a baggage item, then asserts each helper's span
has `Parent != null` and inherits the item.

This **supersedes** the defect this page previously called out on the `Instance.Query.Prepare` and
`Discovery.Resolve` rows above: both were flagged as using an explicit-parent overload that sets
`ParentSpanId` but leaves `Parent` null, silently severing the baggage chain. Both now use the
implicit-parent overload — `Instance.Query.Prepare` via `PipelineStepActivityHelper.StartOperationActivity`,
`Discovery.Resolve` via `PipelineStepActivityHelper.ActivitySource.StartActivity` directly (see that
resolver's own XML doc remark) — so that earlier "known defect, out of scope" language no longer
describes either span; readers should treat it as historical, not current.

## Cache span verification (Task 10)

The spec's work area #8 treated the component cache as verify-only: `CacheSet` was expected to
already carry enough of the tree. Verification against `CacheActivityHelper.cs` and `CacheSet.cs`
found:

1. **Gating** — `CacheActivityHelper.StartActivity` returned `null` outright whenever
   `!AetherTracingRuntime.IsVerbose` (line 48, pre-fix), and its `span.category` tag was
   `diagnostic`. Both contradicted the plan's "always-on business span" contract, so cache reads
   were invisible in Business mode exactly like the pre-Task-3 step spans. **Fixed**: the gate was
   removed and the category changed to `business`, following the same precedent
   `PipelineStepActivityHelper` set in Task 3. Span names already had no `[` prefix, so no rename
   was needed.
2. **L1 hit visibility** — `GetResolvedAsync` and `GetFullVersionAsync` call
   `CacheActivityHelper.SetL1Hit(activity, true)` on an L1 hit (`CacheSet.cs:170`, `:324`) — an L1
   hit is a real, tagged span, never suppressed. Passed as-is.
3. **L2 read duration** — when `l1_hit=false`, the L2 (Dapr) read happens via
   `TryGetEnvelopeAsync` → `distributedCache.GetAsync` (`CacheSet.cs:175`), entirely inside the
   `using var activity = CacheActivityHelper.StartActivity(...)` scope that opened before the L1
   check. The `Cache.Get` span's own duration therefore already covers the L2 read; no child span
   or extra wrapping was needed. (Note: `ICacheBackend<T>`/`RuntimeCacheBackend<T>` is the
   **database** fallback used only on a full L1+L2 miss — a third tier, not the L2 Dapr store — and
   is out of this plan's scope; it participates in `Cache.Get`'s duration the same way.)

Only finding 1 required a code change. Tests: see
`test/BBT.Workflow.Application.Tests/Caching/CacheActivityHelperTests.cs`, which pins the always-on
creation rule, the `business` category, and the L1-hit tag — mirroring
`PipelineStepActivityHelperTests`'s pattern.

## AdditionalSources registration rule

**Every new `ActivitySource` must be added to `Telemetry:Tracing:AdditionalSources` in the same
commit that introduces it, in all four hosts' `appsettings.json`** (Orchestration, Execution,
Workers.Inbox, Workers.Outbox — plus `BBT.Workflow.DbMigrator` where applicable). This is not
optional polish: a source that
isn't registered produces spans that Aether's `ActivitySource.StartActivity` still creates
in-process, but the `TracerProvider` never subscribes to them, so they are silently dropped before
export — no error, no warning, just a gap in the trace.

This gap is exactly how the original work-area #1 config fix in the design spec came to exist:
`BBT.Workflow.Tasks`, `BBT.Workflow.SubFlow`, and `BBT.Workflow.BackgroundJobs` had sources emitting
spans well before they were added to `AdditionalSources`. `BBT.Workflow.Pipeline`,
`BBT.Workflow.Scripting`, and `BBT.Workflow.Cache` are registered in all four hosts as of this
plan — check `appsettings.json`'s `Telemetry:Tracing:AdditionalSources` array before assuming a new
source will simply work, and remember to check `vnext-helm-charts` for the corresponding
environment-level values if the host config is templated there.

**`BBT.Workflow.Gateway` joined on 2026-09-13** (`Remote.Send/{clientType}`), registered in all four
hosts in the same commit. Two guards now enforce the rule instead of reviewer memory, and they see
different things:

- `ActivitySourceRegistrationTests` reads all four committed `appsettings.json` files, both
  directions — a declared source missing from a host that can emit it, and a registered entry nothing
  declares. Registration is **per-host, not global**: the Execution host and the workers each cover
  their own family with a wildcard and deliberately omit the others, so that intent lives in the
  Domain as data (`TelemetryConstants.ActivitySources.DeliberatelyUnregistered`). A guard asserting
  "every source in every host" would assert a rule this codebase does not follow and would be
  silenced the first time it fired.
- `ActivitySourceRegistrationCheck` (an `IHostedService` registered by `AddTelemetry`) reads the
  **merged** configuration at startup and warns — never throws — when a source every host must carry
  is absent. This is the only check that can see a deployment: .NET merges configuration arrays by
  **index**, so one `Telemetry__Tracing__AdditionalSources__0` entry in a chart's free-form
  environment block *replaces* the first declared source rather than appending to it. Today that is
  `BBT.Workflow.Pipeline`, and with it every pipeline span and the activation metric — while the
  repository files still look correct.

A third guard pins every ActivitySource **name literal** against the declared set.
`InvokerActivityHelper` and `HttpTaskInvocation` cannot use the constant and that is structural, not
sloppiness: `BBT.Workflow.Execution.Abstractions` has no project references at all and
`BBT.Workflow.Execution` references only it, so neither can reach `TelemetryConstants`. Duplicated
literals are therefore allowed; a literal that has **drifted** is the failure, and it is silent,
because listeners match sources by name.

Three more sources joined the same way in this plan's final task: `BBT.Workflow.Functions`
(`FunctionActivityHelper`), `BBT.Workflow.Extensions` (`ExtensionActivityHelper` — note its C#
namespace is `BBT.Workflow.Extentions`, a pre-existing typo in the codebase; the SOURCE STRING
itself is correctly spelled `BBT.Workflow.Extensions` and that is what appears in
`AdditionalSources`), and `BBT.Workflow.Execution.Invokers` (`InvokerActivityHelper`, see
`Invoke.{taskType}/{taskKey}` / `Invoke.Prepare` above). `Functions` and `Extensions` were added to
all four hosts. `Execution.Invokers` was added explicitly to Orchestration, Workers.Inbox, and
Workers.Outbox; the Execution host does not need it added because its
`BBT.Workflow.Execution*` wildcard entry already matches it. That same wildcard is why
`Execution.HandleInvoke`'s own source (plain `BBT.Workflow.Execution`, declared in
`TaskInvokeHandler`) needs no `AdditionalSources` entry anywhere: it only ever fires on the
Execution host, whose wildcard already covers it.

The rule has a converse. `BBT.Workflow.Instances.Events` (the removed `EventHook.{name}` source) was
**removed** from all four hosts' `AdditionalSources` on 2026-09-02 — a registered source with no
emitter is harmless but misleads the next reader into hunting for spans that cannot appear. The
activation-episode work added **no new source**: `Instance.Activation/{key}`, `Instance.Create`,
`Instance.Timeout.Schedule`, `Instance.Fault`, `Transition.Intake` and `Transition.Enqueue` emit on
`BBT.Workflow.Pipeline`, `BackgroundJob.Arm` on `BBT.Workflow.BackgroundJobs` — both already
registered everywhere. What it did add is a **meter**: `BBT.Workflow.Telemetry` in every host's
`Telemetry:Metrics:AdditionalMeters` (the same same-commit rule applies to meters — an unregistered
meter's instruments are silently never exported).

## Compile-span decision reversal (2026-08-25)

The 2026-08 script-perf work (Katman 0) deliberately chose **not** to add a `Script.Compile` span,
reasoning that the ~300ms cold-compile cost was rare enough to track via the
`ScriptCompileTelemetry` accumulator tags (`vnext.script.compile.count/miss.count/total_ms`,
folded onto the nearest task span) plus a `script.compile` span event, rather than a dedicated
span per compile.

That decision was **reversed on 2026-08-25** as part of this plan: `Script.Compile` now gets a
real span (`ScriptActivityHelper.StartCompileActivity`), covering both plain compiles and
helper-set resolution (`Script.ResolveHelpers`) — the latter being the invisible ~2s cold cost the
script-perf work's own analysis flagged but chose not to instrument with a span. The old
accumulator tags and the `script.compile` event are **kept alongside**, unchanged, for query
compatibility with existing dashboards/alerts built against them.

## Three memo layers on the script path, three ways of reporting a hit

The script path has three caches, and a reader following a trace needs a different signal from
each of them to tell "this work was skipped" from "this work never happened":

| Memo | Miss | Hit |
|---|---|---|
| Compile cache (`ScriptEvaluator`'s type cache) | `Script.Compile/{identity}` span | Same `Script.Compile/{identity}` span, `vnext.script.cache.hit = true` |
| Per-transition `ScriptContext` memo (`TransitionExecutionContext.GetOrBuildScriptContextAsync`) | The `ScriptContext.Build` span tree | No span — `vnext.script.context.memo.hits` incremented on `Activity.Current` (the enclosing span) |
| Per-execution mapping-factory memo (`TaskExecutorBase.GetOrCompileMappingAsync`) | `Script.Compile` span (the engine ran) | No span — `vnext.script.mapping.memo.hits` incremented on `Activity.Current` (the enclosing span) |

The compile cache can afford a span on both branches because it already has one on the miss path,
and tagging it a second way costs nothing extra. The other two only ever had a span for the miss:
before this counter, a hit produced no evidence at all — a trace showing no `ScriptContext.Build`
child and no `Script.Compile` span was ambiguous between "this reused work" and "this work was
never required in the first place."

A span per hit was considered and rejected: a 100-item FanOut batch reusing the same compiled
mapping would add 100 near-instant hit spans to the tree for a fact that a single number already
answers — "how often did we avoid the work?" `Activity.IncrementCounterTag` (see
`BBT.Workflow.Domain/Logging/ActivityCounterExtensions.cs`) sets that number on the span that was
already there, starting at 1 and accumulating on repeat calls within the same span.

## EF Core instrumentation: the worker-poll cost (RESOLVED)

Enabling `AddEntityFrameworkCoreInstrumentation` buys the DB layer inside every pipeline span, and
charges for it outside them. Measured on a local run, 100 **idle** seconds with no traffic, before
the fix below existed:

| | |
|---|---|
| EF spans nested correctly under pipeline spans | all of them, in `vnext-app` |
| EF commands that became their own ROOT transaction | 21 — **entirely** `vnext-inbox-worker` / `vnext-worker-outbox` |
| Idle rate | ~13 root traces/min ≈ **18k/day per pod-set** |

The cause is not health checks. The Inbox and Outbox workers poll their tables on a timer with no
ambient `Activity`, so each poll's `SELECT` starts a trace of its own — a single-span trace that
says a poll happened. In the transaction list these outrank real work by name frequency.

**Resolved** by `IdlePollSpanProcessor` (`src/BBT.Workflow.HttpApi.Shared/Telemetry/`), an
OpenTelemetry `BaseProcessor<Activity>` that clears `ActivityTraceFlags.Recorded` on any span whose
`DisplayName` starts with `Db.` **and** has no parent (`activity.Parent is null &&
activity.ParentSpanId == default`) — the same export-drop technique
`PipelineStepActivityHelper.SetStepOutcome` already uses for no-work pipeline steps: exporters skip
the span, but it stays valid in-process, so nothing downstream misbehaves. It is registered
(`WorkflowApiBaseServiceCollectionExtensions`) only where
`Telemetry:Tracing:DropRootDbSpans` is `true` in that host's config — currently the two worker
`appsettings.json` files (`workers/BBT.Workflow.Workers.Inbox`, `workers/BBT.Workflow.Workers.Outbox`)
— so Orchestration and Execution, which have no idle poll loop, are left untouched. The processor is
a blunt, host-scoped filter by design: it drops every rootless `Db.*` span in a gated host, not just
poll-loop ones, on the reasoning that a rootless DB command in these two hosts is idle noise by
construction once real work roots its own episode (`Outbox.Process`, see
[Related pages](#related-pages) below) rather than running ambient. This fix has since been measured; see [Verification](#verification-2026-08-30-local-stack) for post-cutover results.

The two options this section previously weighed — an `EntityFrameworkInstrumentationOptions.Filter`
skipping commands with no ambient `Activity`, or a collector-side filter by `service.name` + span
name (the pattern already used for Dapr internals, see [Trace Lanes](trace-lanes.md)) — were both
superseded by the processor-level drop above, which needed no exporter-side collector change and no
loss of in-process validity for the span.

## Verification (2026-08-30, local stack)

Acceptance run against the local four-host stack, all apps restarted onto the new build at
**2026-08-30T15:30:14Z** — that instant is the cutover used to split "pre-change" from
"post-cutover" evidence below.

Traffic: the vnext-example Subflow+ChainBusy integration subset (22/22 green) plus a
15-instance/5-concurrency `terminal-relay-load.py` run (15/15 completed; relay gap p50 53.4 ms /
p95 63.6 ms / p99 69.4 ms — all verdicts PASS, unchanged from the pre-change baseline of p99
65.9 ms, i.e. the trace work cost no measurable latency).

All nine acceptance checks passed:

1. **Business-trace purity** — 5 sampled traces containing `TransitionJob.Execute*`: zero
   `Outbox.Process` / `EventBus.PublishEnvelope` / `EventBus.PublishToBroker` /
   `POST internal/outbox-wakeup` / fact `*.Handle` spans leaked into any of them.
2. **`Outbox.Process`** — 328 spans, all trace roots (0 parented), all carrying links.
3. **Fact deliveries** — 327 `Instance*.Handle` spans, all roots, all with links.
4. **Command continuation** — `TransitionContinuationRequested` never fires in the flows
   available to this run (0 occurrences in 24h; the runtime takes the direct Dapr job-payload
   path instead), so continuation was verified on its sibling `ContinueTrace` command,
   `ChildSubflowCancelRequested.Handle`: post-cutover it has a parent and shares its trace with
   the producing app's spans. Recorded here honestly: this check passed via the substitute
   command, not via the originally-named `TransitionContinuationRequested` path, which this run
   had no traffic to exercise. **Closed on 2026-09-15** — see
   [Follow-up verification](#follow-up-verification-2026-09-15-issue-935-outbox-continuation-mode)
   below: the path was exercised directly with `WorkflowExecution:DirectEnqueueContinuations=false`
   and the check passed on the real event, with two defects found and fixed on the way.
5. **Relay same-tree** — 3 sampled relay traces each contain `PostCommit.EventRelay` ×2,
   `SubFlow.Completion` ×2, `SubFlow.Resume` ×2, and zero `*.Handle` spans: the flow's own
   settlement work stayed inside the flow trace while the duplicate backup delivery moved out.
6. **Idle noise** — 2-minute buckets: pre-cutover every bucket had exactly 12 root `Db.*` spans
   per worker (and those were the only worker spans present); post-cutover every bucket has
   **zero** root `Db.*` spans, including during heavy traffic.

   A first idle measurement (11.1 minutes) recorded zero spans from every service, but the worker
   processes' liveness across that specific window was not independently established, so "no spans"
   and "no process" were not distinguishable from that run alone. It was superseded on 2026-08-31
   by a **controlled** measurement: a 5.7-minute window (05:27:22Z–05:33:07Z) with both workers
   returning `health=200` at **both** ends and demonstrably exporting telemetry throughout (28
   outbox-worker and 54 inbox-worker spans in the window, none of them root `Db.*`), compared
   against an equal-length idle window on the previous build (2026-08-30 15:17:00Z–15:22:45Z),
   which produced **69** root `Db.*` spans (36 outbox + 33 inbox). Same duration, workers alive in
   both cases: **69 → 0**.
7. **Wakeup isolation** — 0 `POST internal/outbox-wakeup` spans post-cutover. The Dapr
   **sidecar**'s `pubsub/…aether.outbox.wakeup…` spans still exist (241 of them), but 10/10
   sampled are standalone traces with zero occurrences inside business traces — the documented
   collector-filter knob remains the way to remove them at the source.
**Renderer caveat, added 2026-09-13.** Checks 1-9 below were computed in **OpenObserve**, and check 8
(duration containment) is precisely the property on which OpenObserve and Elastic disagree: Elastic
resolves nesting strictly through `parent.id` and re-parents an orphan to the trace root, while
OpenObserve groups by trace id and is far more forgiving. The section's *shape* — nine mechanically
decidable checks — is worth reusing; its **numbers are not a baseline**, and any future parentage or
containment claim must be re-measured in Elastic. See
[Correlation and Tracing § Verifying against Elastic APM locally](correlation-and-tracing.md).

8. **Duration containment** — the recorded pre-change baseline trace
   (`c4b324894c9f9f8236841b820b09f8e3`, 367 spans) had 14 violations where a child span started
   7–44 ms after its parent had already ended, every one of them event-plumbing (`*.Handle`
   under `Events.PublishDeferred`, `Outbox.Process` under `EventBus.Publish`). After the change:
   0 plumbing violations across 5 business traces and 3 delivery traces. Nine remaining
   "violations" are the deliberate trace-lane flattening (`PostCommit.*` / `TransitionJob.*` /
   `SubFlow.Resume` anchored to their lane anchor rather than nested, see [Trace
   Lanes](trace-lanes.md)) — by design, unchanged by this work, and present in the baseline
   shape too. Noting this explicitly so a future reader does not mistake it for a regression.
   Since 2026-09-02 one more span joins that list on purpose: `Instance.Activation/*` **starts
   before every sibling hop and ends after the last one** — it is backdated to the episode's trigger
   and stopped at the rest point, so it will always "violate" containment against its
   already-closed parent transaction and every hop beside it. That is its definition, not a
   containment violation; exclude the `Instance.Activation/` prefix when re-running this check.
9. **Identity tags** — delivery-trace roots carry `messaging.message.id` and
   `vnext.causation.id` (both the CloudEvent envelope id), `vnext.delivery.role=backup`, domain,
   flow, instance id, and parent/subflow instance ids; `vnext.delivery.attempt` is correctly
   absent when the event's `RearmAttempt` is null.

**Methodology note for future measurers**: in OpenObserve's trace stream, `start_time`/`end_time`
are **nanoseconds** while `duration` is **microseconds** — mixing the two units silently produces
nonsense containment results. This run hit that trap mid-measurement and corrected it; the
corrected containment math (check 8 above) was validated against `end_time`, not the `duration`
field.

## Follow-up verification (2026-09-15, issue #935, outbox continuation mode)

The 2026-08-30 run left three recorded caveats (issue #935): the `vnext.activation.partial` /
`vnext.activation.clock_skew` degradation tags, the cosmetic `PostCommit.*` overlap, and — the open
one — zero traffic through `TransitionContinuationRequested`. Closed as follows, against a scratch
side stack (domain `lab935`, branch binaries, isolated DB, shared infra) running with
`WorkflowExecution:DirectEnqueueContinuations=false` so **every** async continuation took the
outbox → Inbox → `transitions/{key}/enqueue` relay path. Numbers measured in OpenObserve (the
renderer caveat above applies to containment claims only; these are presence/tag/trace-id claims).

- **The path carries the episode.** 7+ `TransitionContinuationRequested.Handle` spans; a sampled
  transition trace contains the full chain in ONE trace id — accept transaction,
  `Transition.Enqueue`, outbox `EventBus.Publish`, `Uow.Commit`, the Inbox handler +
  `Inbox.Forward`, the `/enqueue` relay endpoint, `ScheduleJobAlpha1`, `TransitionJob.Execute/{key}`
  and the covering `Instance.Activation/{key}`. **Zero** `vnext.activation.partial` and **zero**
  `vnext.activation.clock_skew` across all 8 activation spans of the run: every settling hop
  received the carried start through the event.
- **The tags work as designed.** One instance's continuation event sat unconsumed while the Inbox
  sidecar was down; on recovery its activation span honestly reported 235 s trigger→rest — the
  backdated span measuring an outage, exactly its contract. The flags stayed absent because the
  start was carried; they remain reachable only by rolling-deploy carriers and cross-replica clock
  skew, which is what they are for. The `PostCommit.*` overlap caveat had already been closed by the
  un-flatten shipped with #986 (`PostCommit.*` is a real child again — see
  [Trace Lanes § Async timing shape](trace-lanes.md#async-timing-shape)).
- **Defect found: the relay dropped the chain-reserve claim.** The `/enqueue` endpoint's
  event→payload copy omitted `SubflowChainReserved`, so in outbox mode (or the direct-enqueue
  fallback) a forwarded transition on a parent with an active SubFlow reached the leaf without the
  claim its own accept had taken — rejected as Busy (`Instance:100031`). Fixed; the field-by-field
  relay copy (episode fields included) is now pinned by `InstanceControllerEnqueueRelayTests`,
  whose reflection guard fails for the NEXT field added to both carriers but not to the copy.
  Live-proven: parent → active child → async `approve-child` on the parent through the outbox path;
  child completed, parent resumed, zero `Instance:100031`.
- **Defect found: a bare `Instance.Activation/` span.** A subflow-completion resume settles with an
  EMPTY (not null) transition key, which defeated the documented name fallback (settling key, else
  episode key, else `resume`). `ActivationActivity` now normalizes the empty key; the resume settle
  emits `Instance.Activation/{episode key}` (observed live), pinned by
  `ActivationActivityTests.Emit_with_an_empty_settling_key_falls_back_to_the_episode_key_then_resume`.

## Open items on this page's catalogue

Recorded here rather than in a plan, because the next reader of this table is the person who will
notice they are missing.

- **The catalogue is complete.** `Instance.Read.BuildGate` was the last unshipped item and is now
  live. The state/data envelopes and the transaction tags landed once the effective-status-fingerprint
  change reached master (`#983`) and lifted their sequencing condition.
- **Hot path.** The council settled unanimously that the 304 / cache-hit branch of the state and data
  functions adds **zero span documents**: no envelope, no children. The discriminator travels as a
  tag on the transaction, written on **every** branch — writing it only on the fast path would
  reintroduce the two-document-type `OR` the envelope was meant to remove. The binding reason is
  fidelity rather than cost: no sampler is configured in any host, so with untuned OpenTelemetry
  defaults a burst on the highest-QPS route drops spans indiscriminately — including the pipeline
  spans this whole tree exists to protect.
- **All six contested families shipped** — `Auth.FilterTransitions`, `Auth.PreviousUserLookup`, the
  function path's `Schema.Validate`, `View.Resolve`, `Inbox.Forward` and `Event.Intake` — each with
  the question it answers written into its row above. `Event.Intake` was gated on a scenario, because
  `instances/events` had **no integration test at all** and instrumenting a route nothing exercises is
  how a span ships uncertified; the `event-driven-lab` scenario in vnext-example closed that gate.

## Related pages

- [Event Trace Chain](event-trace-chain.md) — historical evidence for the removed
  `EventHook.{name}` model and how it connected to the outbox → pub/sub → inbox handoff. For the
  current model use [Event Publish Modes](event-publish-modes.md). It also records the outbox-side
  trace continuity: `Outbox.Process` now **roots its own trace** and attaches the originating
  transition's context as an `ActivityLink` rather than re-parenting onto it — a deliberate
  linked-root model, not the rejoin this page's evidence was gated on. The Inbox side mirrors this
  split: command events keep re-parenting onto the producer's trace (`EventTraceMode.ContinueTrace`),
  while the seven `Instance*` fact events now root their own delivery trace and link the producer
  instead (`EventTraceMode.IsolatedDelivery`, no cross-trace ActivityLinks). See
  [Event Publish Modes § Observability contract](event-publish-modes.md#observability-contract) for
  the full tag reference.
- [Trace Lanes](trace-lanes.md) — the anchor/predecessor split that keeps chained hops and
  subflow handoffs siblings instead of a deep nest; the parenting model every span in this plan's
  tree relies on.
- [Correlation and Tracing](correlation-and-tracing.md) — gateway trace-continuation
  contract, `X-Request-Id` propagation, task-binding header handling.
- [Component Cache Generation Memo](component-cache-generation-memo.md) — the generation-token
  invalidation model the `Cache.*` spans' `cache.generation` tag reflects.

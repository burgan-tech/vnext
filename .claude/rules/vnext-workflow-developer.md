---
paths:
  - "src/**"
  - "orchestration/**"
  - "execution/**"
  - "workers/**"
  - "modules/**"
  - "tools/**"
  - "test/**"
  - "vnext-meta/**"
  - "**/*.cs"
  - "**/*.csproj"
---

# vNext Workflow Developer — Domain Knowledge (path-scoped: loads with runtime code)

This rule complements the workflow concepts in `AGENTS.md`. It is a quick-reference card for
implementing or reviewing pipeline / transition / subflow code: imperative rules, forbidden moves and
key symbols. The reasons, measurements and incident history behind each rule live in the linked
`Full guide:` pages — read them before changing the behaviour a bullet pins.

## Transition Pipeline Order

| Order | Step | Responsibility |
|-------|------|----------------|
| 5 | HandleCancelPreflightStep | Detect cancel/exit; short-circuit if instance already completed |
| 10 | ForwardToActiveSubflowStep | Queue post-commit forward to active subflow (normally the transition proxy already did); skip epilogue. Does not forward `updateData` or an available parent shared transition. |
| 19 | SetBusyStep | Mirror admission's Busy onto the run's copy; CAS Active→Busy only as a safety net |
| 20 | CreateTransitionRecordStep | Stage the transition record (hop flush inserts it); duplicate key guard |
| 21 | HandleUpdateDataDataOnlyStep | Parent with active SubFlow: persist update data and skip lifecycle/epilogue |
| 25 | ResourceLockStep | Acquire/release/extend resource locks via script |
| 30 | RunOnExecuteTasksStep | Run transition OnExecute tasks |
| 38 | ApplyTimeoutStateStep | Apply timeout target into context before exit |
| 39 | CancelScheduledJobsStep | Cancel scheduled jobs for current state |
| 40 | RunOnExitTasksStep | Run leaving-state OnExit tasks |
| 50 | ChangeStateStep | Change state in memory (hop flush writes it) |
| 60 | RunOnEntryTasksStep | Run target-state OnEntry tasks |
| 65 | RunAgentStep | AiAgent state: run the agent, leave its decision for step 80 (not on updateData) |
| 70 | HandleSubFlowStep | Start subflow correlation; enqueue StartSubflowJob |
| 75 | HandleLongPollTerminationStep | Pause after state entry and arm acknowledgment fallback when configured |
| 79 | ClearBusyOnResumeStep | Clear busy on subflow resume path |
| 80 | RunAutomaticTransitionsStep | Evaluate auto-transition conditions; set NextTransition |
| 90 | ScheduleTransitionsStep | Schedule future transitions — skipped when auto selected a winner |
| 100 | HandleFinishStep | Complete/cancel instance on finish states |
| 109 | VersionRegistryInvalidationStep | `sys-version-registry` instance only: enqueue the target flow's cache-generation bump (post-commit) |
| 110 | FinalizeTransitionStep | Complete transition record in memory; dispose script cache |
| 112 | ResolveAvailableStep | Resolve deferred Active status |

**One flush per hop.** Steps mutate the tracked instance/record and never `UpdateAsync(…, true)` on the
success path; task outputs merge into `Instance.DataBuffer` and journal rows stage on `Instance.TaskJournal`
(shared by snapshots — a branch never touches the DbContext). `IHopCommitter` writes the hop in one
transaction: ONE data version (head checked under the row lock, kept not overwritten), the journal, the
instance and the record (rest point: the guarded Busy release runs first). `updateData` data keeps the short
funnel. **A failed hop is discarded** (`IHopCommitter.DiscardAsync`: change tracker cleared, buffer rolled back,
directives' events/post-commit jobs dropped); the fault writes Faulted + ONE incident + the unfinished record +
the hop's journal rows in its own transaction (`CommitFaultAsync`). A task step never saves; retry re-runs every
task (no skip, no journal probe). A job row is staged, its enqueue deferred past the flush
(`DeferJobArmUntilFlushed`); a SubProcess correlation goes on `HopDataView.RunningHopOf`. Never `autoSave` mid-hop.
Step 39 and the outbox gap: `docs/architecture/workflow-execution-pipeline.md` § Hop flush.

**Epilogue order is Auto → Schedule.** When Auto picked a winner (`Directives.NextTransition` set),
`ScheduleTransitionsStep` arms no timer. Do not reintroduce "arm, then cancel on the next hop".

### StepOutcome Values

- `Continue()` — advance to next step
- `Stop()` — break inner step loop (`StopPipeline = true`)
- `SkipTo(order)` — jump to a specific step (calls `Directives.RequestResumeFrom` + replan)
- `SkipToFinalize()` — shorthand for `SkipTo(LifecycleOrder.Finalize)`
- `With(Action<PipelineDirectives>)` — mutate directives before flow decision

Flow: apply `MutateDirectives` → Stop → break; SkipTo → replan; else continue.

### PipelineExecutionProfile

| Profile | Trigger | Key Exclusions |
|---------|---------|----------------|
| Manual | Manual (0) | None |
| AutoChain | Automatic (1) | Preflight, ForwardSubflow, SetBusy, ApplyTimeoutState (ResourceLock runs) |
| Scheduled | Scheduled (2) | Preflight, ForwardSubflow |
| Event | Event (3) | Preflight, ForwardSubflow |
| ErrorBoundary | Error boundary | Preflight, ForwardSubflow, ResourceLock (Auto and SubFlow are **not** excluded in current code) |

Resolution: `IPipelineProfileResolver.Resolve(workflowContext, transitionContext)` — if
`IsErrorBoundaryTransition` → ErrorBoundary; else by the **workflow context's** `TriggerType` (not
the transition definition's — the two can disagree and the inbound trigger is authoritative).
The plan is built from `ExcludedStepOrders` alone (`TransitionExecutor.BuildExecutionPlan`); the old
"allow subflow" flag was deleted, not given teeth — do not add it back.

### Self-target composition — `updateData` ONLY

- `PipelineExecutionProfile.ForSelfTarget(base)` is composed on top of the base (`Manual+Self`, …)
  when `TransitionExecutionContext.SkipsStateLifecycle()` is true; it adds `AgentRun (65)`, `CancelScheduledJobs (39)`,
  `OnExit (40)`, `OnEntry (60)`, `Schedule (90)` to the exclusions.
- `SkipsStateLifecycle() = IsSelfTargetTransition() && IsUpdateDataTransition()` — only `updateData`.
  Every other `$self` transition (a `$self` **shared transition** above all) runs the FULL lifecycle.
- The `+Self` name is about the target, not the policy; selection lives in `PipelineProfileResolver`.
- Only the authored `$self` counts. Never compare a literal target to the current state — do not
  reintroduce the comparison (it killed the initial state's OnEntry and turned retry into a no-op).
- `ChangeState (50)` must keep running (only step that sets `context.Target`, read by step 80);
  `OnExecute (30)` still runs. A parent with an open SubFlow stops earlier at step 21.
- Full guide: `docs/architecture/workflow-execution-pipeline.md`.

## Instance Repository Include Strategy

- Pipeline steps do NOT call EF `Include` directly — includes are applied at load time:
  `GetActiveAsync` → `GetResultAsync` → `FindByIdentifierAsync` → `EfCoreInstanceRepository.WithDetailsAsync()`
  (`DataList` or latest-only under `WorkflowExecution:LatestOnlyInstanceLoading`, plus
  `Include(ChildCorrelations.Where(!IsCompleted))`, split queries; under latest-only the tracked
  finder joins the ≤1 latest row plus an `EXISTS` for an open correlation, and loads the open correlations
  explicitly only when there is one — one command, two with an open child, no jsonb repeat).
- `GetResultAsync(includeDetails: false)` is lean; history paths use `AsNoTracking` + filtered includes.
- Post-commit settlement (`FindForPostCommitSettlementAsync(id, includeLatestData)`) always loads open
  correlations; add a new `LatestData` reader to `PostCommitParentMutationService.NeedsLatestDataForSettle`,
  never by re-widening the include.
- **Incidents are never included.** Guards read `Instance.HasActiveIncident`; readers call
  `IInstanceRepository.LoadActiveIncidentsAsync` first. Never attach read-back rows to the EF navigation
  (`Instance.AcceptLoadedIncidents` keeps them detached — attaching caused `23505 PK_InstanceIncidents`).
- A task step only records the incident on the aggregate; the hop's flush (continue/reroute) or the fault write
  (abort/unhandled — it moves the failed hop's incident onto the reload) persists it. One failure, one incident.
  Resolve is set-based (`Instance.ResolveOpenIncidents()`), never single-row.
- A script's exception never goes into a new `Error` (`Detail` reaches HTTP bodies; SubFlow mapping errors are the
  old exception): task scripts report through `ScriptDiagnostics.TaskScriptError` (the engine takes the cause),
  pipeline failures set `TransitionExecutionContext.FailureCause`; the incident's `StackTrace` comes from there.
- Retry loads no-tracking (`GetResultAsReadOnlyAsync`) and unfaults with the `TryUnfaultAsync` CAS,
  committed before `ExecuteRetryAsync`. Never mutate an ambient-tracked aggregate and leave the write
  to an inner `RequiresNew` scope (`Instance:100027`).
- A status written in another unit of work is aligned on the run's copy (`AcceptPersistedStatusAsync`); after a
  fault the run's `context.Instance` IS the faulted reload. A caller-requested hop failing in
  `CreateTransitionRecordStep` stages its record first, so the fault writes it unfinished and retry finds it.
- Full guide: `docs/runtime/instance-incident-persistence.md`.

## Long-Polling / State Function

- `FunctionTypeConst.Longpooling`: `GET /functions/state` → `200` | `304`; no server-side hold.
  ETag: fingerprint (head = `Instances.DataSequence`), entity `LatestData?.ETag`. Instance GET 304: `InstanceGetFingerprint`.
- Bump `StateFunctionCache.ResponseShapeVersion` (currently `v16`) in the same commit as any change to
  what the state body carries — otherwise parked pollers keep getting 304.
- Every built-in instance function descends an active subflow; `data` descends only for its ETag and
  `extensions` — its content stays the polled instance's.
- Parent overrides resolve in ONE place per kind and REPLACE (never merge): `IsQueryAllowedAsync`,
  `TransitionAuthorizationManager.EffectiveTransitionGrants`, `GetSubFlowViewWithOverrideAsync`.
- `effectiveStatus` is served CLAMPED via `Instance.GetEffectiveStatus` (`InstanceStatus.IsTerminal`
  on either side ⇒ own `Status`). Never rewrite it as `HasActiveSubFlow ? EffectiveStatus : Status`.
- `Instance.Type` (`R`/`S`/`P`) is write-once and NOT the relationship check; do not unify
  `IsSubFlow`/`IsSubItem`/`parent.*` readers with it. Filter as `instanceType`, never bare `type`.
- `incident` block carries **links, not content** — never put incident fields back in the body.
  Scheduled entries come from `JobType.ScheduledTransition` rows and are outside the fingerprint (#864).
- `interaction.longPoll` admits through `ILongPollInteractionGate` (`roles` OR one `rule`, fail-closed);
  a rule-gated body is never cached. Full guide: `docs/domain/long-poll-termination.md`.
- `interaction` presence: `terminate: true` → only while `IsAwaitingLongPollAck`, with `ack.href`;
  `terminate: false` → whenever in the declaring state, no `ack`, no token. Never gate the
  non-terminating block on the token. Full guide: `docs/domain/long-poll-termination.md`.
- Full guide: `docs/runtime/state-function-cache-and-etag.md`; timeout block, `$timeout` resolution at
  order 20 and `timer.reset` (read nowhere): `docs/runtime/workflow-timeout.md`.

## Field masking (`x-masking` / `x-encryption`)

- Order `x-roles → x-masking → x-encryption` in ONE pass (`SchemaFieldFilterService` →
  `InstanceDataRoleFilter.Apply`), one evaluator. Never add a second masking stage — the data-function
  cache stores the filtered body (generation `v4` + `-nomask` in key AND ETag; token rows never cached).
- Inside array `items` (#1261) a rule key is the array path + field, no position, any depth; tokens are keyed by the
  concrete path (`documents[0].ssn`) and bound to `documents[].ssn` (`InstanceDataPath`). A direct client merge writing an
  array the caller reads incompletely is 400 `Instance:100056` (`SchemaExposurePlan.ObscuresElementsOf`).
- `x-masking.roles` / `x-encryption.roles` are allow-only exemption lists; `deny` is rejected at publish;
  a role-less caller never satisfies a role-bound grant (`IsUnprovableRoleBoundGrant`).
- ONE read path: `IInstanceDataReadService` (GET, list, data function, sync response, Get* tasks). Do not
  call the filter from a surface directly. Get* tasks read as their header set. Transition history bodies are
  plaintext: `CreateHistoryBodyReaderAsync` withholds them when the plan is `Unavailable`, never serves them as stored.
- `InstanceData.Data` is the column as stored (tokens included). Decrypt only via
  `IInstanceDataProtector.UnprotectAsync` / `context.Instance.DecryptAsync`; never reintroduce a plaintext
  member; never write `InstancesData."Data"` outside `InstanceDataWriteService`. Prefix-driven, never schema-driven.
- Per-instance key + salt in `InstanceSecrets`, created only by the write funnel, L1 cache, **never Redis**.
  A sub item hands its parent PLAINTEXT (`ISubItemEventDataResolver`).
- Full guide: `docs/domain/field-masking.md`.

## File storage (`x-storage`)

- A master-schema property (or one array level's `items`) with `x-storage: { binding }` keeps file bytes in a
  Dapr output binding; instance data, records and reads carry a handle (`component/file/name/mimeType/size/eTag/owner`).
  Swap runs after schema validation, before persist/enqueue; a forwarded request is swapped at the leaf; External
  bodies are reference-checked against `LatestData`, Trusted (runtime-produced) ones are not. Codes
  `Instance:100047` (503) / `100048` (400) / `100049` (404). Reads: `functions/file` (`queryRoles` + `x-roles`),
  `internal/file` has no auth; every read is verified against `size`+`eTag` (never serve unverified bytes).
- Swap keeps the node's non-handle members. Every store is its Dapr binding, never a store SDK; reads recover
  chunked frames a Dapr binding wrote. `x-storage.transport` `inline|stream|any` gates `POST …/workflows/{flow}/files`
  (staged, claimed once). Scripts: stream carve-outs + member bans live in `BannedApiAnalyzer` only.
  Full guide: `docs/runtime/file-storage.md`.

## Task / Action History (system functions)

- `functions/tasks` returns the `InstanceTasks` journal; `functions/actions?taskId=` one row's
  `InstanceActions` (`Instance:100039` / `Instance:100038`). Like state: no `queryRoles` read gate.
- **Metadata only.** Never serve `Request`/`Response`/`InvocationResult` payloads; keep the SQL
  projection (`InstanceTaskHistoryRow`), never materialize the entity.
- `InstanceActions` has no writer. Full guide: `docs/runtime/instance-task-and-action-history.md`.

## Well-Known Transitions (`cancel` / `updateData` / `exit`)

- Listed in `availableTransitions` under the **configured key** (never the alias
  `update-parent-data`), `kind` = `cancel` | `updateData` | `exit`; merged from parent into a subflow.
- `ForwardToActiveSubflowStep` (10) never forwards `updateData`; `updateData.target` must be `$self`.
- `roles` are enforced at discovery only, as for every transition type.
- Execution gate: `WellKnownTransitionSpecification` (`Transition:100024`), keyed by
  `Workflow.IsWellKnownTransitionKey` (aliases AND configured custom keys).
- Faulted admits the reserved `cancel` only (`IsCancelKey`): `GetActiveOrFaultedAsync`, then
  `TryUnfaultIntoBusyAsync` after validation; a fault's late cleanup checks `FaultedAt`.
- Full guide: `docs/domain/well-known-transitions.md`.

## `availableIn` (shared + cancel/updateData/exit)

- Shapes: bare state key or `{ state, roles }` (`AvailableInJsonConverter`); a role-less object
  normalizes to a string — do not add an "authored shape" flag.
- Never read `AvailableIn` directly: use `Transition.IsAvailableInState(stateKey)` / `FindAvailableIn(stateKey)`.
- `availableIn` is NOT the gate for a STATE transition: `TransitionAuthorizationManager` asks
  `IsStateScoped(workflow, key)` and requires the key on the CURRENT state.
- Roles compose as AND with `transition.roles`. State function + `authorize` check state+roles,
  execution checks state only — go through `IsTransitionAllowedInStateAsync` /
  `FilterAuthorizedTransitionKeysAsync`, never a third path. `grantsForPrefetchHint` must include per-state grants.
- Full guide: `docs/domain/well-known-transitions.md`, `docs/domain/role-grant-authorization.md`.

## Role Grants (validation + evaluation)

- Forms: static, predefined (`$InstanceStarter`, `$PreviousUser`, `$InstanceBehalfOfStarter`,
  `$PreviousBehalfOfUser`), dynamic (`$user.` / `$userBehalfOf.` / `$role.` + `$.context.<path>`, Ordinal).
  Never re-implement parse rules — use `DynamicRoleGrant.Classify` (shares `TryParse`).
- **One evaluator**: `IRoleGrantEvaluator` via `ITransitionAuthorizationManager.CreateEvaluatorAsync`.
  `authorized = DenyGroupOk AND AllowGroupOk`, deny first; empty set ⇒ allow.
- Grants evaluate three-valued (Kleene): a role-bound leaf is Unknown for a role-less caller, a deny fires on Yes or Unknown, an allow only on Yes; a denied role is not
  bought back by an allowed one. Never loop the caller's roles returning on the first allowed one.
- Every decision point takes the WHOLE role set; `ICallerRoleResolver.SingleRoleOf` is for cache scoping
  (`CallerScopeHash`) only. Never read `currentUser.Roles` directly — use `currentUser.ResolveCallerRoles(headers)`.
- Batch: one evaluator per instance/schema; pass every surface the same `AuthorizationRequestContext`.
- `queryRoles` is ANSWERED (by `authorize?queryRoles=true`), not enforced on read paths (one exception: `functions/file` enforces it — keep that) — do not add
  the gate back. `authorize` decides queryRoles at the deepest active subflow leaf only (no chain AND; a parent restricts via `subFlow.overrides.states.<state>.queryRoles`); a child not created yet (`reason: instance-not-found`) makes the parent the leaf; `?ack=true` is the long-poll ack pre-flight.
- The `queryRoles` gate reads the instance's OWN `CurrentState`, never `EffectiveState`.
- `transition.roles` is not enforced at execution, by design — do not "fix" it. `cancel`/`exit` are
  parent-retained. Under `morph-idm` a non-blank `role` header replaces the service's answer.
- `sub/instances/start` + `instances/{instance}/complete` carry `[SubEndpointGate(op)]` (Off by default); a valid
  `x-vnext-runtime-token` admits before any grant. A runtime caller of them stamps last via `IRuntimeCallerSigner`;
  never forward or log that header. Full guide: `docs/runtime/sub-endpoint-gate.md`.
- Instance-call credential (SubFlow start, SubProcess/Start/DirectTrigger/Get* tasks): the mapping decides, blank included; only an ABSENT credential is filled from the caller. Never read blank as "not set"; never fill from baggage (`HttpTaskInvocation.ResolveInstanceCallCredential`). Full guide: `docs/domain/role-grant-authorization.md#caller-credential-on-instance-calls`.
- `Workflow:HeaderExposure:Deny` (deny only, empty = no change) reduces EXPOSURE only: the transition record, history
  read, `ScriptContext.Headers`, carried headers. Never reduce `TransitionExecutionContext.Headers`; a runtime read from a
  script context uses `GetTransportHeadersAsDictionary`, never the script view. Full guide: `docs/runtime/header-exposure.md`.
- Full guide: `docs/domain/role-grant-authorization.md`, `docs/domain/authorize-function.md`.

## Sync vs Async

- `sync=true` blocks to completion; `sync=false` (default) returns `{ id, status }` for polling.
- A flow/transition `executionType` (`S`/`A`) overrides `sync` (transition > flow > query); never for
  runtime-internal calls (`SuppressResponseEnrichment`). Automatic continuations always run inline, and
  so does a cancel on a Faulted instance — never queue a job for a Faulted instance.
- Runtime-generated child start and descended retry always use `sync=true`; the SubFlow proxy forwards in
  the parent's resolved mode (async stays async), only the legacy forward job uses `sync=true`.
- A sync response never evaluates extensions; `IInstanceExtensionService` stays out of
  `InstanceCommandAppService` — do not reintroduce the pass.
- Full guide: `docs/runtime/execution-type.md`.

### Activation episode (trace)

- Episode = trigger → rest point. One trace + one backdated `Instance.Activation/{key}` span, emitted
  **after** the UoW commit, never at `Transition.Settle`. Kind `Internal`, never `Consumer`.
- A new lane carrier must copy all four: `EpisodeStartedAt` / `EpisodeTrigger` /
  `EpisodeTransitionKey` / `EpisodeTraceRoot` (beside `TraceRoot`), else `vnext.activation.partial=true`.
- Only status owners emit (`OwnsStatus`); a lost CAS yields no verdict; `Instance.Fault` always emits.
  A hop that enqueued a continuation would not emit (`ContinuationEnqueued` → `chainSettled:false`),
  but that branch is unreachable while only `InlineContinuationStrategy` is registered.
- `ActivationActivity` must keep its `Activity.Current` save/restore (`Emit_restores_Activity_Current`).
- Full guide: `docs/runtime/trace-lanes.md` § Activation episode, `docs/runtime/trace-span-tree.md`.

## Locking — one lock, at the status change

- **The Busy flag is the mutex.** Exactly one short lock per request, at admission, on `ctx.LockKey`
  (`vnext:{domain}:{flow}:{id}`): sync admission (`ReserveAsync` / `TakeOverAsync`) or async
  `ITransitionAdmissionService.AcceptAsync`. An inline chain's later hops take no lock (Busy carries the
  ownership); the release is a `WHERE Status = Busy` CAS inside the last hop's flush. Never hold the lock
  across the pipeline body.
- Order: fast-fail Busy check → validation → lock → flip → work → release.
- Never call `ReserveAsync`/`TakeOverAsync`/`Release*` inside
  `AcceptAsync`'s callback — the lock is held and non-reentrant.
- The duplicate-active-job guard lives in that critical section; no partial unique index can replace it.
- cancel/exit/timeout flip Busy at the accept; `updateData` (`Unconditional`) takes NO lock and NO
  duplicate-job guard. Do not bring back `{LockKey}:enqueue` or per-kind lock keys.
- An interaction wait (`State.IsInteractionWait`: Busy subtype + `interaction`) parks Busy with no owner:
  updateData's continuation and the state's firing timer take it over. An armed (not yet due) timer is
  never an owner (`InstanceJob.IsLiveTransitionOwner`). Full guide: `docs/domain/long-poll-termination.md`.
- A parked gate (Busy at a state with unsatisfied autos) is rechecked after commit by whichever writer committed
  second — the parking owner (one data-ETag read) or an updateData whose row-lock write saw another state
  (`ParkedGateRecheck` → `TransitionRunner` → `IParkedGateRecheck`). Takeover only through the continuation
  claim; never add a takeover path that skips it. Full guide: `docs/architecture/workflow-execution-pipeline.md#parked-gate-recheck`.
- Full guide: `docs/runtime/status-locking.md`.

## Multi-domain hosting (`APP_DOMAINS`)

- `APP_DOMAIN` is the primary (names the app-ids); `APP_DOMAINS` adds co-hosted domains, one database.
  `Check`/`IsDomainMatch` mean "hosted here"; `.Domain` is the current `DomainScope`, else the primary.
- Every entry point opens the scope (middleware, publish, job handlers, `RuntimeCacheBackend`, `LocalDomainCall`,
  trigger local path, DbMigrator). A new entry point that reads `.Domain` or touches a schema must open it too.
- Co-hosted calls are in-process. A co-hosted domain's schemas are `<domain>_`-prefixed (`DomainSchemaNameFormatter`);
  single domain and the primary keep the default names — never change that. Open the scope BEFORE `currentSchema.Change`.
- `ConnectionStrings:Domains:<d>` gives a co-hosted domain its own database (default names, own `sys_queues`).
  One unit-of-work root = one database: cross-database local calls go through `CoHostedDatabaseBoundary`.
- Full guide: `docs/runtime/multi-domain-hosting.md`.

## Row Security (`attributes.rowSecurity`)

- A flow with `rowSecurity` is deny by default (no `default`); rules are role-keyed, ORed, ANDed with the caller's filter. Rule set = `GetFlowAsync(domain, workflow, null)` (default version else latest); no `rowSecurity` (or no published definition) reads unfiltered; any other lookup failure fails the read with that error for every flow (tag `denied-flow-load`, warning 20509).
- One compiler: the predicate is ANDed at the repository merge point; GET probes with `id AND predicate` before the ETag. Parameter failures never widen.
- Applied by the public list + single GET endpoints and the GetInstances / GetInstance tasks (same- and cross-domain), via opt-in `ApplyRowSecurity` (`[JsonIgnore]`). GetInstanceData, view resolution, transitions and state/data/view/schema/master/history/`internal/*` read unfiltered — a documented known gap, not a boundary.
- Full guide: `docs/domain/row-security.md`.

## AI Agent state (`stateType: 6`) and MCP task (24)

- `RunAgentStep` (65) leaves `TransitionExecutionContext.AgentDecision`; the Auto step picks the winner. Rule-less automatic transitions of an AiAgent state never fire without an in-hop decision (updateData, resume) — do not let them default. Agent tables are never included by a hot read path. Full guide: `docs/domain/ai-agent-state.md`, `docs/runtime/mcp-task.md`.

## Flow default version

- A flow's `sys-version-registry` pointer caps floating version requests; `sys-*` and full versions bypass it, a bad pointer fails closed. Full guide: `docs/runtime/flow-default-version.md`.

## Status / State / Type Semantics

Enum values (Instance Status, State Types, State Sub Types, Trigger Types): `AGENTS.md` § Status / State / Type Semantics.

## Error Boundary

- Levels Task → State → Global (`CompiledBoundaryChain`); sort `EffectivePriority` ASC → specificity
  DESC → definition order. Actions: `Abort`, `Retry`, `Rollback`, `Ignore`, `Notify`, `Log`.
- `BoundaryOutcomeHandler`: `Log`/`Ignore` → `Continue()`; transition set →
  `RequestNextTransition(key, ErrorBoundary)` + `SkipToFinalize()`; abort without transition → Fail → fault.
- A task-level `Retry` re-invokes the task inside the hop (engine retry policy); the instance-level
  `POST …/retry` of a Faulted instance re-runs the WHOLE faulted hop, every task, from the last committed state.
- Only `abort` and unhandled failures discard the hop; `ignore` / `log` / a successful task `retry` / a reroute
  complete it. A faulted instance rests at the SOURCE state with the pre-hop data (an OnEntry failure no longer
  leaves it in the target); reads are then authorized by the source state's `queryRoles`; a `history: none` start-hop
  fault keeps no start body; a flow needing a failed task's output must handle the failure. Before/after for each:
  `docs/architecture/workflow-execution-pipeline.md` § What a fault leaves.
- Error-boundary transitions set `IsErrorBoundaryTransition = true`. Profile exclusions: see the table above.

## SubFlow Lifecycle

- **A state starts a SubFlow, only a SubFlow:** `state.subFlow.type` must be `S`
  (`WorkflowValidator.ValidateStateSubFlowType`). A `P` is started only by `SubProcessTask` (`TaskType.SubProcess = 14`).
- `Instance.HasActiveSubFlow`, `Instance.Subflow`, `Instance.AddCorrelation` and
  `HasActiveCorrelationForSameState` read `S` only — correct, not narrow; do not widen them to `P`.
- `S`: completion → output mapping → `ResumePipelineAsync` from `ClearBusyOnResumeStep` (79).
  `P`: correlation complete, no parent resume. On resume failure the correlation is reverted in a new UoW.
- `P` row missing + pending record (TTL-only, no cleanup) → 503 redelivery, else drop:
  `docs/architecture/subflow-execution.md#subprocess-pending-correlation`. A same-process `P` child finishing inside
  its start: the receiver stores the terminal on the running hop's record (`HopDataView.ExpectChild`, only children THIS
  hop starts — a DB-loaded correlation always takes the DB path) and the hop creates the correlation closed. `P` never
  publishes `sub:state-changed`. `docs/architecture/subflow-execution.md#subprocess-child-that-finishes-inside-its-start`.
- Runtime child start and descended retry force `sync=true` (the proxy forward uses the parent's mode, § Sync vs Async); all set `SuppressResponseEnrichment` (identity-only answer) —
  never read attributes off a sub-start or forward response. A sync one still carries
  `currentState`/`effectiveState`, copied from the pipeline's instance — never a reload (`docs/runtime/execution-type.md`).
- Completion window: child terminal while parent correlation open ⇒ state function shows parent transitions.
- Terminal events carry the settling request's headers (deny floor, `ApplyToResume` default on):
  `docs/runtime/event-publish-modes.md#carried-headers-on-sub-item-terminal-events`.
- Full guide: `docs/architecture/subflow-execution.md`.
- **Initial state is optional:** with none declared the instance is born in the implicit `$start` state and
  `startTransition.target` (mandatory, a declared state key) decides the entry; see
  `docs/domain/well-known-transitions.md#well-known-state-keys`.

### Parent overrides are resolved child-side

- Stamps `subflow.state_role_overrides` / `subflow.transition_role_overrides`, parsed only by `SubFlowOverrideStamp`.
- Long-poll: always `Instance.ResolveEffectiveLongPoll(state)`, never `State.LongPoll*`. Views:
  `Instance.ResolveViewOverride`, keyed by `CurrentState`, rules never overridden.
- Legacy `overrides.views` / `viewOverrides` is parent-side and deprecated; mixing with scoped views is an error.
- Full guide: `docs/domain/subflow-overrides.md`.

### `sub:state-changed` and `SubflowStateService`

- `Instance.ChangeState` only ARMS the event; `Instance.PublishPendingSubStateChange()` publishes it
  once per episode at the rest point. Excluded: open SubFlow correlation, `Faulted`, and a terminal
  `Completed` one (finish/cancel/exit) — not raised; the terminal event owns it. Keep the receiver
  guards (`SubStateTerminalStatus`: relay skips, receiver drops) for older publishers mid-deploy
  (`docs/runtime/event-publish-modes.md#substate-changed-is-emitted-once-per-activation-episode`).
- Never remove the explicit flush at creation in `InstanceCommandAppService` — it is the parent's only
  notification when the start transition targets the initial state.
- `PrepareInstanceAsync` commits the creation (row, initial data, that flush) only on success and rolls it
  back otherwise; never commit a failed result. Full guide: `docs/architecture/subflow-execution.md`.
- `SubflowStateService` takes the per-sub-item lock; equal `ChangedAt` is re-applied, only older rejected.
- Never add a correlation-first CAS before the parent load — write order stays P → C (40P01 otherwise).
- Full guide: `docs/runtime/event-publish-modes.md`.

### SubFlow transition proxy

- A forwardable key (`Normal`, active `S` SubFlow, not an available parent shared transition) is proxied
  by `SubflowProxyService` before the parent pipeline: no parent lock, Busy or job; the leaf admits it.
  Never reserve the chain on an accept again.
- Async pre-stamps the parent `EffectiveStatus` and reverts by CAS on failure; `ChainReserved` from older
  parents stays accepted (not proxied) — deprecation `subflow-chain-reserve-claim`.
- Full guide: `docs/architecture/subflow-transition-proxy.md` (old reserve: `subflow-chain-reserve.md`, LEGACY).

## Instance Data

- Immutable, SemVer-versioned: task results → Patch, schema additions → Minor, breaking → Major.
- Full-merge model: each version = full state + delta. `LatestData` = current; `DataList` = history.
- Queryable via filters on instance columns and `attributes.*` JSON paths.
- `Instances.Data{Major,Minor,Patch,Sequence}` = the `IsLatest` row, written only in the data INSERT's statement,
  never by EF; fingerprints read them, never join `InstancesData`. `docs/domain/instance-data-merge-concept.md`.
- One version per hop: a hop's appends merge in `InstanceDataBuffer` (outside the EF navigation) and its
  flush writes one row (ONE bump of the head by the strongest strategy, no gaps). Visible to others only after commit.
- `attributes.history: none` (one-shot flow): no `InstanceTransitions`/`InstanceTasks`; the buffer spans the
  stage's inline hops and is written once at Finish, SubFlow handoff, rest or fault; a
  non-Finish rest faults (`Instance:100046`); a `none` parent needs `none` S children (`Instance:100044`);
  `/retry` → 409. Full guide: `docs/runtime/history-mode.md`.
- `Instances.ModifiedAt`: never rely on Aether's audit interceptor (null-only), nor on `OwnsStatus`. Stamp on a write the
  hop makes (`Instance.ChangeState` when it moves, else `DeferModifiedAtStamp` → `TransitionSettlement`; `Complete/Cancel/Fault`;
  updateData via `AppendAsync(touchInstance)`); a new `ExecuteUpdate` on `Instances` must set it. Full guide: `docs/runtime/instance-filtering-and-queries.md`.

## Related Instance Access (scripts)

- `context.Related` (`IRelatedInstanceAccessor`) — one hop: `HasParent`, `ParentAsync()`,
  `SubAsync(key)` / `SubsAsync(key?)` / `SubKeysAsync()`; key = `InstanceCorrelation.SubFlowName`.
- `IsCompleted` (instance `C`) ≠ `CorrelationCompleted` (relationship closed) — don't conflate.
- Reads are system-identity and unfiltered (no `x-roles`) — document every copy into instance data.
- Failure → `RelatedInstanceAccessException`; cap `Workflow:Scripting:RelatedAccess:MaxResolutionsPerContext`.
- Full guide: `docs/runtime/script-related-instance-access.md`.

## View Selection

- `views[]` on states/transitions, first matching `IConditionMapping` rule wins; last rule-less entry
  is the fallback. `loadData: true` → instance data loaded with the view.
- Transition `schemas[]` (rule-based, wins over `schema`): first match wins, declared but no match → 400 `Transition:100025`, none declared → accept — [function-contract-resolution § Transitions](../../docs/runtime/function-contract-resolution.md#transitions).
- `context.Caller` (resolved caller roles): selection rules, plus auto rules / timer scripts on caller-driven hops and SubFlow output mappings (child settler); never script task mappings or System hops (declarative task mappings have their own `user` variable — `docs/runtime/declarative-task-mappings.md`). Provider failure: selection 503 / step fails / completion redelivered (`Authorization:110006`), never a fallback — `docs/runtime/script-caller-roles.md`.

## TransitionExecutionContext

- Built by `TransitionContextFactory` (workflow from `IComponentCacheStore`, instance from `GetActiveAsync`).
- Inline hops reuse via `CreateFromPreloaded(previous.Workflow, previous.Instance)`; never carry a
  tracked instance across post-commit, subflow callback or retry boundaries. Exceptions (attached Unchanged,
  `TryAttachHandedOverAsync`, used once): a start takes the instance it created (async accept: no job probe);
  a transition's execution takes its intake's read (`IntakeInstance`; terminal → loaded).
- `Cache` is cleared at Finalize; `Directives` accumulate mutations; payload overlays `input.Data?.Attributes`.
- Full guide: `docs/architecture/inline-chain-context-reuse.md`.

## Events & Instance Filtering (quick reference)

- Event delivery returns a Dapr pub/sub body (`EventDeliveryResponse`), never an instance DTO:
  `SUCCESS`, or `DROP` + `EventDeliveryDropped` for permanently unprocessable; transient ⇒ non-2xx.
  Full guide: `docs/domain/event-driven-workflows.md`.
- Author queries with fluent `InstanceQuery`, never hand-concatenated GraphQL JSON; prefer
  `GetInstancesTask.SetFilterSpec(...)`. Full guide: `docs/runtime/instance-filtering-and-queries.md`.

## vnext-meta Package

- `@burgan-tech/vnext-meta` (`vnext-meta/`): offline, machine-readable runtime metadata —
  version-manifest, features, deprecations, migrations, known-issues, component-registry,
  performance-profiles, security-policy.
- Consumers: Forge Studio, vnext-template CLI (`npm run validate`), domain-package CI.
- Package version equals runtime `<Version>` in `common.props`; published by the `publish-npm` job.

# History Mode (`attributes.history`)

## Purpose

A flow that runs very often and is never looked at afterwards (a lookup, an introspection, a quote)
paid the same storage cost as a long-lived business process: an `InstancesData` row per append, an
`InstanceTransitions` row per transition and `InstanceTasks` journal rows, with no retention.
`attributes.history: "none"` (vnext#1006) marks such a flow as **one-shot**: it stays a state machine
(states, transitions, correlation, a queryable instance), but writes no transition or task history
and a single data row.

```json
{
  "key": "payments-quote",
  "attributes": {
    "type": "F",
    "history": "none",
    "states": []
  }
}
```

`history` is `none` or `full`; omitted means `full`. It sits at the root of `attributes` (beside
`type` and `executionType`), never under `config`. Rollback is removing the field — no migration.

## Boundaries

- Only the flow's own definition is validated at publish. SubFlow children are checked when they start.
- The instance row, incidents, jobs and correlations are written as for any flow.
- `history: none` is a property of the definition: each instance follows its own flow's mode.

## Publish rules

When `history` is `none` the flow must start, run only automatic transitions and always finish.
`WorkflowValidator.ValidateHistoryNone` rejects (as **errors**, never warnings):

| Rule | Also in vnext-schema |
|------|----------------------|
| At least one Finish state | yes |
| Every state transition is Automatic (`triggerType: 1`) | yes |
| Every non-Finish state, SubFlow states included, has at least one transition (several automatic transitions are fine; a `triggerKind: 10` default is not required) | yes |
| No `sharedTransitions`, `cancel`, `exit`, `updateData` | yes |
| No workflow `timeout`, no `subFlow.overrides.timeout` | yes |
| No `interaction.longPoll`, no Wizard state, no Suspended / Busy / Human subtype | yes |
| Every state can reach a Finish state (no cycle, no `$self`-only loop, no dead end) | runtime only |

`startTransition` stays manual, and a workflow-level `event` start, SubFlow states and SubProcess
tasks are allowed. An unknown `history` value fails deserialization and is a publish error. An older
runtime or schema ignores the field silently (attributes are open, unknown members are dropped) — ship
the schema and runtime together.

## SubFlow rule

A `none` parent requires a `none` SubFlow (`S`) child. `SubflowStarter` stamps
`parent.history = none` on the child's start metadata (only for `none` parents); the child's
`InstanceCommandAppService.StartAsync` checks it right after loading its definition, before anything
is persisted, and fails with `Instance:100044` (400) when its own definition is not `none`. The parent
then faults through the existing post-commit coordination path, with an incident. The stamp travels in
`ExtraProperties`, so the rule holds across domains; the public start endpoint does not accept it.
SubProcess (`P`) children are exempt, and a `none` child under a `full` parent is allowed.

## Persistence

**`InstanceTransitions` / `InstanceTasks` are never written.** `CreateTransitionRecordStep` keeps the
record in memory (scripts still read `CurrentTransition`)
and only saves the instance's own fields; `FinalizeTransitionStep` skips the record update (incidents
are still resolved); `TaskExecutionEngine` uses no persistence strategy.

**`InstancesData` is buffered for the whole stage.** Every transition hop buffers its data appends in
an `InstanceDataBuffer` and its flush (`IHopCommitter`) writes them as one row
([Hop flush](../architecture/workflow-execution-pipeline.md#hop-flush)). A `none` stage differs in one
point: its inline hops keep the buffer (`CommitAsync(continuesInline: true)` writes no data for a
`none` flow), so the stage writes its data **once**. The pending row is the aggregate's `LatestData` but
never enters the EF `DataList` navigation, and every snapshot (script context, parallel branches) shares
the same buffer. The start path writes no initial row; the start transition maps the payload again in
the pipeline. `updateData` of a `none` instance is buffered too.

The flush writes the **accumulated delta** onto the persisted head as one row (encryption, hashing
and validation as for a direct append; the version is one bump of that head by the strongest accepted
strategy — no gaps, as for every hop).
Write points — each is the hop flush that ends the stage, in the same transaction as the instance row:

| Point | Flush | Notes |
|-------|-------|-------|
| Finish | rest (`CommitAtRestAsync`) | Completed never commits without its data |
| SubFlow handoff | handoff (`CommitAsync`) | Written with the correlation, before `StartSubflowJob`: the child's input mapping, the output mapping and the resume read the parent from the database |
| Rest with an open SubFlow / under a non-owner | rest (`CommitAtRestAsync`) | |
| In-pipeline fault | the fault's own transaction (`CommitFaultAsync`) | The failed hop is discarded: the fault writes the data of the stage's **completed** hops (each inline hop checkpoints the buffer), never the failed hop's own appends, together with the Faulted instance. A non-Finish rest is a completed hop: it is flushed first, then faulted |

Row count: one per instance without SubFlow; with N SubFlow states visited, at most `1 + 2·N` (the
handoff write plus the SubFlow output-mapping append, which runs on a reloaded parent and stays a
direct append). Duplicate content still dedups.

**A stage that rests at a non-Finish state is a fault.** When a `none` stage comes to rest without
completing — for example every automatic rule evaluated false — the instance is faulted with incident
`Instance:100046` (`HistoryNoneNotTerminal`) and its buffer written. A rest with an open SubFlow (the
handoff) or under a non-owner only writes the buffer. Chain-depth, continuation and next-hop validation
failures, which otherwise return the error without faulting, also fault a `none` instance.

## HTTP surface

| Endpoint | Behaviour for a `none` instance |
|----------|---------------------------------|
| `POST …/instances/{instance}/retry` | `409` `Instance:100045`, before any branch runs |
| `GET …/instances/{instance}/transitions` | `200` with an empty list |
| `GET …/functions/tasks` | `200` with an empty list |
| `GET …/functions/actions?taskId=` | `200` with an empty list (not `404`) |
| transition / state metrics | empty |

While a `none` instance runs it has no data row: GET instance / data / state answer with null data,
and attribute filters (inner join on `InstancesData`) do not find it.

## Failure modes (accepted)

- Post-commit faults, job timeouts and process crashes run in a fresh scope after the in-memory data
  is gone: the instance faults with an incident but without the data since the last flush.
- A fault in the **start hop** keeps no data: the start body is that hop's own append and is discarded, and a
  `none` instance writes no initial row at creation. Before (up to the single-commit hop), the failed hop's flush
  wrote it, so the Faulted instance carried the start body. A fault in a later inline hop keeps the data of the
  stage's completed hops. See [What a fault leaves](../architecture/workflow-execution-pipeline.md#what-a-fault-leaves--observable-consequences).
- Retry is not available (`409`): the flow writes no transition record, and retry re-runs the open record of
  the faulted hop.
- `$PreviousUser` / `$PreviousBehalfOfUser` grants never resolve (no transition history).
- `x-encryption` fields are sealed at flush; during the run scripts see newly written values in
  plaintext, and `DecryptAsync` returns null for them (true of every hop's buffered data).

## Observability

Logs: `SubFlowChildHistoryNotSuppressed` (20475), `InstanceRetryRejectedHistoryNone` (20476),
`InstanceDataBuffered` (20477, Debug), `InstanceDataBufferFlushed` (20478),
`InstanceDataBufferDrift` (20479, the persisted head moved under the buffer), `HistoryNoneStageFaulted`
(20481); 20480 is retired. The write is an ordinary `Instance.AppendData` span under `Hop.Flush`.

## Change safety

- Keep the buffer outside the EF navigation: a tracked `UpdateAsync` would insert it early, a detached
  `Attach` would mark it Unchanged.
- The flush takes the written row into the aggregate only after its transaction committed
  (`AcceptBufferWriteAsync`): a flush that rolls back keeps the buffer, and the next flush writes it.
- The flush relies on the merge being associative (`InstanceDataWriteServiceBufferTests`).

## References

- `src/BBT.Workflow.Domain/Definitions/HistoryMode.cs`, `Workflow.SuppressesHistory`
- `src/BBT.Workflow.Domain/Definitions/Validators/WorkflowValidator.cs` (`ValidateHistoryNone`)
- `src/BBT.Workflow.Domain/Instances/InstanceDataBuffer.cs`
- `src/BBT.Workflow.Infrastructure/Data/InstanceDataWriteService.cs` (`AppendBufferedAsync`, `WriteBufferAsync`)
- `src/BBT.Workflow.Infrastructure/Data/HopCommitter.cs`
- `src/BBT.Workflow.Application/Execution/Transitions/Pipeline/TransitionPipeline.cs` (`SettleHistoryNoneStageAsync`)
- [Instance Data Merge Concept](../domain/instance-data-merge-concept.md),
  [Instance Task and Action History](instance-task-and-action-history.md)

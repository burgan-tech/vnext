# Transient Input (`transientInput`)

A transition can declare request-body fields that are **used once and never stored**: a password, an OTP, a PIN or a
card security code that a mapping or a task needs for one call and that must not end up in instance data, transition
history, the task journal, incidents, jobs, the outbox, Redis, logs or spans. Issue vnext#1237 (requested by
vnext-client-sdk-core#124); decision: Agent Council session `2026-12-03-sensitive-transition-input`.

It is a separate guarantee from field encryption: `x-encryption: encrypt` protects a field that **is** stored;
`transientInput` keeps a field from being stored at all. Side by side: [Field Masking and Encryption § Transient input
is not stored](../domain/field-masking.md#transient-input-is-not-stored).

## Declaring it

```json
{
  "key": "login",
  "target": "authenticated",
  "triggerType": 0,
  "versionStrategy": "Patch",
  "executionType": "S",
  "schema": { "key": "login-input", "domain": "core", "flow": "sys-schemas", "version": "1.0.0" },
  "transientInput": ["password", "device.pin"],
  "mapping": { "location": "./src/LoginMapping.csx", "code": "<base64>" },
  "onExecutionTasks": [ { "order": 1, "task": { "key": "verify-password", "...": "..." }, "mapping": { "...": "..." } } ]
}
```

`transientInput` is a list of object paths into the request's `attributes` (dot-separated member names, no array
positions). Publish (`WorkflowValidator.ValidateTransientInput`) refuses the definition unless:

| Rule | Why |
|---|---|
| Declared on a **manual** transition (`triggerType` 0, a state or shared transition) or on the **start** transition | Automatic, scheduled and event transitions have no client body. |
| Not on the reserved `cancel` / `updateData` / `exit` transitions | `updateData` merges its body into instance data by design; the others are not for one-time secrets. |
| `executionType: "S"` **on the transition itself** | A queued request is stored with its body (job payload, outbox fallback). A flow-level `S` is not enough. |
| A `schema` (or `schemas`) | The fields are validated with the whole body before they are taken out. |
| Valid, distinct paths, none inside another | Paths are compared ignoring case; `a` and `a.b` together are refused — a declared field is one string. |

A path names a **string** member. Array positions (`items[0].pin`), wildcards and empty segments are refused.

## What happens to a request

The transition intake (`TransitionValidationService`, `TransientInputAdmission`) runs, in this order:

1. **Shape check, before the schema.** Each declared member, when present, must be a JSON string, sent once, spelled
   exactly as declared, and not inside an array. Otherwise the request is refused with **400** — before any schema runs,
   so no schema message can quote the value:
   - `Transition:100026` — the value is not a string (`null` counts as absent);
   - `Transition:100027` — the member is spelled differently (case only), repeated, or reached through an array.
2. **Transition schema** validates the whole body, the declared fields included.
3. **Extraction.** The values move into the hop's in-memory holder and leave every copy of the request the runtime
   keeps: the hop's payload, the expression variable `input`, the sync response's `input` block, and the raw request body
   (`context.RawBody`) — the raw body only for a client's request, never for a payload the runtime produced (a sub-instance
   start, a trigger task), whose raw body belongs to an outer request.
4. Everything after it — the state-machine policy, the master-schema preview, the x-storage swap, the transition record,
   the instance-data append — sees the payload **without** the fields.

A request that does not carry a declared field passes unchanged; the hop still runs as a declaring hop (empty holder).

## Who can read the values

Only two places, in the hop that admitted them:

- the transition's own **data mapping** (`ITransitionMapping`), and
- the **input mapping** of each of that transition's `onExecutionTasks` (`IMapping.InputHandler`), which builds the
  task's request.

```csharp
public class LoginMapping : ScriptBase, ITransitionMapping
{
    public Task<dynamic> Handler(ScriptContext context)
    {
        // Never copy the value into what the mapping returns: that becomes instance data.
        var supplied = context.TransientInput.GetString("password");
        return Task.FromResult<dynamic>(new { passwordSupplied = supplied is not null });
    }
}

public class VerifyPasswordMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var http = (HttpTask)task;
        http.SetBody(new { user = context.Body?.userName, password = context.TransientInput.GetString("password") });
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse { Data = new { verified = context.Body?.data?.verified } });
}
```

`context.TransientInput` is never null: outside those two places it is an empty holder. It offers `GetString(path)`,
`TryGetString(path, out value)`, `Has(path)`, `Paths` and `Count`; it renders as `[transient input: n field(s)]` and
refuses JSON serialization, so logging or serializing the holder itself exposes nothing. The values are dropped when the
hop ends, or when the request is refused before its hop runs.

Nothing else can read them: output mappings, onEntry/onExit tasks, conditions, timers, views, extensions, functions,
SubFlow input mappings and **chained automatic hops** (a new hop, a new context). **Declarative mappings** have no
`transientInput` variable in this release — a transition that needs the value in a declarative block cannot use it yet.

## The guarantee

What the runtime promises, and what it does not:

| Tier | Scope | How |
|---|---|---|
| **Storage** | `InstancesData`, `InstanceTransitions` (body), `InstanceTasks`, `InstanceIncidents`, `InstanceJobs`, the outbox, `sys_queues`, Redis | The fields are taken out before the record and the append; the record body simply omits them (no marker). The journal rows of the declaring hop's `onExecutionTasks` keep their metadata (task, status, duration, error code) and store `{"withheld":"transientInput"}` for the request's mapping result, the invocation result and the response; a task without an output mapping does **not** merge its response into instance data. Never asynchronous (below), so no job or outbox payload carries the request. |
| **Runtime diagnostics** | Logs and spans the runtime writes in the declaring hop, in the orchestration host and the Execution host | Free error text is withheld where it is produced (`[withheld: transient input hop]`); exceptions are replaced by a stand-in that keeps types and stack frames; a task URL is reduced to scheme and authority. No value matching anywhere. Inventory below. |
| **Memory** | The holder | Non-serializable, `[JsonIgnore]` on every carrier, a reflection test pins the carrier list, dropped at the end of the hop. |

**Not covered** (each is the author's or the operator's responsibility):

- **Request headers.** Use [Header Exposure](header-exposure.md) (`Workflow:HeaderExposure:Deny`) for header secrets.
- **What a mapping or task does with the value**: a mapping that returns it (it becomes instance data), a script's own
  `LogInformation(...)`, a task that sends it downstream, an output mapping that copies an echoed response.
- **Systems the value travels to or through**: the downstream service, TLS termination, the gateway, the Dapr sidecar.
- **Aether HTTP body logging** (`Telemetry:Logging:Body:EnableRequestBody` / `EnableResponseBody`): it logs the request
  before the runtime sees it. The orchestration host warns once at startup when it is on (EventId 10284).
- **Older or rolled-back runtimes**: a runtime that predates the field ignores it and stores the value like any other
  (known issue `transient-input-ignored-by-older-runtime`). Do not send transient values to a domain until every host
  runs a version that honours them.
- Memory dumps of a running host.

## Never asynchronous

- Publish requires `executionType: "S"` on the declaring transition.
- The intake runs a declaring transition **synchronously** whatever the caller's `sync` says, whatever the flow's
  `executionType`, and also when a parent relays it to its active SubFlow (the parent decides the mode from its own
  definition, which does not know the child's transition) or when the definition was published before the rule existed.
  The response follows what ran ([Execution Type](execution-type.md#response-shape-follows-the-effective-mode)): a caller
  that sent `sync=false` gets **`200` with the full instance, not `202 { id, status }`** — a client that polls only after
  a `202` must accept a `200` here. A request a parent relays to its active SubFlow keeps the parent's answer (`202` when
  the parent resolved async), although the child ran it synchronously.
- A **retry** of a declaring hop and a **start** whose start transition declares it run synchronously too.
- Backstop: if a declaring transition still reaches the asynchronous accept, it is refused with **400
  `Transition:100028`** before anything is queued.

The decision looks the transition up as the pipeline will run it — the instance's current state first — so a key
declared on several states is judged by the one that runs.

## Error text in a declaring hop

A mapping or task of the hop can read the values, so any text it produces may contain one. Rather than searching text
for values (which would reveal short values by position and miss transformed copies), the runtime withholds it where it
is produced, inside an ambient scope (`TransientInputDiagnostics`) the pipeline opens for the declaring hop and closes
before the next hop. What stays is enough to locate a failure: error codes, exception types, stack frames, task keys,
status codes.

| Origin | Treatment | Pinned by (unit tests) |
|---|---|---|
| Transition mapping failure (`TransitionDataMapper`) | Error message withheld; the exception handed on (incident stack, log) is a stand-in. | `TransitionDataMapperTransientInputTests` |
| Task input/output mapping failure, script task failure (all reported through `ScriptDiagnostics.TaskScriptError`) | Message withheld; `FailureCause` is a stand-in. | `TransientInputRuntimeTests` (the funnel); end to end: vnext-example `TransientInputLab` (an input mapping that throws with the value) |
| Task error and normalized error (`ExecutionErrorFactory`) | `ErrorMessage`, `NormalizedError.Message` and stack trace withheld. | `TransientInputRuntimeTests`, `TaskExecutionEngineTransientInputTests` |
| Task journal (`TaskExecutionEngine`) | Payloads replaced by `{"withheld":"transientInput"}`; error text withheld. | `TaskExecutionEngineTransientInputTests` |
| Incidents (`InstanceIncidentFactory`) | `Message` withheld; `StackTrace` keeps types and frames. | `TransientInputDiagnosticsTests`, `TransitionPipelineTransientInputTests` |
| Span status and events (`ActivityExtensions`, `TaskExecutionActivityHelper`, `task.failed` / `task.retry`, trigger tasks) | Status description and `error.message` withheld; the recorded exception is a stand-in. | `TransientInputDiagnosticsTests`, `TransientInputRuntimeTests` |
| Task executor and local invoker logs (envelope, invocation, local/remote trigger, correlation, notification, fan-out, cache-aside, MCP, Python, script compile) | The error argument withheld; a task URL reduced to scheme and authority. | `TransientInputErrorOriginTests` (HTTP executor, GetInstances trigger executor, local HTTP invoker — one per family; the other call sites wrap the same argument the same way) |
| Pipeline logs and errors (`InstanceFaultedDueToPipelineError`, unhandled step and pipeline exceptions) | Message withheld (the error a refused hop returns, too); exception is a stand-in. | `TransitionPipelineTransientInputTests` |
| Script-originated logs in the hop (auto-transition rules, resource-lock key script, declarative and expression evaluators, sandbox violations, related-instance lookups, rule-based schema selection) | The reason argument withheld. | `TransientInputErrorOriginTests` (expression evaluator), `TransitionSchemaResolverTransientInputTests` |
| **Execution host** (default task invocation is Remote) | The invoke request carries `WithholdDiagnostics`; the host then withholds its invoker logs (URL, error, exception), the invoke span status, the failure result text and the Dapr HTTP-endpoint path in its log and metric label. | `TransientInputErrorOriginTests` (HTTP invoker, SubProcess remote invoker, Dapr HTTP-endpoint invoker log and metric label, invoker registry span and catch), `TransientInputRuntimeTests` (wire flag) |

The same text outside a declaring hop is unchanged. Infrastructure failures that cannot carry a value (database,
lock, cache, outbox) are not withheld.

## Retry

The values were never stored, so a retry re-runs the declaring hop with an **empty** holder: the mapping and the
onExecute input mappings see no value. To retry with the value, send it again in the retry body
(`data.attributes`); it is admitted exactly like the original request. A retry of a declaring hop always runs
synchronously, decided from the definition before the instance is unfaulted.

## SubFlow, SubProcess and cross-domain

- **A client transition proxied to an active SubFlow** (`SubflowProxyService`): the leaf admits the request; the raw
  body the leaf strips is the client's own. The parent stores nothing for a proxied request.
- **An older parent's relay** (`ChainReserved`): admitted at the leaf, although it skips the schema there.
- **A sub-instance start whose start transition declares `transientInput`** (SubFlow state, `SubProcessTask`,
  `StartTriggerTask`): the payload is produced by the parent's mapping, so it is admitted like any start, and the outer
  request's raw body is left alone. Where the parent's mapping took the value from is the author's responsibility: if
  it came from the parent's instance data, it was already stored there.
- **Cross-domain**: the remote runtime admits the request it receives. A remote runtime that predates the field stores
  the value (known issue above).

## The raw request body

The raw body (`context.RawBody`) of a client's request is rewritten without the declared members (envelope
`attributes`, or the root of a free-form body; a body that is not JSON is dropped). A script that verifies a signature
over the raw body (for example a detached JWS) will no longer match it: sign the body without the transient fields, or
do not combine the two on one transition.

## Implementation map

| Concern | Code |
|---|---|
| Definition and publish rules | `Transition.TransientInput`, `WorkflowValidator.ValidateTransientInput`, `TransientInputPath` |
| Extraction | `TransientInputExtractor` (`Check`, `Extract`, `RemovePaths`), `TransientInputAdmission`, `HttpContextRawBodyProvider.RemoveRawBodyAttributePaths` |
| Intake order | `TransitionValidationService.ValidateAsync` / `ValidateStartTransitionPayloadAsync`, `TransitionPipeline.RunAsync` (idempotent second admission for relays) |
| Holder and carriers | `TransientInputValues`, `TransitionExecutionContext.TransientInput`, `WorkflowExecutionContext.TransientInput`, `StartInstanceInput.TransientInput`, `ScriptContext.TransientInput`, `TaskExecutorContext.TransientInput`; carrier allow-list test `TransientInputCarrierTests` |
| Mode | `TransitionRequestMode.Resolve`, `InstanceCommandAppService.ExecuteStartTransitionAsync`, `InstanceRetryAppService.ResolveRetryMode`, `AsyncTransitionStrategy` backstop |
| Task journal and output | `TaskExecutionEngine` (`WithheldJournalPayloadJson`, `KeepsUnmappedOutputOut`) |
| Diagnostics | `TransientInputDiagnostics`, `WithheldDiagnosticsException`; Execution host `TaskInvocationWithholding`, `WithheldInvocationException`, `TaskInvokeRequest.WithholdDiagnostics` |
| Startup warning | `OrchestrationApiApplicationBuilderExtensions.WarnWhenBodyLoggingCoversTransientInput` (EventId 10284) |

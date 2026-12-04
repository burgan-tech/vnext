# Field Masking and Encryption (`x-masking`, `x-encryption`)

Data-schema property keywords that control how an instance-data field is stored and shown. Issue
[burgan-tech/vnext#135](https://github.com/burgan-tech/vnext/issues/135); council sessions
`2026-09-28-field-masking-x-masking` and `2026-09-29-field-encryption-encrypt`, with the committee amendment of
2026-09-30 (see `docs/agent-council/sessions/README.md`).

## Three controls, three keywords

| Control | Keyword | Where it acts |
|---|---|---|
| Hide a field from some callers | `x-roles` | read (instance GET, list, data function, sync response, Get* tasks) |
| Mask a visible field | `x-masking` | read (same surfaces); stored data never changes |
| Hash a field | `x-encryption` `type: "hash"` | **write** — the stored value is the digest |
| Encrypt a field | `x-encryption` `type: "encrypt"` | **write** (AES-256-GCM token in instance data) + read (decrypted for allow-listed callers; scripts open their own instance's value with `DecryptAsync`) |

To hide a field from every caller, write the `x-roles` as `[{ "grant": "deny", "role": "$Everyone" }]`
([role-grant-authorization](role-grant-authorization.md#everyone)).

The read order is fixed: **`x-roles` → `x-masking` → `x-encryption`**. A property `x-roles` hides is pruned,
and nothing else looks at it. A property carries at most one transform: `x-masking` next to an active
`x-encryption` is rejected at publish. The ordering is structural in the writer (`InstanceDataRoleFilter.Apply`):
a pruned path is skipped before its value is read.

## Inside array items

Since [vnext#1261](https://github.com/burgan-tech/vnext/issues/1261), `x-roles`, `x-masking` and `x-encryption` declared
on a property inside an array's `items` protect that field in **every element**, at any depth: arrays of objects, arrays
inside element objects, arrays of arrays, and a scalar `items` schema.

| Declaration | Rule key | Effect |
|---|---|---|
| `documents.items.properties.addedBy` with `x-roles` | `documents.addedBy` | removed from every element the caller may not see |
| `documents.items.properties.pages.items.properties.reviewer` with `x-roles` | `documents.pages.reviewer` | the same, one level deeper |
| `grid.items.items.properties.secret` (array of arrays) with `x-roles` | `grid.secret` | the same |
| `phones.items` (`type: "string"`) with `x-masking` | `phones` | every element masked |
| `documents.items.properties.ssn` with `x-encryption: encrypt` | `documents.ssn` | every element sealed as its own token |
| `codes.items` (`type: "string"`) with `x-encryption: hash` | `codes` | every element stored as its digest |
| `x-roles` on the array property `accounts` itself | `accounts` | the whole array hidden (unchanged) |

- An array adds no segment: a rule key never holds an element position. List queries refuse a position as a field
  name (a segment must start with a letter); the list-query guard and row security also read one under its rule key
  (`ExposurePath`: `documents.0.ssn` and `documents[0].ssn` are `documents.ssn`).
- Grants are evaluated once per path, never per element: `x-roles` removes a **field** from every element, it never
  drops elements, and a `$.context` grant cannot vary by element.
- `encrypt` inside items: every element gets its own token, keyed by its **concrete path** (`documents[0].ssn`,
  `grid[1][0].cell`, `codes[2]`) in the opened view, the carry-forward and `context.Instance.DecryptAsync(path)`. The
  cipher binds the **binding path** (`documents[].ssn`): a token survives a reorder, insert or delete within its array and
  never opens in another field. Only numeric positions become `[]`; outside every array the cipher binds the concrete path
  as it is (a property named `a[b]` included), so tokens sealed before stay valid. Below an array a property whose own
  name ends in a numeric position (`x[0]`) binds like an element (`x[]`) — accepted: only two such encrypted properties of one element could swap tokens. An unchanged element keeps its token by position, never by value — equal plaintexts in two elements get two
  tokens. The funnel never seals a string that already is a token (`Instance:100040`).
- `hash` inside items: every element is replaced by its digest on write.
- An echo inside an array: a merge replaces an array whole, so a body or a mapping that edits one element sends the others'
  tokens and digests back, possibly at shifted positions. A reserved value is an echo when the head stores it under the
  same rule key. A request may send each stored value at most as often as it is stored there (400 `Instance:100041`
  otherwise, before admission); a mapping is not capped (it runs on the stored form and could copy the plaintext anyway).
  A digest at a hash rule key inside an array must be such an echo, so none can be planted.
- An item-level `x-roles` that is not an array, or has any entry that does not parse, hides the field from everyone
  (`deny $Everyone`): item grants were never validated at publish before this release, and dropping one bad entry
  would turn an allow-list into a blacklist. Root and nested-object grants keep the lenient read.

**Write guard.** A merge replaces an array whole, where an object is merged member by member. A caller that is shown an
element without a field, or with it masked, and sends the array back would erase that field, or store the mask, in
every element. So a request whose body writes such an array is refused with **400 `Instance:100056`** before
admission, whatever the array holds; the message names the array, never the hidden fields.
- Scope is the master-schema preview's: a Manual hop with a body and no data mapping, not relayed to an active SubFlow,
  on an existing instance. A transition with a mapping reads the stored data unfiltered (`context.Instance.Data`) and
  can append to or edit the array without loss — that is the way for a caller that reads the elements incompletely.
- `x-encryption` rules inside items do not trigger it (a token or digest sent back is written as the stored value);
  the array's own `x-roles` does not either — `x-roles` does not govern writes of a whole field, here as anywhere.
- It costs a role resolution only when the body carries an array with a guarded or masked path inside its items.
- Not covered: a Get* task that reads an instance as its caller and writes the result back through a mapping
  (known issue `item-field-protection-getstar-writeback`).

**Queries.** A filter, sort, groupBy or aggregation on an `x-masking` / `x-encryption` path inside items, or on any
ancestor of one (the array itself: `includes` matches part of an element), is refused (400 `Validation:900010`)
whatever `EnforceMasterSchemaFiltering` says, and publish refuses `x-filterOperators`, `x-sortable` and `x-indexed` on
such an ancestor. An item-level `x-roles` path can still be probed with `includes`, like every `x-roles` path
(known issue `list-filter-probes-guarded-fields`).

## Where the read-side controls apply — and where they do not

| Surface | `x-roles` | `x-masking` | `encrypt` | `hash` |
|---|---|---|---|---|
| Instance GET, instance list, data function, sync start/transition response | pruned | allow-listed → clear, others masked | allow-listed → plaintext, others the stored token; legacy plaintext → full mask | stored digest; legacy plaintext → full mask |
| Transition history `body` (`GET …/instances/{id}/transitions`) | pruned | allow-listed → clear, others masked | allow-listed → plaintext, others full mask (the recorded body is plaintext; there is no token) | full mask (the recorded value is raw) |
| Trigger tasks `GetInstance`, `GetInstances`, `GetInstanceData` (same domain and cross-domain) | same, for the task's credential | same | same | same |
| Scripts: `context.Instance.Data`, and `context.Body` where the runtime fills it with instance data | not applied | not applied | **the stored token**; open with `context.Instance.DecryptAsync(path)` | digest |

**One read path.** Every guarded surface reads through `IInstanceDataReadService` (`Instances/`), the read-side
counterpart of `IInstanceDataWriteService`: it preloads the row's secrets and runs the single exposure pass
(`SchemaFieldFilterService` → `InstanceDataRoleFilter`). When nothing can be applied — no schema, a schema that cannot be
read, no rules — it serves the row **as stored**, so an `encrypt` value stays a token. A row carrying tokens is
opened here, on demand, only so that an allow-listed caller can be served the plaintext.
The list builds one page reader: schema metadata once per schema version, the page's secrets in one query, visibility
still decided per instance.

**Trigger-task credential.** A `GetInstance` / `GetInstances` / `GetInstanceData` task is evaluated as the header set it
presents to its target (`HttpTaskInvocation.BuildOutgoingHeaders`): the task's mapping headers without the reserved
trace/correlation headers, with the **credential** — `sub`, `act_sub`, `position`, `client_id` and `role` — resolved
by the instance-call rule: [Caller credential on instance calls](role-grant-authorization.md#caller-credential-on-instance-calls).
Nothing else of the caller travels. HTTP, SOAP and Dapr tasks carry the credential by an older rule (see
[Correlation and tracing](../runtime/correlation-and-tracing.md)).
- `role` travels only as the caller **sent** it (its request header). Roles a provider resolved for the caller (morph-idm
  get-roles) are never carried; the target resolves them itself from the forwarded `sub` / `act_sub` / `client_id` /
  `position`.
- Cross-domain, the set is the remote binding's headers, sent to the target domain's endpoint; same domain, the read runs
  under `ICurrentUser.Change(...)` built from the same set — `ICurrentUser` (AsyncLocal, read before headers by role
  resolution) cannot carry anything else of the pipeline caller into it.
- So a task with no headers reads as its caller; set `role` (or the whole credential) in the input mapping to read as
  someone else, e.g. a service role.

**Transition history.** Each recorded transition `body` is the plaintext request (or, for a transition with a mapping,
the mapped instance-shaped data), so it reads through its own member of the same service,
`IInstanceDataReadService.CreateHistoryBodyReaderAsync`: the caller's plan is decided once per request
(`ISchemaFieldFilterService.PrepareAsync` — one role resolution, one evaluator, one schema read) and applied to every
row. Its fallback is the opposite of instance data's: when the plan cannot be decided — the workflow definition or its
master schema cannot be read — every non-empty body is **withheld** (`null`); serving it as stored would serve every
guarded field in clear. A workflow without a master schema, or without rules, serves the bodies as recorded. A SubFlow
child's `start` row (data its parent carried) is filtered by the **child's** master schema: a field the parent guards is
hidden there only if the child's schema guards it too. Only fields the master schema declares are protected: a body field the
master schema does not declare is served as recorded. The recorded `header` set is not field-filtered; names listed in
`Workflow:HeaderExposure:Deny` are never recorded and are removed from older rows on read
([Header exposure](../runtime/header-exposure.md)). `createdBy` / `createdByBehalfOf` are returned as recorded.

Not covered (the row as stored): `context.Related`, custom functions, the human-task list
(`humanTask.title`/`description`), outbox events and internal endpoints (network isolation is the boundary). A value a
script copies into another field loses its protection; a task mapping that copies an `encrypt` token into another field
is refused by the write funnel (`EncryptedValueReservedException`).

### Scripts: the token, and `context.Instance.DecryptAsync(path)`

A script sees an `encrypt` field as its **token**, and opens it explicitly:

```csharp
var raw  = context.Instance.Data.identityNumber;                               // "ENCRYPTED:AES256:i1:…"
var tckn = await context.Instance.DecryptAsync("identityNumber", cancellationToken);   // plaintext
```

| Where the script reads | What it sees |
|---|---|
| `context.Instance.Data` (every script: mappings, conditions, view rules, extensions, output/timeout mapping, functions) | token |
| `context.Body` where the runtime puts instance data (extensions, view rules, output and timeout mapping, function info; transition task scripts after a parallel branch wrote data) | token |
| `context.Body` of a transition's own task scripts | the client's request body, as sent |
| `context.Body` of a SubFlow's output mapping in the parent | the child's data in clear (the parent cannot open the child's tokens) |
| `context.Instance.LatestData.Data` / `FindData(version).Data` | token — the row as stored |
| DynamicExpresso rules and function-cache `varyBy` | token; no await, so no `DecryptAsync` — write a C# condition script instead |
| Dynamic Expresso `input` (the hop's request payload, every expression site) | the plaintext the client sent — copying it to an unprotected path stores plaintext ([Declarative task mappings](../runtime/declarative-task-mappings.md#input-per-trigger)) |

`DecryptAsync` takes a **path** of the instance's own latest data, never a value: it returns `null` for a plain field, an
unknown path, a value that cannot be opened, or a token string passed as if it were a path — so nothing that reached the
script from elsewhere (a request body, a task response, `context.Related`, another instance) can be decrypted.

**Cancellation.** The token is used for that call only and is never stored, so a cached script context cannot carry a
stale one. The row is opened once per script snapshot; its secret usually comes from the in-process cache (the
transition context load preloads it), otherwise it is loaded through EF in its own scope and unit of work (never the
caller's DbContext, which a parallel task branch may be using). A cancelled token throws
`OperationCanceledException`; the runtime does not catch it or treat it as retryable, and nothing is cached by a
cancelled load.

**Writing back.** The same token at the same path is a no-op; a plaintext value is encrypted again; a token written to
any other field is refused (`EncryptedValueReservedException`). Copying a decrypted value into another field removes its
protection — that is the script author's decision.

## `x-masking`

```json
"iban": {
  "type": "string",
  "x-masking": {
    "operator": "mask",
    "params": { "keepFirst": 2, "keepLast": 4, "maskingChar": "*" },
    "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ]
  }
}
```

| Field | Meaning |
|---|---|
| `operator` | `mask` or `replace` |
| `params` (`mask`) | `keepFirst`, `keepLast` (non-negative, default 0), `maskingChar` (one character, default `*`) |
| `params` (`replace`) | `value` (required, non-empty string) |
| `roles` | **Allow-only exemption list**. A caller matching an `allow` grant sees the raw value |

### `roles` is an allow-only exemption list

The transform applies to every caller **unless** the caller matches an `allow` grant. Every other outcome keeps
it transformed (fail closed):

| Caller | Result |
|---|---|
| holds an allow-listed role (alone or with others) | raw |
| holds only unlisted roles | transformed |
| holds a misspelled role (`morph-idm.audtor`) | transformed |
| has no roles | transformed, unless an identity-bound grant (`$InstanceStarter`, `$user.…`) matches it |
| role resolution failed | transformed (every rule applies, every `x-roles` field is pruned) |
| no `roles` declared | transformed for everyone |

A `deny` grant is rejected at publish. So is `$Everyone`, which would exempt every caller; the read path
drops it too (fail closed). The exemption is decided with the canonical
`IRoleGrantEvaluator.IsAnyRoleAllowed` over the allow list; a caller with no roles can never satisfy a role-bound
grant (a static role or `$role.`) — a `$role.` value resolving to `""` must not match the empty role name a
role-less caller is evaluated with (`TransitionAuthorizationManager.IsUnprovableRoleBoundGrant`). (The same list
was spelled as deny grants during development; behaviour is unchanged, only the wording.)

### `mask` semantics

- `keepFirst` and `keepLast` count Unicode scalar values, so a surrogate pair is never split.
- The middle is masked **per UTF-16 code unit**, so an emoji becomes two masking characters.
- The output has the same length as the input. Length stays observable, so use `replace` for values whose length
  is itself sensitive.
- If `keepFirst + keepLast` is at least the value length, the value is returned **unchanged**.

## `x-encryption`

| Field | Meaning | Runtime |
|---|---|---|
| `type` | `none`, `hash`, `encrypt` (exactly, lower case) | `persisted`/`transport` were removed — rejected at publish, use `encrypt` |
| `params.algorithm` | `sha256` (default) or `sha512` | `hash` only; `encrypt` takes no params |
| `roles` | allow-only exemption list, same semantics as `x-masking.roles` | `encrypt` only (read path); rejected on `hash` |
| `purpose` | data classification (`PII`, `PII-Identification`, …) | metadata, not enforced |
| `redactInLogs` | the value must never be logged | metadata; the runtime's own logs never carry instance data |
| `retentionDays` | retention period | metadata, not enforced |

### Per-instance secrets (`InstanceSecrets`)

Each instance gets its own AES-256 key and hash salt, generated by the runtime (`RandomNumberGenerator`) on the
instance's first protected write and stored in its flow schema's `InstanceSecrets` table
(`InstanceId` PK → `Instances`, cascade). There is no key or salt in configuration, Vault or the schema.

- **Stored in plaintext by decision**: database security is owned by the DB team; the runtime never serves the
  values on any API, log, span or cache. **Consequence**: someone who can read the database can decrypt every
  value — `encrypt` protects API exposure and single-table dumps, not a database reader.
- **Crypto-shredding**: deleting an instance deletes its secret; deleting only the secret row makes the instance's
  encrypted values unrecoverable (every read serves the token, `DecryptAsync` answers `null`, and a write that would
  carry such a value forward is refused — see *Write rules*). **It takes effect per pod once that pod's L1 entry is gone** — sliding
  expiry (`SecretCacheSlidingMinutes`) or a restart; until then a pod that already held the secret keeps opening the
  values. Measured on the lab: same pod after the delete → plaintext; after a restart → token.
- **Creation** happens only in the write funnel, inside its transaction and under its per-instance row lock, in one
  statement (`INSERT … ON CONFLICT DO NOTHING RETURNING` unioned with a read of the existing row), so concurrent first
  writes produce exactly one row. Should that statement return nothing (a row committed by another transaction after its
  snapshot — the row lock rules it out on this path), a plain read follows. The read path never creates one.
- **Cache**: `InstanceSecretStore` keeps secrets in a private, size-bounded in-process `MemoryCache` — the L1 —
  and deliberately **never in Redis** (`SchemaEncryption:SecretCacheEntries`, `SecretCacheSlidingMinutes`).
  Secrets never change, so an entry cannot be stale. Entry points preload them in one query
  (`IInstanceSecretPreloader`: transition context load and `IInstanceDataReadService`); a value opened without a
  preload loads its secret through EF, in an isolated scope and unit of work on the shared connection pool (Debug log
  20471) — there is no second connection pool and no Npgsql code in the store. A token that fails to
  authenticate under a cached secret evicts it and is retried once against the database.

### `hash` — applied on write

```json
"tckn": { "type": "string", "x-encryption": { "type": "hash", "purpose": "PII-Identification" } }
```

The write funnel replaces the value with `HASHED:SHA256:<hex>` — HMAC-SHA256 keyed by the instance salt
(`HASHED:SHA512:` for `sha512`). The raw value is gone: the engine sees the digest too, and nobody can be shown the
raw value, so `hash` takes no `roles`.

- **Deterministic within an instance**: an unchanged value keeps its digest (a value that already carries the
  prefix is not re-hashed) and dedup stays exact.
- **Different across instances** by construction (per-instance salt): digests cannot be matched between
  instances.
- **Validation**: every later write re-validates the merged document, which then holds the digest, so a `hash`
  property may not declare `pattern`, `format`, `minLength`, `maxLength`, `enum` or `const` (rejected at publish).
- **Read**: the stored digest is served as is. A value without the prefix (written before the rule existed) is
  fully masked on every guarded surface.

### `encrypt` — AES-256-GCM at rest

```json
"email": { "type": "string", "x-encryption": { "type": "encrypt",
  "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ], "purpose": "PII" } }
```

| Where | What is there |
|---|---|
| `InstancesData."Data"` column | `ENCRYPTED:AES256:i1:<base64url(0x01 ‖ nonce ‖ ciphertext ‖ tag)>` |
| `InstanceData.Data` everywhere in the engine (the aggregate, scripts, runtime-filled `context.Body`, dynamic role grants, human-task text) | the stored token |
| `InstanceTransition.Body` (the recorded request) | plaintext — see [Honest scope](#honest-scope); transition history serves it through the exposure plan |
| Write funnel (merge, dedup, schema validation) | plaintext, opened inside the funnel and never kept |
| Scripts, on request | `await context.Instance.DecryptAsync(path, ct)` opens the instance's own value |
| Guarded surfaces (GET, list, data function, sync response, Get* tasks), allow-listed caller | plaintext |
| Guarded surfaces, every other caller | the stored token |
| Guarded surfaces, value written before the field became `encrypt` | full mask |

**Construction.** BCL `AesGcm` with the instance key, 12-byte random nonce, 16-byte tag; `i1` names the scheme
(instance key, version 1). The additional authenticated data is `vnext.idata.v1|i1|<instanceId>|<path>`, so a token
copied to another field or instance does not open. It is deliberately not bound to the row: an unchanged value
carries its token forward, and a client can echo a token back.

**Storage model.** `InstanceData.Data` is the `"Data"` column exactly as stored — tokens included — in memory, on a
script snapshot and after a reload. Nothing decrypts a row in place: there is no plaintext view on the entity and no
materialization interceptor, so no EF tracking state (`Add`, fixup, change detection, the detached `Set.Update(graph)`
of the retry/fault scopes) can write plaintext into the column. Content and `DataHash` are still ignored after save,
and `EfCoreInstanceRepository.UpdateAsync` attaches a detached aggregate's rows `Unchanged`. Decryption happens only
where it is asked for — `IInstanceDataProtector.UnprotectAsync`, called by the write funnel, the read guard and
`DecryptAsync` — and is driven by the token prefix, never by the current schema. The model change needed no migration:
the column, its name and its index are the ones Phase 1 created.

**Dynamic role grants and the human-task list see the token.** By decision: a field used as a role or a task title
should not be `encrypt`.

### Write rules (both types)

Funnel order: open the head → sanitize the request → merge → **hash** `hash` paths → dedup → validate →
**encrypt** `encrypt` paths → persist.

- A request may not introduce a string starting with `ENCRYPTED:AES256:` or `HASHED:` (400 `Instance:100041`),
  except a value already stored under the same rule key — the very value at that path, or inside an array the value of
  another element of that field, at most as often as it is stored (an echoed token becomes a no-op, an echoed digest
  stays).
  Checked in request validation (`TransitionValidationService.ValidateSchemaAsync`), before admission, so a refusal
  never faults the instance. The funnel repeats it for values a mapping produces, with one difference: there
  `HASHED:` is reserved only on the schema's hash paths. The engine sees digests, so a script copying a hashed field
  into another one writes an ordinary string (an integration run faulted on exactly that before the rule was scoped).
  `ENCRYPTED:` stays reserved everywhere, because decryption is prefix-driven.
- `DataHash` of a row that carries tokens is a keyed HMAC-SHA256 under the instance key (40 hex).
- The schema cannot be resolved while the instance's head already carries protected values → 503
  `Instance:100043`, never a plaintext write.
- A write that would carry an undecryptable value forward unchanged (secret row missing, token tampered) is refused
  with `EncryptionKeyUnavailableException` (`Instance:100040`): sealing the token string again would store it as the
  value. There is no earlier gate — loading the transition context no longer opens the row — so the refusal surfaces
  as the failure of the step whose write hit it. Reads never fail on such a value; they serve the token.
  `WorkflowLogs.EncryptedValueUndecryptable` (20468) names instance and path, never the value.

### Queries

Filter, sort, groupBy and aggregation on an `encrypt` path (or an ancestor, whose `@>` containment would reach
it) are refused on the list endpoint (400 `Validation:900010`) whatever `EnforceMasterSchemaFiltering` says.
Publish rejects `x-masking`/`hash`/`encrypt` together with `x-filterOperators`, `x-sortable` or `x-indexed`.
**Gap:** event selectors (`FindByFilterAsync`) carry no schema context and are not guarded.

**Per-caller refusal (`x-roles`, `x-masking`).** A filter, sort, groupBy or aggregation runs in SQL on the stored
value and answers for many rows at once — the grouped response never reaches the per-instance exposure pass — so a
group key or a `min`/`max` would return a hidden value outright and a filter or a sort order would be an oracle on
it (vnext#1262). The list therefore binds its schema context to the caller before the query
(`InstanceQueryAppService.RestrictQueryFieldsAsync` → `SchemaQueryRestrictedPaths` →
`SchemaFilterContext.RestrictedPaths`) and the SQL builders refuse a caller-supplied field that touches a
restricted path with 400 `Validation:900010`, whatever `EnforceMasterSchemaFiltering` says. The guards are those
of the flow the list resolves — the **default version's** master schema (see *Not covered* below):

| Path | Restricted for |
|---|---|
| `x-roles` | a caller the grant set does not admit **for every row** |
| `x-masking` (while `SchemaMasking:Enabled`) | a caller that matches no exemption grant; a rule without `roles` restricts everyone |
| `x-encryption: hash` | nobody — the column holds the digest every reader gets |
| `x-encryption: encrypt` | everybody, through `EncryptedPaths` (above) |

- **Related paths count.** A restricted `customer.nationalId` also refuses `customer` (the parent object would
  return or contain-match it) and anything under the restricted path.
- **Decided for the set, not per row** (`TransitionAuthorizationManager.EvaluateRolesForRowSet`). A grant whose
  answer depends on the instance — `$InstanceStarter`, `$PreviousUser`, `$user.…`, `$userBehalfOf.…`, `$role.…` —
  is *unknown* here: as an allow it does not open the path, as a deny it closes it. So a field the plain list shows
  on the rows a caller started is still not queryable by that caller; only static roles and `$Everyone` open a
  path. Never use `EvaluateRolesStatic` for this: it reads such a leaf as "no match" and a deny would never fire.
- **Same caller as the list body.** Roles come from `ICallerRoleResolver` over the request's header set — for a
  `GetInstances` task, the task's header set. A filter written in a task definition is therefore judged as
  caller input, like the body the task reads; it is not policy the way a row-security leaf is. Roles are
  resolved only when the request carries a query part and the schema guards something.
- **A caller with no roles gets the 400, permanently.** That includes a `GetInstances` task that reads with no
  credential (a timer, an automatic hop): its filter on a guarded field fails 400 on every run, and a task whose
  `acceptedStatusCodes` admits `400` / `4xx` turns that refusal into a success that carries no rows.
- **A mask without `roles` exempts nobody,** so no caller — an administrator or a system task included — can
  filter, sort or group on that field. Sending a role does not help; name the roles that may query it in
  `x-masking.roles`.
- **Role provider could not answer.** Read through `ResolveRoleSetAsync`, because the built-in providers turn an
  outage into an empty role set on `ResolveRolesAsync` and only the outcome (`CallerRoleOutcome.Failed`) tells it
  from "holds no roles". Every guarded path is restricted (fail closed); a query that names one answers the
  retryable 503 `Authorization:110006` instead of the 400, and a query on open fields is still served. On a flow
  that declares `rowSecurity` the 503 is never reached: row security decides first and a failed provider
  answers an empty page (200) there.
- **Returned, not thrown.** `GetInstanceListAsync` turns a `SchemaFilterValidationException` (this refusal and
  the older not-filterable / operator / encrypted ones) into a Validation-prefixed error. Left thrown, it came
  out of `TryAsync` Failure-prefixed: 400 over HTTP, but a 500 to every prefix reader — a same-domain
  `GetInstances` task above all. `CallerRestricted` on the exception marks the per-caller refusal.
- **Row security is not caller input.** A planned rule leaf (`PolicyExempt`) may name an `x-roles` path and is
  never checked against the restriction; the rule set is planned against the unrestricted context.
- **Not covered** (known issues `list-query-guards-follow-default-version` and
  `list-query-unguarded-without-schema-context`):
  - *Flow versions.* The list body is filtered per row with each instance's own flow version; the query guard
    reads one schema, the default version's. A path guarded only in another version's schema — a pilot version
    published above the default pointer, a field that gained `x-roles` in a later version — is pruned from the
    rows and can still be filtered, sorted, grouped and aggregated.
  - *No schema context.* When the flow declares no master schema, or its lookup fails (in practice: the
    reference has no published version yet), nothing is bound and the query runs without the schema's policy —
    the per-caller restriction and the `encrypt` refusal alike. The plain list serves the rows as stored in the
    same condition. Neither fails closed.
  - Event selectors carry no schema context (above).
- A guard declared inside array `items` restricts the query like any other: under its rule key
  (`documents.ssn`), under a path that names an element (`documents.0.ssn`), and on every ancestor — the array
  itself included, so an `includes` on it is refused.
- The object form of a nested filter lowercases field names (`{"customer":{"nationalId":…}}` reads
  `customer.nationalid`); the restriction compares, ordinally, the key the SQL actually reads.

### Honest scope

Only `InstancesData` rows written after a field became `hash`/`encrypt` are protected. Still in plaintext:

| Copy | Phase |
|---|---|
| `InstanceTransition.Body`/`Header` — the request, often the very delta just protected (the body is stored in plaintext and filtered by the history response; `Workflow:HeaderExposure:Deny` names are never recorded) | 2 |
| `InstanceTask.Request`/`Response`/`InvocationResult` | 2 |
| Outbox/Inbox `InstanceSubCompleted`/`InstanceSubFaulted.InstanceData`, job payloads | 2 |
| Redis human-task cache; the data-function cache never stores a row that carries tokens | 2 |
| History rows written before the field became protected (no backfill) | 2 |
| Anything the engine copies (a script writing the value elsewhere) | author's responsibility |

## Cost (measured 2026-09-30, E3)

Rows without protected values pay only a prefix scan (≈ 0.2–2.4 µs per row). A row with protected fields pays one
document rewrite per pass (open, hash, seal): ≈ 15–45 µs each at 2 KB, ≈ 130–160 µs at 20 KB; AES-GCM itself is ≈ 3 µs
per field. Every protected write also runs the secret get-or-create, one statement (`INSERT … ON CONFLICT DO NOTHING
RETURNING` unioned with a read of the existing row; p50 ≈ 0.19–0.21 ms, ≈ 30 % less than the earlier INSERT + SELECT pair);
warm reads issue no secret query, a cold read one batched preload (≈ 0.3 ms). On the lab workload that is ≈ 5–6 % of a
write transition, below client-level noise. Benchmarks: `test/BBT.Workflow.Benchmarks` (`FieldEncryptionBenchmarks`,
baseline `baselines/2026-09-30-field-encryption.md`).

## Publish-time rules (`FieldMaskingDefinition`)

The schema component's `attributes.type` is not checked; the keywords take effect wherever the schema is
referenced as `workflow.schema`. A declaration is rejected when it:

- is not reachable through nested `properties` and object-form `items` (under `$defs`/`$ref`, combinators,
  conditionals, `additionalProperties`, `patternProperties`, `prefixItems` or a tuple `items`);
- sits inside array items below an ancestor that declares `x-filterOperators`, `x-sortable` or `x-indexed`;
- sits on a property that does not declare `type: "string"` (optionally with `"null"`);
- uses an unknown operator/type/key or the other operator's parameters;
- lists a `deny` grant or a malformed dynamic role (`roles` on `hash` is rejected outright);
- is combined with `x-filterOperators`, `x-sortable`, `x-indexed`, or `x-masking` with an active `x-encryption`;
- is a `hash` with `pattern`/`format`/`minLength`/`maxLength`/`enum`/`const`;
- declares `hash`/`encrypt` on a host with `SchemaEncryption:EncryptWrites=false` (`SchemaComponentValidator`).

`x-roles` follows the same placement rule since vnext#1261, as a publish **warning** (logged, the publish succeeds):
such a declaration always published and was silently ignored, so refusing it now would break schemas that publish
today. Reported: `x-roles` where the runtime never reads it (the list above), on an `items` schema itself (declare it on
the array property), a non-array value, two declarations on one rule key. A grant inside `x-roles` that does not parse is
an error wherever the walk reaches it, items included.

## Cache and ETag

The data-function cache generation is `v4` (+ `-nomask`), in the key **and** the ETag material (`v4`: bodies cached
before item-level `x-roles` / `x-masking` took effect served those fields in clear). A row that
carries `encrypt` tokens is never cached — an allow-listed caller's body holds plaintext. **Known gap**:
re-publishing a schema at the same version changes nothing the ETag is built from; bump the schema version when
you change these keywords.

## Configuration

```json
"SchemaMasking": { "Enabled": true },
"SchemaEncryption": { "EncryptWrites": true, "SecretCacheEntries": 100000, "SecretCacheSlidingMinutes": 30 }
```

`SchemaMasking__Enabled=false` turns off `x-masking` only. `SchemaEncryption__EncryptWrites=false` is the rollback
switch: new values are stored plain (existing tokens keep decrypting while their secret rows exist), and schemas
declaring `hash`/`encrypt` cannot be published. Decryption and the value served to non-allow-listed callers can
never be switched off. No switch touches `x-roles`.

Recorded request headers in transition history are governed by `Workflow:HeaderExposure:Deny`, which also keeps the
listed names out of script and mapping contexts: [Header exposure](../runtime/header-exposure.md).

## Engine

`IFieldMaskingEngine` is the Application port for `mask`/`replace`; `TasmanianDevilFieldMaskingEngine`
(Infrastructure) wraps the TasmanianDevil operator layer pinned to `[0.3.0]` — `MaskOperator` and
`ReplaceOperator` only. `hash` and `encrypt` use the BCL (`HMACSHA256`/`HMACSHA512`, `AesGcm`) in
`AesGcmFieldCipher`.

## Invariants (developer card)

The implementation rules the developer quick-reference card points at, kept here in full.

- Order `x-roles → x-masking → x-encryption`, decided in ONE pass (`SchemaFieldFilterService` →
  `InstanceDataRoleFilter.Apply`) with ONE evaluator. Never add a second masking stage or decorator: the
  data-function cache stores the filtered body and skips the filter on a hit.
- `x-masking.roles` and `x-encryption.roles` are **allow-only exemption lists** (an allow match sees the raw
  value, everyone else the transformed one); exemption is `IRoleGrantEvaluator.IsAnyRoleAllowed` over the list,
  and a role-less caller can never satisfy a role-bound grant (`IsUnprovableRoleBoundGrant` — a `$role.` value
  resolving to `""` matched the empty role once). `deny` is rejected at publish (`FieldMaskingDefinition`).
- **ONE read path**: instance GET, instance list, data function and sync start/transition response read through
  `IInstanceDataReadService` (the `IInstanceDataWriteService` counterpart); the Get* trigger tasks reach the same
  surfaces. It preloads secrets and runs the exposure pass; when nothing applies (no schema, unreadable schema, no rules)
  it serves the row as stored — `ISchemaFieldFilterService.ApplyAsync` returns `null` for "nothing applied" precisely so
  no caller can fall back to a plaintext. It opens a row (`UnprotectAsync`) only when the row carries tokens, so the
  filter can serve an allow-listed caller the plaintext. Do not call the filter from a surface directly.
- Transition history reads its recorded bodies through `IInstanceDataReadService.CreateHistoryBodyReaderAsync`, built on
  `ISchemaFieldFilterService.PrepareAsync`, whose outcome keeps "no rules" (`NoRules`) apart from "rules unknown"
  (`Unavailable`). A recorded body is plaintext, so `Unavailable` (or an unloadable definition) **withholds** the body —
  never fall back to the recorded value there.
- `x-encryption.type: "hash"` is applied on **WRITE**: the funnel stores `HASHED:SHA256:<hex>` (HMAC under the
  instance's own salt), the read path serves the digest; no `roles`, no validation keywords, one transform per field.
- Per-instance key + salt live in the flow schema's `InstanceSecrets` table, created ONLY by the write funnel
  under its row lock (`InstanceSecretStore.GetOrCreateAsync`), cached in a private in-process L1 and **never in
  Redis**. Entry points preload (`IInstanceSecretPreloader`); an open without one loads the secret through EF in an
  isolated scope + unit of work (`ExecuteInIsolatedUnitOfWorkAsync`) — never Npgsql directly, never the caller's context.
- **Get* trigger tasks read as the header set they present** — mapping headers + the credential (`sub`, `act_sub`,
  `position`, `client_id`, `role`) resolved by the instance-call rule (`HttpTaskInvocation.ResolveInstanceCallCredential`;
  [Caller credential on instance calls](role-grant-authorization.md#caller-credential-on-instance-calls)); HTTP, SOAP and
  Dapr tasks keep the older `AppendCallerCredential` rule. The values come from the REQUEST headers, so a morph-idm-resolved role is
  never carried. One set for both paths: cross-domain it is the remote binding's `Headers`
  (`SerializeReadCredential`); same-domain the executor reads under `ICurrentUser.Change(...)` from it (`ReadAs`), ALWAYS
  — `ChangeFromHeaders` is a no-op for an empty set and `ICurrentUser` (AsyncLocal) wins over headers. `SystemRead` is
  deleted.
- Data-function cache generation (`v4` + `-nomask`) is in the key AND the ETag; rows carrying tokens are never cached.
- **Inside array `items` the rule key is the array's path plus the field — no position, any depth** (`SchemaRolesParser`,
  `ExposurePath`). Every consumer of rule keys (read filter, file reads, list-query guard, row security) must accept that
  form; never key a rule with a position. Tokens are keyed by the **concrete** path (`InstanceDataPath`,
  `documents[0].ssn`) and the cipher binds the **binding** path (`documents[].ssn`) below an array and the concrete path
  itself outside every array; every protector walker carries both forms and seal and open must agree
  (`FieldEncryptionArrayItemsTests`, incl. a token built the pre-#1261 way). The write guard (`SchemaExposurePlan.ObscuresElementsOf`, 400
  `Instance:100056`) is part of the contract: element pruning and wholesale array merge must not combine into silent
  erasure.
- **`InstanceData.Data` IS the column as stored** — tokens included — on the live aggregate, on a script snapshot and
  after a reload. There is no plaintext view on the entity and no materialization interceptor; nothing decrypts a row in
  place. Decryption happens only where it is asked for, through `IInstanceDataProtector.UnprotectAsync` (async only):
  the write funnel (opens the head to merge/validate, never keeps it), the read guard (allow-listed callers) and
  `context.Instance.DecryptAsync(path, ct)`. Do not reintroduce a plaintext member on `InstanceData` or a lazy open:
  the two-faced model (`StoredData` + view) was removed by decision, and with it any way for EF to write plaintext.
  Never write `InstancesData."Data"` outside `InstanceDataWriteService`. Decryption is prefix-driven, never
  schema-driven. `SchemaEncryption:EncryptWrites` is the rollback switch for both hash and encrypt.
- **`DecryptAsync` opens only the instance's OWN path**: `null` for a plain field, an unknown path, a value that cannot be
  opened, a token passed as a path, or a snapshot without a bound protector (`ScriptContextBuilder` binds it via
  `Instance.BindDecryption`; `CreateSnapshot`/`CopyDecryptionTo` carry it). Its token is per call (never captured;
  contexts are cached) and `OperationCanceledException` propagates. Dynamic role grants and the human-task list see the
  token by decision — a role or a task title should not be `encrypt`; DynamicExpresso sees tokens.
- **A SubFlow/SubProcess hands its parent PLAINTEXT**: `ISubItemEventDataResolver` opens the child's own tokens with the
  child's key before `Instance.Complete`/`Fault` raise the sub event (the parent cannot open them, least of all
  cross-domain). Every Complete/Fault call site of a sub item passes it.
- There is no context-load gate for an undecryptable value anymore (`Instance:100040` before admission was removed);
  only a WRITE that would carry an unopenable value forward refuses (`EncryptionKeyUnavailableException`). Scope is
  InstanceData only — transition bodies, task journals and outbox payloads still hold plaintext.

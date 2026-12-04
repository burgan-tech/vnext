# Field Protection (`x-roles`, `x-masking`, `x-encryption`) — Revision Guide for vnext-docs and Forge Studio

Audience:
- **vnext-docs writers** revising the product portal.
- **Forge Studio engineers** updating the schema designer, script editor and task forms.

Issue [burgan-tech/vnext#135](https://github.com/burgan-tech/vnext/issues/135). Runtime target: the first release after
`0.0.98` (vnext-meta entries say `0.0.99`). Vocabulary: `@burgan-tech/vnext-schema`, first release after `0.0.54`.

When this page and the engine disagree, the engine wins:

| Concern | Source |
|---|---|
| Developer guide (full semantics) | `docs/domain/field-masking.md` |
| Publish-time rules and their messages | `src/BBT.Workflow.Domain/Definitions/Schemas/FieldMaskingDefinition.cs` |
| Read path (one service for every guarded surface) | `src/BBT.Workflow.Application/Instances/InstanceDataReadService.cs` |
| Exposure pass (`x-roles` → `x-masking` → `x-encryption`) | `src/BBT.Workflow.Application/Authorization/SchemaFieldFilterService.cs`, `InstanceDataRoleFilter.cs` |
| Script decryption | `Instance.DecryptAsync` (`src/BBT.Workflow.Domain/Instances/Instance.cs`) |
| Task credential rule | HTTP / SOAP / Dapr: `HttpTaskInvocation.AppendCallerCredential`; instance calls: `HttpTaskInvocation.ResolveInstanceCallCredential` (`src/BBT.Workflow.Execution.Abstractions/HttpTaskInvocation.cs`); `docs/runtime/correlation-and-tracing.md`, [Caller credential on instance calls](../domain/role-grant-authorization.md#caller-credential-on-instance-calls) |
| Keyword vocabulary | vnext-schema `vocabularies/view-vocab.json` (`x-masking`, `x-encryption`, `roleGrant`) |
| Machine-readable facts | `vnext-meta/features.json` (`engine.fieldMasking`, `engine.fieldEncryption`), `security-policy.json`, `migrations.json`, `known-issues.json` |

---

## 1. What changed, in one table

| Topic | Before (≤ 0.0.98) | Now |
|---|---|---|
| `x-encryption.type` | `persisted`, `transport` in the vocabulary; not enforced by any runtime | `none`, `hash`, `encrypt`. `persisted` / `transport` are **rejected at publish** |
| `x-masking` | not a keyword | new: `mask` or `replace`, optional allow-only `roles` |
| `roles` on `x-masking` / `x-encryption` | — | **allow-only exemption list**: the listed roles see the raw value, everyone else the transformed one. `deny` is rejected at publish |
| Instance GET, instance list | served instance data **unfiltered** | apply `x-roles`, `x-masking` and `x-encryption`, like the data function |
| Sync start/transition response | `x-roles` only | all three keywords |
| `GetInstance` / `GetInstances` / `GetInstanceData` tasks | read as the system (`SystemRead`), unfiltered | evaluated **as the credential the task presents** (see §6); `SystemRead` is removed |
| Instance data in scripts | plaintext | an `encrypt` field is its **token**; `await context.Instance.DecryptAsync(path, ct)` opens the instance's own value |
| Credential on outbound tasks | `sub` / `act_sub` only, and only on some task types | `sub`, `act_sub`, `position`, `client_id`, `role` on **every** task type: HTTP / SOAP / Dapr wherever the mapping leaves them absent or empty; the instance calls (SubFlow start, SubProcess, Start, DirectTrigger, Get*) by [their own rule](../domain/role-grant-authorization.md#caller-credential-on-instance-calls) |

Two of these are **behaviour changes for existing clients** and need a release-note line:
- GET and list now hide and mask fields that they used to return in full.
- A Get* task without headers now reads with its caller's visibility, not the system's.

---

## 2. Keyword contract

### 2.1 `x-masking`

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

| Field | Values | Notes |
|---|---|---|
| `operator` | `mask` \| `replace` | required |
| `params` for `mask` | `keepFirst`, `keepLast` (non-negative integers, default 0), `maskingChar` (one character, default `*`) | the output keeps the input length; if `keepFirst + keepLast` ≥ length, the value is unchanged |
| `params` for `replace` | `value` (required string) | use when the length itself is sensitive |
| `roles` | allow grants only | omitted ⇒ masked for everyone |

### 2.2 `x-encryption`

```json
"tckn":  { "type": "string", "x-encryption": { "type": "hash", "params": { "algorithm": "sha256" }, "purpose": "PII-Identification" } },
"email": { "type": "string", "x-encryption": { "type": "encrypt", "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ], "purpose": "PII" } }
```

| Field | `none` | `hash` | `encrypt` |
|---|---|---|---|
| Effect | metadata only | applied **on write**: stored and served as `HASHED:SHA256:<hex>` (HMAC with a per-instance salt) | stored as `ENCRYPTED:AES256:i1:…` (AES-256-GCM, per-instance key); opened on read for allow-listed callers |
| `params` | not allowed | `algorithm`: `sha256` (default) \| `sha512` | not allowed |
| `roles` | — | **not allowed** (the raw value no longer exists) | allow-only exemption list |
| `purpose`, `redactInLogs`, `retentionDays` | governance metadata, not enforced | same | same |

Keys and salts are generated by the runtime per instance. They never appear in a schema, in configuration, or on any
API.

### 2.3 Allow-only exemption semantics (both keywords)

| Caller | Sees |
|---|---|
| holds a listed role (alone or with others) | raw value |
| holds only unlisted roles | transformed |
| misspelled role, no roles, or role resolution failed | transformed (fail closed) |
| no `roles` declared | transformed for everyone |

Predefined and dynamic grants (`$InstanceStarter`, `$user.$.context.…`) are valid list entries. A caller without
roles can never satisfy a role-bound grant.

---

## 3. Publish-time rules — what the designer should catch first

Forge should flag these before publish. The runtime rejects every one of them (`FieldMaskingDefinition`):

| Rule | Runtime message (abridged) |
|---|---|
| The keyword sits under nested `properties` or an object `items`, at any depth (since vnext#1261) — not under `$defs`/`$ref`, combinators, conditionals, `additionalProperties`, `patternProperties`, `prefixItems` or a tuple `items` | "only supported on properties reachable through nested 'properties' and object 'items'" |
| Inside array items, the keyword sits below an ancestor (the array itself included) that declares `x-filterOperators`, `x-sortable` or `x-indexed` | "cannot sit below '…', which declares x-filterOperators, x-sortable or x-indexed" |
| The property declares `type: "string"` (optionally `["string","null"]`) | must be a string property |
| `x-masking` together with an active `x-encryption` (type other than `none`) | "declare one transform per field" |
| `x-masking` keys other than `operator`, `params`, `roles` | "Allowed: operator, params, roles" |
| `operator` other than `mask` / `replace`; parameters of the other operator; `replace` without `params.value` | per-key messages |
| `maskingChar` longer than one character; negative `keepFirst` / `keepLast` | per-key messages |
| `x-encryption.type` missing, not lower case, or `persisted` / `transport` | "has been removed; use 'encrypt'" |
| `params` on `none` or `encrypt`; `params` keys other than `algorithm` on `hash` (no salt or key) | per-key messages |
| `roles` on `hash` | "the raw value no longer exists" |
| a `deny` grant, or a malformed dynamic grant, in any exemption list | allow-only |
| `hash` with `pattern`, `format`, `minLength`, `maxLength`, `enum` or `const` | the digest would fail validation on the next write |
| any of the three with `x-filterOperators`, `x-sortable` or `x-indexed` | protected fields cannot be queried |
| `hash` / `encrypt` on a host with `SchemaEncryption:EncryptWrites=false` | rejected by `SchemaComponentValidator` |

Also tell authors:
- **Bump the schema version** when changing these keywords. Re-publishing the same version does not move the
  data-function ETag.
- A field used as a **role** (dynamic grants) or a **human-task title / description** should not be `encrypt`. Those
  surfaces see the token.

---

## 4. Read surfaces

| Surface | `x-roles` | `x-masking` | `encrypt` | `hash` |
|---|---|---|---|---|
| Instance GET, instance list, data function, sync start/transition response | pruned | allow-listed → raw, others masked | allow-listed → plaintext, others the stored token | stored digest |
| `GetInstance`, `GetInstances`, `GetInstanceData` tasks (same domain and cross-domain) | same, for the task's credential | same | same | same |
| Scripts (`context.Instance.Data`, runtime-filled `context.Body`) | not applied | not applied | **token**; `DecryptAsync` opens it | digest |
| Not covered (row as stored): transition history, `context.Related`, custom functions, human-task list, events, internal endpoints | — | — | token | digest |

Filter, sort, groupBy and aggregation on an `encrypt` path (or its parent object) are refused with 400
`Validation:900010`.

The same refusal applies **per caller** to an `x-roles` path the caller's roles do not open and to an `x-masking`
path the caller is not exempt from (their parent object and sub-paths included): the list's filter, sort, groupBy
and aggregations answer 400 `Validation:900010` instead of running on the hidden value. The decision is made once
for the whole result set, so an instance-dependent grant (`$InstanceStarter`, `$PreviousUser`, `$user.…`,
`$userBehalfOf.…`, `$role.…`) never opens a field for these queries — only static roles and `$Everyone` do. A
client that builds a filter or a grouped report must use fields its role can read; a designer should warn when a
`GetInstances` filter names a guarded field. Migration `list-query-refused-on-guarded-fields`.

One answer is **not** the caller's mistake and is worth a retry: 503 `Authorization:110006` when the role provider
could not answer and the query names a guarded field (a flow with `rowSecurity` answers an empty page instead).

For a designer and a task author:

- A same-domain `GetInstances` task now receives every master-schema refusal as a validation error (400-class).
  It used to see a 500, so an error-boundary rule or a retry keyed on `500` no longer matches. With no error
  boundary the failure faults the transition (migration `unbounded-task-failure-faults-transition`, same release).
- A task that reads with no role (timer, automatic hop) and filters on a guarded field fails 400 on **every** run;
  it is not retryable. Give the task a role in its headers, or drop the field from its filter.
- `acceptedStatusCodes` that admit `400` / `4xx` turn the refusal into a success with no rows. Warn on a
  `GetInstances` task that both filters on a guarded field and accepts 4xx.
- An `x-masking` rule without `roles` cannot be queried by anybody. Sending a role does not help; the schema has
  to name the roles that may filter on the field in `x-masking.roles`.
- The guard reads the **default** flow version's master schema. A field guarded only in another version (a pilot
  version above the default pointer) is still queryable — known issue `list-query-guards-follow-default-version`.

---

## 5. Scripts — token and `DecryptAsync`

```csharp
var raw  = context.Instance.Data.vault.email;                                   // "ENCRYPTED:AES256:i1:…"
var mail = await context.Instance.DecryptAsync("vault.email", cancellationToken); // "user@example.com"
```

| Member | Contract |
|---|---|
| `Task<string?> Instance.DecryptAsync(string path, CancellationToken cancellationToken = default)` | Takes a **path** of the instance's **own** latest data, never a value. Returns the plaintext, or `null` for: a plain field, an unknown path, a value that cannot be opened, a token string passed as a path, or a host without the keyring. A cancelled token throws `OperationCanceledException`. |
| `context.Instance.Data`, `LatestData.Data`, `FindData(v).Data` | the row as stored (tokens included) |
| `context.Body` of a SubFlow output mapping in the parent | the child's data **in clear**; the child opened it with its own key |
| DynamicExpresso rules, function-cache `varyBy` | token; there is no `await`, so use a C# condition script |

Writing back:
- the same token at the same path is a no-op;
- a plaintext value is encrypted again;
- a token written to any **other** field is refused (`EncryptedValueReservedException`).

Copying a decrypted value into another field removes its protection; that is the author's decision.

---

## 6. Task credential forwarding

One rule for HTTP, SOAP, DaprService, DaprHttpEndpoint, GetInstance, GetInstances, GetInstanceData, Start, SubProcess
and DirectTrigger tasks:

> For each of `sub`, `act_sub`, `position`, `client_id`, `role`: when the task's header mapping leaves it absent **or
> empty**, the value from the incoming **request** headers is sent. A non-empty mapping value always wins.

- `role` travels only as the caller sent it. Roles that a provider resolved for the caller (morph-idm get-roles) are
  never forwarded; the target resolves them from the forwarded credential.
- A Get* task with no headers therefore reads **as its caller**. To read as a service identity, set the credential (or
  just `role`) in the input mapping.
- Values are validated (no control characters, ≤ 1024 characters); an unsafe value is not forwarded.

---

## 7. Error codes authors and clients see

| Code | HTTP | When |
|---|---|---|
| `Instance:100041` | 400 | a request introduces a value starting with `ENCRYPTED:AES256:` (anywhere) or `HASHED:` (on a hash path) that is not a value stored under the same field — inside an array, another element's value is allowed, at most as often as it is stored. Checked before admission, so the instance is not faulted |
| `Instance:100043` | 503 | the schema cannot be resolved while the instance already carries protected values; the write is refused rather than stored in plaintext |
| `Instance:100040` | 503 | a write would carry forward a value whose secret is gone (secret row deleted outside the runtime, or token tampered). Reads never fail on such a value; they serve the token |
| `Validation:900010` | 400 | a list query filters, sorts, groups or aggregates on an `encrypt` path, on an `x-masking` / `x-encryption` path inside array items, or on an ancestor of one (the array itself included); or on an `x-roles` / `x-masking` path the caller cannot read |
| `Authorization:110006` | 503 | a list query on an `x-roles` / `x-masking` path while the role provider could not answer; retryable |
| `Instance:100056` | 400 | a Manual transition without a data mapping writes an array whose element fields the caller cannot see (`x-roles`) or sees masked (`x-masking`); an array is replaced whole, so the write would overwrite them. Checked before admission; the message names the array only (vnext#1261) |

---

## 8. vnext-meta entries to consume

| File | Entry ids |
|---|---|
| `features.json` | `engine.fieldMasking`, `engine.fieldEncryption` |
| `security-policy.json` | `schema-field-masking-allow-only-exemption`, `schema-field-encryption-at-rest` |
| `migrations.json` | `get-instance-task-reads-guarded`, `script-sees-encrypt-tokens`, `task-caller-credential-forwarded` |
| `deprecations.json` | `x-encryption-type-persisted`, `x-encryption-type-transport` (removed) |
| `known-issues.json` | `field-encryption-*`, `field-hash-*`, `masked-field-same-version-republish-stale-etag`, `list-filter-probes-guarded-fields` |

Forge does not read vnext-meta today. The `deprecations.json` and `known-issues.json` entries above are the natural
feed for inline warnings in the schema designer.

---

## 9. vnext-docs revision checklist

TR = `docs/…`, EN = `i18n/en/docusaurus-plugin-content-docs/current/…`.

| Page | Revision |
|---|---|
| `how-to/view-consept/schema-definition.md` (TR only) | Current for `x-roles` / `x-encryption`. **Add an `x-masking` section** (§2.1, §2.3) and **create the EN page** |
| `components/schema.md` (TR + EN) | Mention `x-masking`; write the signature as `DecryptAsync(path, ct)` |
| `concepts/authorization.md` (TR + EN) | Add `x-masking` / `x-encryption` to the field-visibility section and its "where is it evaluated" table; add sync responses, `GetInstanceData` and the task-credential rule (§4, §6) |
| `components/mappings.md` (TR + EN) | In the ScriptContext section: `Instance.Data` holds tokens for `encrypt` fields; add `DecryptAsync` (§5) |
| `components/tasks/get-instance.md`, `get-instances.md`, `trigger.md`, `index.md` (TR + EN) | The task applies the three keywords for its credential; credential rule (§6). The EN index still says GetInstanceData "detail page in a later phase" |
| `components/tasks/http.md`, `soap.md`, `dapr-service.md`, `dapr-http-endpoint.md` (EN partial) | Credential-forwarding rule next to the headers config (§6) |
| `how-to/observability.md` (TR; section missing in EN) | "Reserved headers" lists only `sub` / `act_sub`; add `position`, `client_id`, `role` and the empty-means-absent rule for HTTP / SOAP / Dapr tasks (instance calls follow [their own rule](../domain/role-grant-authorization.md#caller-credential-on-instance-calls)) |
| `components/functions/built-in.md` (TR + EN) | Data function: masking and encryption besides `x-roles` |
| `api-reference/rest-api.md` (TR only) | GET instance / list: fields are filtered, masked and encrypted per caller (§4) |
| `tools/forge-usage.md` (TR + EN) | Schema Designer: list `x-masking` and `x-encryption` once Forge supports them |
| `configuration/caller-role-provider.md` (EN) | Unrelated stale line: EN l.13 still says morph-idm is "fail-closed: memoized 403"; TR is correct (empty set) |

There is no `SystemRead` text in the portal and no page documents `persisted` / `transport` as valid; nothing to remove
there.

---

## 10. Forge Studio revision checklist

| Area | File | Revision |
|---|---|---|
| Vocabulary | all `package.json` pins of `@burgan-tech/vnext-schema` (`^0.0.54`) and the bundled copy | Bump to the release carrying `x-masking` and the new `x-encryption`. The bundled 0.0.54 still lists `persisted` / `transport` and has no `x-masking` |
| `x-encryption` card | `packages/designer-ui/src/modules/schema-editor/components/tree-editor/vnext/XEncryptionCard.tsx` | **Rewrite.** Options `none` / `hash` / `encrypt` (today `none` / `transport` / `persisted`, default `transport`); `params.algorithm` for `hash`; allow-only `roles` for `encrypt`; `purpose` / `redactInLogs` / `retentionDays`. Restrict to string properties (today `scope: 'any'`) |
| `x-masking` card | new, next to it; register in `vnextCardRegistry.ts` and `schema-editor/model/recognizedKeywords.ts` | `operator` + operator-specific `params` + allow-only `roles` |
| Allow-only roles editor | `RoleGrantListEditor.tsx` | Reuse with `grant` fixed to `allow` (no `deny` option) |
| Designer validation | schema editor | The §3 rules, especially: one transform per field, string-only, no query keywords, `hash` without validation keywords, reachable through `properties` only |
| Script IntelliSense | `packages/designer-ui/src/modules/code-editor/editor/CsxCompletions.ts` (`INSTANCE_MEMBERS`), `CsxApiReference.ts` | Add `DecryptAsync(path, ct)` with the §5 contract; note on `Data` that `encrypt` fields are tokens. Optional lint: a string literal or value starting with `ENCRYPTED:AES256:` passed to `DecryptAsync` is always `null` |
| Task header forms | `task-editor/forms/shared/HttpSettingsFields.tsx`, `HttpTaskForm.tsx`, `SoapTaskForm.tsx` | Hint under the headers editor: `sub`, `act_sub`, `position`, `client_id`, `role` are filled from the request when left empty (§6) |
| Inline warnings | — | Optional: show `deprecations.json` / `known-issues.json` entries from §8 |

---

## 11. Known gaps (do not document as guarantees)

- **Scope is instance data only.** These still hold plaintext: transition request bodies and headers, task journals,
  outbox payloads, job payloads, the human-task cache, and history rows written before a field became protected.
- **Event selectors** (`FindByFilterAsync`) carry no schema context and are not guarded.
- **Crypto-shredding.** Deleting an instance's `InstanceSecrets` row makes its encrypted values unrecoverable; a pod
  stops opening them only once its in-process cache entry expires (sliding, default 30 min) or the pod restarts.

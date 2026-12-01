# Native Redis for the runtime's own cache and locks

The runtime keeps two kinds of cache and lock traffic apart:

| Traffic | Who owns it | Store |
|---|---|---|
| **System** — component cache and generation stamps, state / data / schema / human-task function caches, discovery cache, post-commit idempotency, file staging, instance status lock, transition lock scope, discovery refresh, schema-migration lock, transition resource lock | The platform | `DistributedCache:Provider` / `DistributedLock:Provider` — **native Redis (default)** or Dapr (deprecated) |
| **Domain-facing** — State Store task (type 4), CacheAside task (type 18), a function's `cache` block (`storeName`, `generationKey`) | The domain author | Always the Dapr state store the component names |

Domain-facing caches stay on Dapr on purpose: they are a platform feature open to domain authors, the
author picks the store by name, and a function's `generationKey` stamp is written by the domain's own
State Store task — moving the reader alone would hide every generation bump.

## Configuration

```jsonc
"DistributedCache": { "Provider": "redis" },   // redis (default) | dapr (deprecated)
"DistributedLock":  { "Provider": "redis" },   // redis (default) | dapr (deprecated)
"ResourceLock":     { "Provider": "" },        // redis | dapr | postgres; unset follows DistributedLock
"Redis": {                                     // Aether RedisConfiguration, required while a provider is redis
  "Mode": "Standalone",                        // Standalone | Cluster | Sentinel
  "Standalone": { "EndPoints": [ "redis:6379" ] },
  "Password": "", "Ssl": false, "DefaultDatabase": 0
}
```

- **The default needs an endpoint.** The shipped `appsettings.json` carries `Redis:Mode` but no endpoint on
  purpose: a deployment that gives none fails startup with `No Redis endpoint is configured` instead of
  connecting to nothing and failing every cache read and lock at runtime. Locally the endpoint comes from
  `launchSettings.json` (`localhost:6379`) and the compose env files (`vnext-redis:6379`).
- **Sentinel and credentials.** Deployments reach Redis through Sentinel (`Redis:Mode=Sentinel`,
  `Redis:Sentinel:Masters:0`, `Redis:Sentinel:Sentinels:N`). The Sentinels usually have a `requirepass` of
  their own, so `Redis:Sentinel:Password` (and optional `Redis:Sentinel:User`) is separate from the data
  nodes' `Redis:Password` / `Redis:User` (ACL user, Redis 6+); empty Sentinel credentials fall back to the
  data nodes'. Aether connects in two steps (Sentinels with theirs, then the reported master with the data
  nodes'), so differing passwords work.
- **Passwords from the secret store.** With `Vault:Enabled` the hosts load the Vault `workflow-secret`,
  whose Redis keys are the ones the Dapr components reference: `redis-password` and `sentinel-password`.
  `ApplyRedisSecretDefaults` (Orchestration and DbMigrator `Program.cs`) maps them onto `Redis:Password` /
  `Redis:Sentinel:Password` when those are empty — no new secret key, no Vault migration. An explicit
  `Redis:*` value wins.
- `dapr` is the deprecated opt-out (`dapr-system-cache-lock-provider` in `vnext-meta`); with both providers
  on `dapr` no Redis connection is opened.
- The two keys are independent: the cache can move without the lock and vice versa.
- One `IConnectionMultiplexer` is registered, however many providers use it.
- An unknown value (`rediss`) fails startup — a typo never picks a store silently.
- Registration lives in `WorkflowApiBaseServiceCollectionExtensions.AddDistributedCache` /
  `AddDistributedLock` / `AddResourceLock`; the hosts that call them are Orchestration and the DbMigrator
  (lock only). Give both the same `DistributedLock` setting.

## Behaviour differences from the Dapr stores

- **Key space.** Dapr writes `vnext||<key>` hashes; the native provider writes plain `<key>` strings.
  The two never see each other's entries, so switching starts with a cold cache (it refills from the
  database) and existing Dapr entries simply expire.
- **Every host of a domain must use the same cache provider.** Invalidation (component publish, generation
  bump) written to one store is invisible to a reader on the other. During a rolling switch, pods on the
  old provider can serve a stale component until the rollout finishes; switch in a deployment window or
  accept that bounded staleness.
- **Resource lock Extend works.** `RedisResourceLockService` refreshes a held lease atomically (Lua,
  owner-guarded) and lets the owner re-acquire, matching the Postgres store; the Dapr store cannot extend
  a held lock. Keys use the `wfres:` prefix.
- **Expired TTLs.** A write whose absolute expiry is already in the past is skipped, as on Dapr (Aether
  ≥ the release carrying the Redis TTL guard).
- No Dapr sidecar hop: cache and lock spans are Aether's `DistributedCache.*` / `DistributedLock.*` with
  `cache.provider` / `lock.provider` = `redis`.

## Related

- [State Store task](state-store-task.md), [CacheAside task](cache-aside-task.md) — the Dapr-backed domain caches.
- [Component cache generation memo](component-cache-generation-memo.md).
- Helm handoff: [native-redis-providers](../integration/vnext-helm-charts/native-redis-providers.md).

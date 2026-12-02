---
product: vnext-helm-charts
milestone: next
status: pending
---

# Native Redis providers for system cache and locks — Handoff for vnext-helm-charts

## What changed in the runtime

**BREAKING.** The runtime's own cache and locks now talk to Redis directly by default instead of through
the Dapr state and lock components:

```
DistributedCache:Provider = redis | dapr      (default: redis; dapr deprecated)
DistributedLock:Provider  = redis | dapr      (default: redis; dapr deprecated)
ResourceLock:Provider     = redis | dapr | postgres   (unset: follows DistributedLock:Provider)
Redis:*                   = Aether RedisConfiguration (Mode, Standalone/Cluster/Sentinel endpoints, Password, Ssl, DefaultDatabase)
```

A chart that renders no `Redis__*` endpoint makes the upgraded orchestration host and db-migrator **fail
startup** (`No Redis endpoint is configured`). The chart release that ships with this runtime must render
the endpoint. Domain-facing caches (State Store task, CacheAside task, function `cache` blocks) stay on the
Dapr state component in every mode, so the `vnext-state` component must remain deployed. Runtime doc:
`docs/runtime/native-redis-providers.md`; meta: migration `native-redis-system-cache-lock-default`,
deprecation `dapr-system-cache-lock-provider`.

## What this product must do

Implemented on vnext-helm-charts branch `feat/native-redis-providers` (orchestrator + db-migrator
ConfigMaps, helper `vnext.nativeRedisEnvVars`, values `global.nativeRedis.*`, README EN/TR):

- `DistributedCache__Provider` / `DistributedLock__Provider` from `global.nativeRedis.cacheProvider` /
  `lockProvider` (default `redis`; anything but `redis`/`dapr` fails the render).
- `Redis__Mode=Sentinel`, `Redis__Sentinel__Masters__0` = `global.nativeRedis.sentinelMasterName`
  (default `mymaster`, the Dapr components' value), `Redis__Sentinel__Sentinels__N` = `vnext.redisEndpoint`
  split on commas (bundled `redis-sentinel` or `global.externalRedis.endpoint`).
- `Redis__User` when `global.nativeRedis.username` is set.
- Passwords: with Vault (default) nothing is rendered — the runtime maps `workflow-secret`'s
  `redis-password` / `sentinel-password` itself. With the component's `Vault__Enabled: "false"`,
  `Redis__Password` / `Redis__Sentinel__Password` come from `global.nativeRedis.password` /
  `sentinelPassword` (the same plaintext pattern as `ConnectionStrings__Default` there).

Original requirements:


- Always render the `Redis__*` settings for the **orchestration** host and the **db-migrator** (lock
  only), from the same endpoint the Dapr components use (`vnext.redisEndpoint`):
  - bundled Redis Sentinel → `Redis__Mode=Sentinel`, `Redis__Sentinel__Masters__0=<master>`,
    `Redis__Sentinel__Sentinels__N=<host:port>`;
  - external Redis → `Redis__Mode=Standalone`, `Redis__Standalone__EndPoints__0=<host:port>`;
  - `Redis__Password` from the same secret (or Vault) as the Dapr components' `redisPassword`.
- Expose `distributedCache.provider` and `distributedLock.provider` as optional values (unset = runtime
  default `redis`); render `DistributedCache__Provider` / `DistributedLock__Provider` only when set. `dapr`
  is the deprecated escape hatch for an environment that cannot reach Redis directly yet — an unknown value
  is a startup failure.
- Set the same providers on every host of a domain (one values block, not per host) — a mixed
  deployment serves stale components after a publish.
- Sizing: each orchestration pod opens one multiplexed Redis connection (plus one subscription
  connection); add it to the `maxClients` budget next to the Dapr pools.

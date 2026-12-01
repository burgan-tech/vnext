# Component Versioning

How a component version is written, stored, published and resolved. Code is the source of truth:
`InstanceDataVersionComparer` (format, ordering, resolution), `DefinitionAppService.PublishAsync`
(publish rule), `CacheSet<T>` (where resolution is cached).

## Format

```
MAJOR.MINOR.PATCH[-PRERELEASE]        1.0.0   1.4.12   2.0.0-rc.1
```

That is the only stored form. There is no package suffix (`-pkg.1.17.0`) and no build metadata
(`+account`); both were removed, see [Migration from the package-stamped format](#migration-from-the-package-stamped-format).
Ordering is SemVer: numeric by `MAJOR.MINOR.PATCH`, a pre-release below its release.

## Resolution

A request names a version in one of four ways (`InstanceDataVersionComparer.FindBestMatch`):

| Request | Result |
|---|---|
| `null`, empty, `latest` | The highest published version (or the flow's default version, see [Flow Default Version](flow-default-version.md)) |
| Exact `1.0.1`, `1.0.1-rc.1` | That version only. Not published → not found, never a neighbour |
| `1.0` | The highest published `1.0.x` |
| `1` | The highest published `1.x.y` |

A component reference authored with an exact version is pinned; one authored with `1.0` or `1` picks up
a new patch by itself. A running instance is pinned to the exact version it started with
(`Instance.FlowVersion`).

## Publish

`POST /api/v1/definitions/publish` stores the version exactly as it arrives. It does not derive, raise
or stamp one.

- The root `version` must be exact. Anything else (`1`, `1.0`, `latest`, `1.0.0+core`) is rejected with
  `App:900008` before anything is written.
- A version that is already published answers `409` (`Instance:100002`). A published version is never
  overwritten, whatever the body.
- The init host publishes each component under the version its JSON file carries. Re-installing a
  package therefore leaves every component whose version is already published as it is; the job result
  lists them under `existing`. **A changed component needs a raised version to take effect** — the
  package version no longer makes a re-shipped component a new version.
- The [git definition host](git-definition-host.md) is the one place that assigns a version: a file
  there names a line (`1.0`) and a push publishes the next patch of it, through the same rule
  (`PublishBatchAsync` receives exact versions). It also moves a pinned reference to the new patch of
  the component it pins; nothing else in the runtime rewrites a reference.

## Migration from the package-stamped format

Until this change a published version looked like `1.0.0-pkg.1.17.0+account`: the artifact version from
the component file, the package version, and the package name as build metadata. An artifact request
(`1.0.0`) resolved to the highest package build of that artifact.

EF migration `RemovePackageSuffixFromVersions` (run by the DbMigrator, once per schema) cuts the suffix
off every stored version: `InstancesData.Version`, `Instances.FlowVersion`,
`InstancesCorrelations.SubFlowVersion`, the agent version columns, and — in the `sys_*` schemas only —
versions written inside a stored body (a reference's `version`, a default-version pointer).

- **Nothing is renumbered.** `1.0.0-pkg.1.17.0+account` becomes `1.0.0`, so the version a component
  file or a reference names keeps its meaning.
- **Several builds of one artifact collapse onto one version.** They remain separate rows of that
  version, ordered by `VersionNo` in their old order; lookups read the highest, so `1.0.0` keeps
  resolving to the newest build, exactly as an artifact request did before.
- **What changes:** an instance pinned to an *older* build of an artifact that was later re-shipped with
  a different body now runs the newest body of that version.
- `DataHash` of a rewritten body is left as it was.

Runbook, per environment:

1. Stop every runtime host and worker of the domain (queued jobs and outbox messages that carry an old
   version string would name nothing afterwards; let them drain first).
2. Back up the database. The migration discards the package version and cannot be reverted.
3. Run the DbMigrator of this release.
4. Flush the component cache keys in Redis (`sys-*:{domain}:*`); old keys carry the old spellings.
5. Replace package-stamped versions anywhere outside the database: component references in other
   domains, client requests, default-version pointers written by pipelines.
6. Start the runtime.

**Outside this repository.** Whatever publishes a stamped version stops working against this runtime
and has to publish the file's own version instead:

- `VNext.Testing.Sdk` up to 0.0.6 (`LocalDomainPublisher`, repo vnext-integration-test) rewrites every
  version to `{v}-pkg.{package}+{domain}`; the publish is refused with `App:900008`, so the
  vnext-example integration tests cannot load their components until the SDK is released without it.
- vnext-example asserts stamped versions in places (`VersionPinLab`, the `RowSecurityLab` golden files)
  and its lab notes describe the stamp.

A `-pkg` row that the migration has not converted is not read as before: the suffix parses as a
pre-release, so the row sorts below its release and is reachable only by its verbatim spelling.

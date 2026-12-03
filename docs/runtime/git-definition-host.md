# Git Definition Host

A host that lets a domain team update the components loaded in its domain with a plain git client:
`git clone`, edit, `git commit`, `git push`. One repository per domain, one branch (`main`), no pull
requests. Project: `git/BBT.Workflow.Git.HttpApi.Host`. Code is the source of truth: `GitEndpoints`
(HTTP surface), `GitPushService` (what a push does), `GitRepositoryCache` (local repository),
`GitHistoryStore` and `RepositoryLayout` (Application), `DefinitionAppService.PublishBatchAsync`.

```
git clone http://<host>/<domain>.git
```

## Where things live

Nothing new is stored outside the runtime's existing tables.

| What | Where |
|---|---|
| Component versions | As always: an `InstancesData` row per version in the component's `sys-*` schema |
| Push history | The data rows of ONE instance with the reserved key `$git-history` in `sys-tasks`; revision `n` is the row with version `1.0.n` |
| Git objects | Inside each history row, as the pack that push added (base64) |
| The repository on disk | A cache (`Git:CacheRoot`). Every host rebuilds it by replaying the packs in revision order; deleting it loses nothing |

A component file is formatted by its author, and a stored body is `jsonb`, which keeps neither
whitespace nor member order. A git client needs the commit it pushed back byte for byte, so the objects
are kept in the history row; the component rows stay the publish target.

Keys starting with `$` are reserved for such runtime records: publish cannot create one and component
listings leave them out (`InstanceConstants.ReservedKeyPrefix`).

## The repository

```
Workflows/<key>/<key>.json          one major
Workflows/<key>/src/<Name>.csx      a script the component names by location
Workflows/<key>/v<major>/<key>.json several majors of the same key
Tasks/ Views/ Functions/ Extensions/ Schemas/ Mappings/ Agents/
```

The first request for a domain creates revision 1, the **baseline**: a root commit generated from the
components already loaded (the highest version of each major). A file is the component's publish
document with two differences from what the runtime stores:

- `version` is the **line**, `MAJOR.MINOR`. The runtime assigns the patch. `flowVersion` (the version
  of the `sys-*` flow) is kept as stored.
- a script the body refers to by location is a separate `.csx` file.

**References.** A reference to another component is kept as authored, and its form decides how it
behaves:

| Written | Meaning |
|---|---|
| `"version": "1.0.0"` | **Pinned.** The runtime uses exactly that version. When the pinned component gets a new patch in the same line, the runtime moves the pin to it (see below) |
| `"version": "1.0"` | Not pinned: always the newest `1.0.x`. The file is never touched |
| `"version": "1"` | Not pinned: always the newest `1.x.y` |

**Scripts.** The runtime stores a script inside the component body (`{ "location": "./src/X.csx",
"code": "<base64>" }`). In the repository the source is a real file next to the component and the
document keeps only `location`; reading the document back embeds the file again, so editing a `.csx`
and pushing publishes a new patch of the component that uses it. Left embedded in the document: a `REF`
script, an encoding other than base64 / `NAT`, a location outside the component's folder, and one
location shared by scripts with different source. A document may also keep its `code` inline.

A component is identified by `flow` + `key` + major, read from the file's content. The path is free:
files can be moved.

## What a push does

1. Only `refs/heads/main`, only a fast-forward of the current head. Another ref, a tag, a deletion or a
   rewritten history is refused.
2. Every component file of the pushed commit is read. The push is refused, with every problem listed,
   when a file is malformed, names another domain, names a script file that does not exist, when two
   files define the same component, or when the file of a published component is gone.
3. A component whose hash equals the one at the head revision is unchanged. The hash covers what a
   push publishes — `attributes` and `tags` (as a set) — so reformatting, reordering members or
   reordering tags publishes nothing, while adding or removing a tag publishes a new patch.
   `flowVersion` is not part of it: it is fixed when the component is first published.
4. Every changed component gets the next patch of the line its file names
   (`InstanceDataVersionComparer.NextPatch`): `1.0` → `1.0.0`, then `1.0.1`, ... A new line starts at `.0`.
5. **Pins follow.** Every file that pins a changed component at an exact version of the same line is
   rewritten to the new version, and its component is published again in the same batch (it gets its
   own next patch). That component is now changed too, so whoever pins IT follows, until nothing moves.
   A pin to another line stays (the component went from `1.0` to `1.1`: `1.0.3` is still what was
   asked for), and so does a reference into another domain. A rewritten file is saved in the
   repository's own formatting (two-space indent), whatever the author used.
6. `PublishBatchAsync` validates all of them, then writes them and the history row in **one
   transaction**, then casts them into the component cache and runs the publish-completed hooks. One
   invalid component, or a failure while recording the revision, publishes nothing.

The push answers when the components are stored and cast into the shared cache. Another host
(Orchestration, Execution) sees the new versions within its `ComponentCache:GenerationMemoSeconds`
window (5 seconds as shipped, see [Component Cache Generation Memo](component-cache-generation-memo.md)):
a flow started in the first seconds after a push can still get the previous patch.

The client sees the outcome as `remote:` lines:

```
remote: Revision 3 (release/rev-3)
remote:   sys-tasks/execute-transfer -> 1.0.1 (patch)
remote:       attributes.config.method: "POST" → "PUT"
```

A push of several commits is one revision: the difference between the old and the new head.

**When pins moved, the runtime commits.** Moving a pin changes a file, so the runtime adds one commit of
its own on top of the pushed one (author `vnext-runtime`) and `main` ends there. The push still
succeeds; the client is one commit behind and the output says so:

```
remote:   sys-tasks/pin-task -> 1.0.1 (patch)
remote:   sys-flows/pin-flow -> 1.0.3 (patch)
remote:       pinned reference moved: sys-tasks/pin-task: 1.0.0 → 1.0.1
remote: Pinned references were moved to the new versions in commit 3f2a9c1, on top of yours.
remote: Run `git pull` before your next change.
```

`git pull` is a fast-forward. A push made without it is rejected as usual (`fetch first`). An IDE's
"sync" does both.

## Revision packages

Every accepted push is a revision with a manifest and an archive; no npm package, no release page.

| Endpoint | Returns |
|---|---|
| `GET /{domain}/revisions` | The revisions, newest first |
| `GET /{domain}/revisions/latest`, `/{n}` | The manifest: commit, author, and every component with `version`, `hash`, `path`, `changed`, `level` (`none`/`patch`/`minor`/`major`/`new`), `reasons` |
| `GET /{domain}/revisions/latest/archive`, `/latest/files/{path}` | The same two below, for the newest revision |
| `GET /{domain}/revisions/{n}/archive` | `<domain>-runtime-rev-<n>.tgz`: `manifest.json` plus every component as the runtime loaded it (exact version, stored body) |
| `GET /{domain}/revisions/{n}/files/{path}` | One file as committed at that revision |

Each revision is also the read-only tag `release/rev-<n>`.

## When the history is rebuilt

Revisions and their tags are written once and never move, so a clone never conflicts with the server in
normal use. The exception is a history that starts over or goes back: the database restored from a
backup or copied from another environment, or the `$git-history` instance removed. The domain then
numbers its revisions again and every existing clone is foreign to it:

- `git pull` reports `refusing to merge unrelated histories`, or a conflicting `release/rev-<n>` tag
  (the same name now names another commit);
- a plain `git push` is rejected by the client itself (`fetch first`); a forced one reaches the host
  and is refused with `unrelated history` and the instruction to clone again.

There is nothing to repair in the old clone. **Clone again and re-apply the pending changes.** Nothing
published is lost: the components live in the runtime, and a new baseline is generated from them.

## Running it

The host references the Application and Infrastructure modules and publishes in process; it needs the
domain's database and a Dapr sidecar with the state and lock stores (component cache). It runs no
flows. The `git` executable must be on the path (the image installs it). Settings, section `Git`:
`CacheRoot`, `GitExecutable`, `MaxPushBytes` (default 50 MB), `CommandTimeoutSeconds`, `PublicBaseUrl`.

Locally `etc/docker/run-docker.sh up <domain>` starts it with the other hosts: port `4601 + offset`,
app-id `vnext-git` (`vnext-<domain>-git` for an offset domain), sidecar `vnext-git-dapr` on
`46110` / `46111` for core. The sidecar's components (`etc/git/dapr/components`) use the same state and
lock stores, with the same key prefix, as orchestration's, so both hosts see one component cache.
`git clone http://localhost:4601/core.git`.

## Not there yet

- **No authentication.** Anyone who reaches the port can clone and push. Keep the host behind the
  internal gateway.
- A component published outside git (`wf`, a package install) after the baseline is not picked up by
  the repository.
- A pin is not checked against what is published: a reference to a version that does not exist is
  accepted and fails when the flow runs.
- A component loaded outside git keeps whatever its body says until it is pushed; pins are moved only
  in files of the repository.
- No delete and no rename of a published component.
- Two hosts are serialized by the revision row, not by a lock: the slower of two concurrent pushes is
  refused with "fetch and push again".
- Not wired into the `dev` / `stage` compose files, the image workflows or the Helm chart.

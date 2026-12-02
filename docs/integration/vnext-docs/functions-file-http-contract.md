---
product: vnext-docs
milestone: v0.0.108
status: pending
---

# `functions/file` HTTP contract — Handoff for vnext-docs

## Context

- vNext issue: https://github.com/burgan-tech/vnext/issues/1264 (source: vnext-client-sdk-core#183)
- vNext PR: the one that adds this file (branch `1264-fix-functions-file-http`)
- Milestone: v0.0.108

## What changed in the runtime

- **Caching.** `GET …/functions/file` answers `Cache-Control: private, no-cache` (it was
  `private, max-age=31536000, immutable`). A client may keep the bytes but must revalidate before every use; the
  revalidation runs `queryRoles` and `x-roles` again, so on its next request a caller whose role was revoked gets
  `403`/`404` and no bytes. Nothing is promised about a copy already on the device or about what a browser shows from
  its history.
- **Read-only.** `POST`, `PATCH` and `DELETE` on a built-in system function (`state`, `view`, `data`, `schema`,
  `extensions`, `authorize`, `permissions`, `instance-correlation`, `master`, `catalog`, `tasks`, `actions`,
  `agent-runs`, `file`, and the domain-level `human-task`) answer `405` `Function:800003` with an `Allow` header.
  They used to be answered like a `GET`. **Breaking.**
- **Missing object.** When the store answers that a referenced file's object does not exist, the read answers `404`
  `Instance:100056` (`FileObjectMissing`) instead of `503`. It means "do not auto-retry", not "proven deleted". `404`
  `Instance:100049` keeps its meaning (not referenced, or hidden from the caller); `503` `Instance:100047` stays the
  outage.
- **`HEAD` and validators.** `HEAD` is answered from the stored handle and does not prove the object still exists.
  `Last-Modified` is sent (the time the data version carrying the handle was written, not the file's own time);
  `If-Modified-Since` is honoured only without `If-None-Match`; a failed `If-Unmodified-Since` / `If-Match` is `412`.
- **OpenAPI.** `GET|HEAD …/functions/file` is listed, as a binary response.

Source of truth: `docs/runtime/file-storage.md` (sections "functions/file", "A missing object is not an outage",
"Write verbs on system functions"), `docs/contracts/api-and-service-contracts.md`,
`vnext-meta/unreleased/functions-file-http-contract.json`.

## What this product must do

- Client consumption, file download page: the cache header and what it does and does not promise; send
  `If-None-Match` with the handle's `eTag` **in double quotes**; prefer the `ETag` over a date precondition.
- Client consumption, error handling: tell the two `404`s apart by the error code; stop retrying on `Instance:100056`
  and show the document as unavailable; keep retrying on `503` `Instance:100047`.
- System functions page: built-in functions are `GET` only (`GET` and `HEAD` for `file`); the `405` answer and its
  `Allow` header.
- Release notes / migration: the breaking 405 change; copies cached before the upgrade keep their one-year lifetime in
  the browser that holds them.
- Operations: S3 needs `s3:ListBucket` for a missing object to be recognised; a burst of log `20524` across many files
  is a configuration problem (key prefix, bucket, mount), not many deleted documents.

## Contract and examples

Use the status/code table and the header list of `docs/runtime/file-storage.md` § `functions/file` as they are.
Error bodies are ProblemDetails; the code is the last two path segments of `type`
(`…/404/notfound/Instance/100056`, `Function:800003`).

## Acceptance

- The pages above exist and their status codes, error codes and headers match `docs/runtime/file-storage.md`.
- The migration note names the 405 change as breaking.

## Out of scope

- Client SDK (DocViewer / FilePicker) behaviour; it follows the vnext-client-sdk-core release.
- A `no-store` cache policy: under discussion (council session 2026-11-27, awaiting the Chair), not part of this change.

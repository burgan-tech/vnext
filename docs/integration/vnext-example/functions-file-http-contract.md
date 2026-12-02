---
product: vnext-example
milestone: v0.0.108
status: pending
---

# `functions/file` HTTP contract — Handoff for vnext-example

## Context

- vNext issue: https://github.com/burgan-tech/vnext/issues/1264
- vNext PR: the one that adds this file (branch `1264-fix-functions-file-http`)
- Milestone: v0.0.108

## What changed in the runtime

`GET …/functions/file` no longer answers `Cache-Control: private, max-age=31536000, immutable`: it answers
`private, no-cache` and adds `Last-Modified`. Write verbs on built-in system functions answer `405`. A referenced file
whose object the store does not have answers `404` `Instance:100056` instead of `503`. `HEAD` is answered from the
handle. Source of truth: `docs/runtime/file-storage.md`.

## What this product must do

- `tests/Core.IntegrationTests/Tests/FileOffloadLab/FileOffloadLabTests.cs`,
  `FileFunction_ServesTheBytes_WithTheContractHeaders`: it asserts `cache.MaxAge == 31536000` and the `immutable`
  extension, so it **fails against this runtime**. Assert `private` + `no-cache` and no `max-age` instead, and that
  `Last-Modified` is present.
- The same folder's `README.md` row for that test names the old header: update it.
- Extend the existing `FileOffloadLab` scenario rather than adding a new one (the repo's rule), with:
  - a write verb on `functions/file` → `405`, `Allow: GET, HEAD`, body type `Function:800003`;
  - after `lock`, a caller without `fo.reader` revalidating with the current `ETag` → `403`, not `304`;
  - `HEAD` → `200` with `Content-Length` = the handle's `size` and no body;
  - the object removed from the blob folder → `GET` `404` `Instance:100056`, `HEAD` still `200`.
- `TEST-SCENARIOS.md`: update the `FileOffloadLab` row in the same commit.

## Contract and examples

The requests and answers of a local-runtime run of exactly these steps (flow `core/fo-flow`, binding
`vnext-blob-local`) are in the PR description under Test Plan.

## Acceptance

- `FileOffloadLab` is green against a runtime built from the vNext PR's commit, including the new cases.

## Out of scope

- An S3 binding in the lab; cross-domain file reads (`file-offload-xd`), which this change does not alter.

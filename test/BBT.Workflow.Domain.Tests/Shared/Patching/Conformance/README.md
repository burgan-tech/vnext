# JSON Patch conformance suite (vendored)

`tests.json` and `spec_tests.json` are copied unchanged from
[json-patch/json-patch-tests](https://github.com/json-patch/json-patch-tests) at commit
`2a928f9044aad35c74e2788d498bcf2c6b91adea` (2025-02-21), to check the in-house RFC 6902 engine in
`src/BBT.Workflow.Domain/Shared/Patching` (vnext#1233).

| File | SHA-256 |
|---|---|
| `tests.json` | `de3dce3d0d5029fed83007e50b54607750dd3d1478d3c59ca35fdc18fb1a04ae` |
| `spec_tests.json` | `a26b050292207033e5cccc5d6102b7bd6f8add7db0d0680e5d46a7ecf40a8c7b` |

`JsonPatchConformanceTests` runs every enabled record:

- `add` / `remove` / `replace` only → the expected document, or a refusal when the record expects an error.
- a record using `test`, `move` or `copy` → refused as unsupported: this platform accepts only the three operations above.
- a record targeting the whole document (`path: ""`) → refused: instance data is always an object and is never replaced whole.

Do not edit the JSON files. To update them, copy the new upstream files, update the commit and the hashes above, and keep this
notice.

## License

The suite is distributed under the Apache License, Version 2.0, with this notice (from the upstream README):

```
   Copyright 2014 The Authors

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
```

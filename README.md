# tron-runner-sdk

Public runner SDKs for [Tron](https://github.com/umbra-yurei/tron), one package per language, all generated from
one published protocol schema and held to one conformance suite.

| Path | What it is |
| --- | --- |
| `protocol/` | Vendored copies of Tron's served runner protocol (`asyncapi.json`) and REST contract (`tron.openapi.json`) |
| `contract/` | The language-neutral [thin-SDK contract](contract/sdk-contract.md) and the authored adapter protocol schema |
| `tools/` | Reproducible generation (`generate.ts`) and drift checks (`sync-protocol.ts`) |
| `packages/<language>/` | Each SDK; its `generated/` message bindings and recorded protocol version are emitted, never hand-written |
| `packages/typescript/` | `@cruma-io/tron-runner`: build with `npm run build:typescript`, test with `npm run test:typescript` |
| `packages/dotnet/` | The `Cruma.Tron.Runner` and `Cruma.Tron.Runner.Hosting` NuGet packages, their tests and the conformance adapter (`npm run build:dotnet-adapter`, `npm run test:dotnet`) |
| `examples/dotnet/aspnetcore-worker/` | A runnable ASP.NET Core app using `Cruma.Tron.Runner.Hosting`; CI builds it |
| `RELEASES.md`, `docs/RELEASING.md` | Released versions with the protocol version each supports, and how a release is cut |
| `conformance/` | The shared [conformance suite](conformance/README.md) and a reference adapter |

Needs Node >= 22.18 (it runs the TypeScript tooling directly).

```sh
npm ci
npm run generate          # rewrite every package's bindings from protocol/asyncapi.json
npm run check             # CI: fail on stale generated output, type-check tooling and harness, then run the ADR-2 gate
npm run check:adr2        # the ADR-2 structural gate on its own (see below)
npm run sync:protocol     # refresh protocol/ from a Tron checkout (TRON_DIR=../tron) or a running one (TRON_URL=...)
npm run check:bindings    # build each language's generated bindings with its own toolchain and round-trip sample messages
npm run check:protocol    # fail if protocol/ has drifted from Tron
npm run conformance       # run every adapter against a real Tron; see conformance/README.md
npm run conformance:release   # the release gate: packed SDKs, containerised Tron, over wss://; see docs/RELEASING.md
```

The Python SDK's checks are `mypy` and `pytest` in `packages/python` (CI job `python-sdk`); see
[`packages/python/README.md`](packages/python/README.md). Its conformance adapter runs from a virtualenv at
`packages/python/.venv`: `python3 -m venv packages/python/.venv && packages/python/.venv/bin/pip install -e 'packages/python[dev]'`.

`check:protocol` and `conformance` need Tron (a checkout or a running dev-mode instance), so CI runs `check`, `check:bindings --require-all` (which needs Rust, Python, Go and .NET toolchains; locally a language whose toolchain is missing is skipped) and each package's own build and tests.

## ADR-2: typed JSON only

`npm run check:adr2` fails if any script in the repository, tests and conformance tooling included, handles a JSON
document of known shape without the generated decoders (`Convert.toX` / `Convert.xToJson`): `JSON.parse` or `.json()`,
an `any`/`unknown` value that is cast or probed field by field, an ad-hoc `{ type: string }` tag record, a hand-written
JSON string, or `JSON.stringify` of a literal. It reads types from the compiler, so aliasing or wrapping does not hide a
violation. Genuinely opaque passthrough and schema-generation inputs may carry an `adr2-opaque` exception comment with a
reason (see `tools/adr2-gate/gate.ts`); the number of exceptions is capped in `tools/check-adr2.ts`, so adding one is a
visible change. Only the generator's exact output (the paths `tools/render.ts` emits) is exempt; any other script, even one inside a `generated/` directory, is scanned, and a generated tag probe's undeclared fields cannot be read. The gate's own tests are in `tools/adr2-gate/`.

The same command scans every Go, Python, C# and Rust file, tests and tooling included (`tools/adr2-gate/foreign.ts`):
Go `map[string]any` / `interface{}`, Python `json.loads` into a dict (handing it straight to a generated `*from_dict`
is the typed path), C# `JsonDocument` / `JsonNode` / `JsonElement`, Rust `serde_json::Value` / `json!`, and, in Go, C#
and Rust, a hand-written JSON literal (an object, array or `"key": value` member, however it is quoted) or a string
replacement inside serialized JSON. The code is lexed first, so comments never count and every quoting style does.
Findings that already existed are counted per language in `EXPECTED_DEBT` in `tools/check-adr2.ts`: a new one fails
the gate, and removing one fails it until the count is lowered in the same diff. The `adr2-opaque` marker works there
too, on the line it ends or the next line of code, and counts toward the same exception cap.

## Updating the protocol

1. `npm run sync:protocol` pulls Tron's current documents into `protocol/`.
2. `npm run generate` re-emits every package's bindings, including its `PROTOCOL_VERSION`.
3. Commit all of it. A package whose generated output is stale fails `npm run check`.

Generation uses [quicktype](https://quicktype.io) (version pinned in `package.json`) for all five languages, so a
change to Tron's frame types reaches every SDK the same way.

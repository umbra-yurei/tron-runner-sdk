# Conformance suite

One runner (`run.ts`) drives every registered SDK adapter through the same cases against a **real Tron**: the
documented local stack (`make db-up` + `make dev` with `AUTH_MODE=dev`) or an already running dev-mode Tron.
It creates users, worker keys and jobs through Tron's REST API with a client generated from Tron's own OpenAPI
contract (`generated/tron-api.d.ts`), so there is no second server fixture and no hand-written wire shape.

## Running

```sh
npm ci
npm run conformance                                    # starts Tron from ../tron (TRON_DIR), tears it down after
TRON_URL=http://127.0.0.1:8090 npm run conformance     # attach to a running AUTH_MODE=dev Tron instead
npm run conformance -- --adapter reference-typescript --scenario drains
npm run conformance -- --list
npm run conformance -- --concurrency 1                # cases run 8 at a time by default; 1 runs them strictly in order
```

Adapters that need a build step are built first: `npm run build:dotnet-adapter` for `dotnet` (.NET 8 SDK).

Environment: `TRON_URL` (attach), else `TRON_DIR` (default `../tron`), `TRON_PORT` (default 8090) and `DATABASE_URL`
(default Tron's local Postgres). Starting Tron needs a container engine for its Postgres and Tron's Rust toolchain;
the first start compiles Tron. Tron's server log goes to `conformance/.run/tron.log`.

## Release gate

`npm run conformance:release` is the run that decides whether a release may be tagged ([`docs/RELEASING.md`](../docs/RELEASING.md)).
It differs from `npm run conformance` in three ways that each close a hole a source-tree, plain-`ws://` run leaves open:

- **Packed artifacts.** It exports the release commit with `git archive`, packs each SDK as it is published (`cargo package`,
  `npm pack`, a wheel, `dotnet pack`, a Go module zip served from a `file://` module proxy) and builds each SDK's adapter
  against that artifact: the Rust adapter depends on the unpacked `.crate`, the TypeScript adapter's SDK import is redirected
  to the package installed from the `.tgz` (`artifact-redirect.ts`), Python runs in a venv with only the wheel, .NET restores the
  `.nupkg` from a local feed, and Go requires the module by version from the zip. Each stager then checks the SDK really
  resolved from the artifact, and the run prints every artifact's sha256.
- **TLS.** Tron listens on plain HTTP inside its container, as in deployment, behind a TLS terminator (`tls.ts`) with a
  certificate from a throwaway CA (`mkcerts.go`) that is created for the run and deleted with it. Every SDK is told to trust that
  CA through its normal hook: `SSL_CERT_FILE` for Python, Go, .NET and the Rust adapter (which passes it to the SDK's public
  `RunnerBuilder::trust_root`), `NODE_EXTRA_CA_CERTS` for Node. The harness's own WebSocket proxies (reconnect, held frames) serve the
  same certificate, so those cases cross TLS too.
- **A pinned Tron, built and run in containers.** `pin.ts` names the commits of Tron and the three repositories its Cargo path
  dependencies live in (`umbra-auth`, `cruma-web-api`, `cruma-contracts`), and the Postgres image. They are exported with `git archive` and built by
  `Containerfile.tron` (backend only), then started with `AUTH_MODE=dev` next to Postgres on a private podman network. The pin is
  the Tron the release targets: the one production runs, or, for a release that needs a newer Tron, the commit production is
  about to deploy (publish only once it serves it); move it in a commit that says so. The host needs `git`, `podman`, Node 22,
  and the toolchains of the SDKs (`cargo`, `python3` with `venv`, `npm`, `dotnet`, `go`); the sibling checkouts default to `../tron`,
  `../umbra-auth`, `../cruma-web-api`, `../cruma-contracts` (`TRON_DIR`, `UMBRA_AUTH_DIR`, `CRUMA_WEB_API_DIR`,
  `CRUMA_CONTRACTS_DIR`). The first run builds Tron's image (a few
  minutes); later runs reuse it.

`--ref <commit|tag>` proves another commit (without it the committed `HEAD` is used and a dirty tree is refused, because the run
proves what will be tagged); `--only rust,go` and `--scenario <substring>` narrow the run for iteration only; `--keep` keeps the
work directory, which is kept on failure anyway, in `conformance/.run/release/<run>/` with one log per step.

## Cases

authentication and announce; typed failure for a bad token and an unreachable Tron; reconnect after a dropped
connection; handler-filtered delivery; two handlers on one runner each receiving the delivery for their own `handler_key`; accept + `Ok`; accept + `Err`; restart between accept and report;
`wrong_secret`, `not_in_flight` and `delivery_timed_out` rejections; an `announced` answer whose per-job outcome status or refusal reason the SDK does not know (the proxy rewrites Tron's real answer; the runner must stay connected and serve the job); run state: the attempt number and the recorded state on a retry that lands on another runner, a recorded checkpoint, and the `too_large`, `superseded` and `not_single_runner` refusals; graceful drain (in-flight work finishes and its report acknowledgement arrives, with the proxy holding the acknowledgement, before `stopped`). The suite has no capacity cases: it does not test how many deliveries
Tron sends a runner at once, or any other part of Tron's capacity-aware dispatch.

Not covered black-box: `unknown_delivery` (either direction) and `already_resolved`, which an SDK cannot provoke
against Tron without forging frames; Tron's own `backend/tests/it/runner_protocol.rs` suite covers them.

## Writing an adapter

An adapter is a process. The harness writes one JSON command per line to its stdin and reads one JSON event per line
from its stdout (diagnostics go to stderr). The messages are defined once, in
[`../contract/adapter-protocol.schema.json`](../contract/adapter-protocol.schema.json), and generated into every
package by `npm run generate` — an adapter decodes and encodes them with its own generated bindings.

Contract for each message is in the schema's descriptions. In short:

1. On launch, write `ready` (SDK version, supported protocol version).
2. On `start`, build the SDK with the given URL, token, handlers (each a scripted `Ok`/`Err` reply after
   `delay_ms`), capacity and secret store (`file` is the SDK default; `tampered` and `retaining` wrap it), connect,
   and write `connected` (and again after every reconnect) or `connect_failed`. When `start` carries `labels`, give
   them to the SDK's labels option; every adapter must support it. When a handler script carries a `declaration`, pass it
   to the SDK's declaration option beside that handler (only adapters that declare the `declarations` capability are
   sent them).
3. Write `handler_invoked`, `delivery_accepted`, `report_recorded`, `accept_refused` and `report_rejected` as the SDK
   goes. An `error` event means the SDK failed outside the typed paths and fails the scenario.
4. `list_pending` -> `pending`; `report_pending` reports an earlier accepted delivery from the secret store. `checkpoint` records
   a run state for an accepted delivery and is answered by `checkpoint_recorded` or `checkpoint_refused`; only adapters that
   declare the `run_state` capability are sent it, and they also put `attempt` and `state` on `handler_invoked`.
5. `stop` drains — every accepted delivery's report is acknowledged or rejected by Tron before `stopped` — then exits 0.

Incoming frames and commands are decoded with a generated tag probe (`Convert.toServerFrameTag`, `toAdapterCommandTag`)
that reads only `type`, then dispatched to the generated decoder for that kind; there are no hand-written shapes.

The Python adapter (`adapters/python/adapter.py`) uses the SDK's public API, so it needs the package's
virtualenv first: `python3 -m venv packages/python/.venv && packages/python/.venv/bin/pip install -e 'packages/python[dev]'`.

Register it in [`adapters.json`](adapters.json) (`name`, `command`, `cwd` relative to the repository root, and an optional `build` command the runner executes once from `cwd` before launching: a compiled SDK builds its adapter there, because a `go run`/`cargo run` wrapper would leave an orphan child when the harness kills the adapter, and optional `capabilities`). A
scenario that needs an optional SDK feature names the capability it requires (`AdapterCapability` in the schema: scheduled
`declarations`, `manual_declarations` or `run_state`); it runs for adapters that declare that capability and is printed as `skip … (skipped by capability)`
for the rest, and the closing line counts the skipped cases. The release run takes each packed adapter's capabilities
from this file. Before the first case the harness also asks the Tron under test which capabilities it speaks
(`server-support.ts`: it announces an empty `jobs` list on a fresh worker key, and `announced` means Tron takes
declarations; a manual job and a checkpoint for an unknown delivery probe the other two) and prints the answer. A scenario that requires a capability also needs Tron to support it, unless it
names that capability in `serverLacks`, in which case it runs only against a Tron without it: so the same suite
proves the declaration fallback against an older Tron and the declaration scenarios against one that takes them, and the
release run proves whichever the pinned Tron is. The
reference adapter in `adapters/reference/` implements all of this on Node's WebSocket and is what keeps the harness
itself tested.

## Registered adapters

- `reference-typescript` — the reference adapter in `adapters/reference/`. It implements `run_state`, but no adapter in
  `adapters.json` declares that capability until an SDK exposes run state, so its scenarios are skipped by default. To run them,
  copy the reference adapter's entry to another file, add `run_state` to its `capabilities`, and pass the file with `--registry`.
- `python` — `conformance/adapters/python/adapter.py`, over the public API of `cruma-tron-runner`; it needs the virtualenv at
  `packages/python/.venv` described above.
- `rust` — `packages/rust/conformance-adapter`, a binary over the public API of the `cruma-tron-runner` crate. The harness
  starts it with `cargo run`, and an adapter must write `ready` within seconds, so build it once first:
  `cargo build --manifest-path packages/rust/Cargo.toml -p cruma-tron-runner-conformance-adapter`.
- `go` — `packages/go/conformance/adapter`, a binary over the public API of the Go module. Its `build` step compiles it to `packages/go/.bin/conformance-adapter` before each run (needs Go 1.23+).

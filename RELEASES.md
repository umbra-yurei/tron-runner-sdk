# Release notes

Every SDK release declares the runner protocol it speaks: `protocol_version` is what the SDK announces to Tron, and
the document version is the `version` of the AsyncAPI document (`protocol/asyncapi.json`) its bindings were generated
from. Both are emitted into each package by `npm run generate`, so the table below can be checked against
`packages/*/.../generated/protocol_version.*`. How to cut a release is in [`docs/RELEASING.md`](docs/RELEASING.md).

| SDK | Registry name | Version | Runner protocol | AsyncAPI document | Git tag | Published |
| --- | --- | --- | --- | --- | --- | --- |
| Rust | `cruma-tron-runner` (crates.io) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| Python | `cruma-tron-runner` (PyPI) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| TypeScript | `@cruma-io/tron-runner` (npm) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| .NET | `Cruma.Tron.Runner` (NuGet) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| Go | `github.com/umbra-yurei/tron-runner-sdk/packages/go` | 0.2.0 | v1 | 0.1.0 | `packages/go/v0.2.0` | 2026-12-01 |

The "Published" column holds the publish date (UTC); the commit that follows each publish fills it in.

## 0.2.0

All five SDKs, one version. New public API: runner labels. A runner can be given labels (for example `env=prod`), which
it announces to Tron on the first connection and again on every reconnect; Tron delivers a job that requires labels
only to a runner carrying all of them. The option is `RunnerBuilder::labels` (Rust), `labels=` (Python), `labels`
(TypeScript), `Labels` (.NET) and `Config.Labels` (Go).

Labels are optional. A runner that is not given labels sends the same announcement as 0.1.x, carries no labels and
receives only jobs that require none, so upgrading without setting labels changes nothing. A label must be one the
worker key's `allowed_labels` permit; Tron refuses an announcement with any other label, and the SDK surfaces that as
a typed `announcement_rejected` error (violation `invalid_announcement`) without retrying. Labels need a Tron with the
runner-label contract (v0.1.18 or later); an older Tron refuses a labelled announcement.

The runner protocol stays v1 and the AsyncAPI document 0.1.0. Every adapter passes the label conformance cases; the
release gate ran against the Tron production deploys (v0.1.18).

## Rust 0.1.1

Rust only; the other four SDKs stay at 0.1.0 and the protocol is unchanged (v1, AsyncAPI document 0.1.0). Fixes a panic on the first
`wss://` connection: 0.1.0 enabled rustls without selecting a crypto provider, so every connection to an `https://` Tron
ended in "Could not automatically determine the process-level CryptoProvider". The SDK now builds an explicit rustls
configuration with the `ring` provider and the bundled root certificates, and a test performs a real TLS handshake. 0.1.0
is yanked (`cargo yank --version 0.1.0 cruma-tron-runner`), so new dependents resolve to 0.1.1.

New public API: `RunnerBuilder::trust_root(CertificateDer<'static>)` trusts an extra root certificate (DER) in addition to
the bundled public roots, for a Tron served under a private certificate authority. The conformance harness uses it to
connect over `wss://` to a local Tron.

The TypeScript package also has a `0.0.0-stage` placeholder on npm from the staged-publish attempt; `latest` is 0.1.0.

## 0.1.0

First release of all five SDKs. Each connects with a worker API key, announces its handler keys, accepts each delivery
immediately, persists the delivery's one-time secret before running the handler, reports exactly one `Ok` or `Err`,
reconnects after a dropped connection and drains in-flight work on stop. Conformance against a real Tron is described in
[`conformance/README.md`](conformance/README.md).

Each delivery is routed by the work frame's `handler_key` (protocol v1) to the handler registered under that key, so one
runner can register several handlers on one connection. A key with no registered handler is refused with a typed
`unknown_handler` error. Every adapter passes the two-handler routing case of the conformance suite.

`concurrency_capacity` is optional in the protocol (Tron defaults an omitted value to 1), but every SDK still announces
it, so a 0.1.0 runner is accepted by Tron versions that require the field as well as by current ones.

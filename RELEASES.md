# Release notes

Every SDK release declares the runner protocol it speaks: `protocol_version` is what the SDK announces to Tron, and
the document version is the `version` of the AsyncAPI document (`protocol/asyncapi.json`) its bindings were generated
from. Both are emitted into each package by `npm run generate`, so the table below can be checked against
`packages/*/.../generated/protocol_version.*`. How to cut a release is in [`docs/RELEASING.md`](docs/RELEASING.md).

| SDK | Registry name | Version | Runner protocol | AsyncAPI document | Git tag | Published |
| --- | --- | --- | --- | --- | --- | --- |
| Rust | `cruma-tron-runner` (crates.io) | 0.3.0 | v1 | 0.1.0 | `v0.3.0` | 2026-12-22 |
| Python | `cruma-tron-runner` (PyPI) | 0.3.0 | v1 | 0.1.0 | `v0.3.0` | 2026-12-22 |
| TypeScript | `@cruma-io/tron-runner` (npm) | 0.3.0 | v1 | 0.1.0 | `v0.3.0` | 2026-12-22 |
| .NET | `Cruma.Tron.Runner` (NuGet) | 0.3.0 | v1 | 0.1.0 | `v0.3.0` | 2026-12-22 |
| .NET hosting | `Cruma.Tron.Runner.Hosting` (NuGet) | 0.3.0 | v1 | 0.1.0 | `v0.3.0` | 2026-12-22 |
| Go | `github.com/umbra-yurei/tron-runner-sdk/packages/go` | 0.3.0 | v1 | 0.1.0 | `packages/go/v0.3.0` | 2026-12-22 |
| Rust | `cruma-tron-runner` (crates.io) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| Python | `cruma-tron-runner` (PyPI) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| TypeScript | `@cruma-io/tron-runner` (npm) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| .NET | `Cruma.Tron.Runner` (NuGet) | 0.2.0 | v1 | 0.1.0 | `v0.2.0` | 2026-12-01 |
| Go | `github.com/umbra-yurei/tron-runner-sdk/packages/go` | 0.2.0 | v1 | 0.1.0 | `packages/go/v0.2.0` | 2026-12-01 |

The "Published" column holds the publish date (UTC); the commit that follows each publish fills it in.

## 0.3.0

All five SDKs, one version. New public API: job declarations. A handler can be registered together with the scheduled
job that runs it (cron with a seconds field, time zone, overlap policy, retries, missed-run handling, delivery mode and
timeouts, and which events notify). The runner sends its declarations in its announcement on every connection, and Tron
creates the job, or brings it back in line with the declaration, as a job managed by code whose declared fields are locked
in Tron's UI. The option is `RunnerBuilder::on_job` (Rust), `job=JobDeclaration(...)` on `register` or `@runner.handler`
(Python), the third argument of `handle` (TypeScript), a `JobDeclaration` as the third argument of `Handle` (.NET) and
`tronrunner.WithJob(JobDeclaration{...})` on `Runner.Handle` (Go).

Tron answers each declaration separately: `applied`, `unchanged`, `refused` with a typed reason, or `conflict` when
another live runner declares the same job differently. Each answer is logged (a refusal or conflict as a warning) and
handed to the caller: `Event::JobDeclared` (Rust), `on_job_declared` (Python), the `jobDeclared` event (TypeScript),
`JobDeclared` (.NET) and `Hooks.OnJobDeclared` (Go). A refused or conflicting declaration changes no job and never stops
the runner. A status or refusal reason the SDK does not know arrives as an unknown value, is logged and never fails the
connection.

Declarations are optional. A handler registered without one is announced exactly as in 0.2.x, so upgrading without
declaring anything changes nothing. Declarations need a Tron that takes them (the release after v0.1.18). Against an
older Tron, which does not answer them, the runner announces its handlers without declarations, logs `declarations not
supported by this server` once as a warning (Rust also emits `Event::DeclarationsUnsupported` once) and serves every
handler as usual; no job is created.

.NET gains a second package, `Cruma.Tron.Runner.Hosting`, released in lockstep with `Cruma.Tron.Runner` from the same
tag. `services.AddTronRunner(configuration.GetSection("Tron"))` binds and validates the runner's options at startup,
runs the runner as a hosted service that connects in the background, reports deliveries an earlier process left
unreported and finishes in-flight runs on shutdown, and declares `[TronJob]` classes (`ITronJob` or `IPlainTronJob`)
that are resolved from a fresh DI scope for every run. `app.MapTronJob(name, cron, delegate)` declares a job from a
delegate whose other parameters come from the run's DI scope. Every job's effective cron (a `Tron:Jobs:<name>:Cron`
override, else the attribute's) is checked against Tron's cron grammar at startup, and an expression Tron would refuse
fails startup with an `OptionsValidationException`. `Tron:Enabled=false` turns the runner off without code changes. A
runnable ASP.NET Core sample is in `examples/dotnet/aspnetcore-worker/`.

.NET declares manual-only jobs, which have no schedule and run only when triggered: `new JobDeclaration { Manual = true }`
instead of `Cron` (`Cron` is no longer `required`; a declaration with neither or both throws `ArgumentException` from
`Handle`), `[TronJob("name", Manual = true)]`, and `app.MapTronJob(name, TronSchedule.Manual, delegate)` beside
`TronSchedule.Cron(expression)`. Manual is never implied: a hosted job with neither a cron nor `Manual` fails startup
validation. `Tron:Jobs:<name>:Cron` turns a manual job into a scheduled one per deployment and
`Tron:Jobs:<name>:Manual=true` does the reverse. A cron declaration is sent byte for byte as before, so its job and
declaration hash are unchanged. A manual declaration needs a Tron that takes them (v0.1.31 or later). To an older Tron
the runner announces its cron declarations without the manual ones and reports each manual one as refused (logged,
raised through `JobDeclared`, seen by the health check); every handler is still served.

.NET handlers see which attempt of the run they are and can keep a small state that survives retries on any runner.
`Delivery` gains `Attempt` and `State`, `RunnerClient.CheckpointAsync(deliveryId, state)` returns once Tron has stored the
new state, and `Outcome.WithState(state)` sends a final one with the report. In a hosted job they are `context.Attempt` and the
typed `context.State.GetAsync<T>()` / `SetAsync<T>(value)`, with `JsonTypeInfo<T>` overloads for trimming and native AOT, and
`TronJobInvoker` can seed both to test a resume. A refused state is a `CheckpointRefusedException` with the typed reason and
costs neither the connection nor the result. All of it is additive: `Delivery`'s and `ReportReceipt`'s constructors are
unchanged. Run state needs Tron v0.1.34 or later; against an older one `Attempt` is 1, `State` is `null`, a checkpoint throws
`RunStateNotSupportedException` and a final state is dropped while the result is recorded.

`Cruma.Tron.Runner` also gains connection state, for health checks: `RunnerClient.IsConnected` is `true` while a
session is announced and `false` while reconnecting, and `RunnerClient.SessionLost` is raised with the session id when
an announced session drops, before the runner reconnects. Stopping or disposing the runner raises no `SessionLost`.
Both are additive; existing callers see no change.

The runner protocol stays v1 and the AsyncAPI document 0.1.0. Every adapter passes the declaration conformance cases;
the release gate ran against Tron v0.1.35 at `0595d8c`, a release that takes manual declarations (v0.1.31 or later).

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

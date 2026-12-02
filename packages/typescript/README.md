# @cruma-io/tron-runner

Runner SDK for [Tron](https://github.com/umbra-yurei/tron), the scheduling service. A runner connects with a worker
API key, announces the handlers it can run, and Tron pushes work for jobs whose handler key it announced. The SDK
accepts each delivery immediately, persists the one-time delivery secret, runs your handler and reports `Ok` or `Err`.

Needs Node 22 or newer (it uses the built-in `WebSocket`). No runtime dependencies.

```sh
npm install @cruma-io/tron-runner
```

<!-- tron-runner-example:start -->
```ts
import { FileSecretStore, ok, Runner } from "@cruma-io/tron-runner";

const runner = new Runner({
  url: process.env.TRON_URL!,
  token: process.env.TRON_WORKER_KEY!,
  secretStore: new FileSecretStore(process.env.TRON_SECRET_DIR!),
});

runner.handle("send-report", (delivery) => {
  // Ok marks the run succeeded and Err marks it failed; both carry a message.
  return ok(`sent the report for ${delivery.jobName}`);
});

await runner.start();
// ... keep the process alive; when it is told to shut down:
await runner.stop(); // finish in-flight work, report it, then close
```
<!-- tron-runner-example:end -->

## What it does

- **Connects and reconnects.** `start()` rejects with `AuthenticationFailedError`, `AnnouncementRejectedError` or
  `UnreachableError`. After a successful start a lost connection is re-established with exponential backoff (100 ms,
  doubling, capped at 5 s), authenticating and announcing again; `connected` is emitted for every new session.
- **Announces** the registered handler keys, the capacity, the optional display name and runner version, the SDK
  version and the protocol version it was generated for (`PROTOCOL_VERSION`).
- **Carries labels** when you pass `labels` (for example `labels: ["env=prod"]`). They are announced on the first
  connection and again on every reconnect. Tron only delivers a job that requires labels to a runner carrying all of
  them. Each label must be one the worker key allows: Tron refuses an announcement with any other label, and `start()`
  rejects with an `AnnouncementRejectedError` whose `reason` is `invalid_announcement`. Without `labels` the runner
  announces no labels and only receives jobs that require none.
- **Accepts on delivery**, before running the handler, so the accept deadline is met. A refusal is an
  `AcceptRefusedError` (with the closed `reason`) on the `error` event and the handler is not run.
- **Persists the delivery secret** through a `SecretStore` before the handler starts, and deletes it once Tron
  records the report. `FileSecretStore` keeps one `0600` file per delivery in a directory you choose; implement
  `SecretStore` to use a database or secret manager instead.
- **Reports** the handler's `ok(message)` or `err(message)` (a handler that throws is reported as `err`). A rejected
  report is a `ReportRejectedError` and is not retried; the secret is kept. After a restart,
  `runner.pendingDeliveries()` lists the deliveries whose secret the store still holds and
  `runner.reportPending(deliveryId, outcome)` reports one.
- **Drains** on `stop()`: no new work is taken, running handlers finish, Tron answers their reports, then the
  connection closes.

A runner can register any number of handlers. Each `work` frame names the handler key it was dispatched for, and the
SDK runs the handler registered under that key. A delivery for a key with no registered handler is not accepted and
surfaces an `UnknownHandlerError` (with `deliveryId` and `handlerKey`) through the `error` event. Multi-handler routing needs a Tron whose `work` frame carries `handler_key`.

### Declaring a job beside its handler

Pass a `JobDeclaration` as the third argument of `handle` to also declare the scheduled job that runs the handler. The
runner sends the declarations in its announcement on every connection, and Tron creates the job (or brings it back in
line with the declaration) as a job managed by code: its declared fields are locked in Tron's UI.

<!-- declaration-example:start -->
```ts
import { FileSecretStore, ok, Runner, type JobDeclaration } from "@cruma-io/tron-runner";

const runner = new Runner({
  url: process.env.TRON_URL!,
  token: process.env.TRON_WORKER_KEY!,
  secretStore: new FileSecretStore(process.env.TRON_SECRET_DIR!),
});

const nightly: JobDeclaration = {
  name: "nightly-report",
  cron: "0 30 5 * * *", // cron with a seconds field
  timeZone: "Europe/Stockholm",
  overlapPolicy: "skip",
  retries: { maxAttempts: 3, backoff: "exponential", backoffSeconds: 30, maxBackoffSeconds: 600, onErr: true },
  missedRun: { policy: "deferred_until_runner", limit: 1 },
  deliveryMode: { mode: "one_runner" },
  deliveryTimeoutSeconds: 30,
  latenessThresholdSeconds: 600,
  notifications: { events: ["failed", "missed"] },
};

runner.handle("send-report", (delivery) => ok(`sent the report for ${delivery.jobName}`), nightly);
runner.handle("ad-hoc", () => ok("ran")); // a handler without a declaration, exactly as before

// A refusal or conflict is logged as a warning; every answer, with its typed reason, also arrives here.
runner.on("jobDeclared", (result) => {
  if (result.outcome.status === "refused") console.warn(`${result.name} was refused: ${result.outcome.reason}`);
});

await runner.start();
```
<!-- declaration-example:end -->

Every setting left out takes Tron's default for a declared job. Who is notified is set on the job in Tron, never in the
declaration. The other choices are `{ policy: "skip" }` for a missed run, and `{ mode: "every_connected",
minimumSuccessCount? }`, `{ mode: "advanced_at_most", count }` and `{ mode: "advanced_at_least", count }` for the delivery
mode; the field types come from the generated protocol, so a typo does not compile. A runner may declare at most
`MAX_JOB_DECLARATIONS` (128) jobs; declaring one more throws `RunnerStateError`.

Tron answers each declaration separately on every connection, with a generated `JobDeclarationResult`: `applied`,
`unchanged`, `refused` with a typed `JobDeclarationRefusal` reason (an invalid cron or time zone, a setting out of range,
a name declared twice, …), or `conflict` when another live runner of the same worker key declares the job differently.
Each answer is written to the runner's `logger` and emitted as a `jobDeclared` event. A refusal or conflict is a
warning with its reason; `applied` is info and `unchanged` debug. Without a `logger` only the warnings are written, to
stderr through `console.warn`; pass `logger: console` (or your own `{ debug, info, warn }`) to see every line. A refused declaration changes no job and never stops the runner: its
handler and every other handler and declaration keep working. A newer Tron may answer with a status or refusal reason
this SDK does not know; it arrives as the string Tron sent (both types admit any other string), is logged as a warning,
and never fails the connection.

Against a Tron that does not take declarations, the runner announces its handlers without them, logs
`declarations not supported by this server` once as a warning, and serves every handler as usual.

The wire messages are generated from Tron's published AsyncAPI document, so the package cannot drift from the protocol
by hand-editing; see the [repository](https://github.com/umbra-yurei/tron-runner-sdk) for the thin-SDK contract and the
conformance suite this package passes against a real Tron.

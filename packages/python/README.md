# cruma-tron-runner

Run [Tron](https://github.com/umbra-yurei/tron) jobs on your own machines. Tron pushes work to a connected runner;
the runner accepts it immediately, runs your async handler, and reports `Ok(...)` or `Err(...)`.

```sh
pip install cruma-tron-runner
```

Python 3.11 or newer. The only dependency is [`websockets`](https://websockets.readthedocs.io).

<!-- tron-runner-example:start -->
```python
import os

from tron_runner import Delivery, FileSecretStore, Ok, Outcome, Runner

runner = Runner(
    os.environ["TRON_URL"],
    os.environ["TRON_WORKER_KEY"],
    secret_store=FileSecretStore(os.environ["TRON_SECRET_DIR"]),
)

async def send_report(delivery: Delivery) -> Outcome:
    # Ok marks the run succeeded and Err marks it failed; both carry a message.
    return Ok(f"sent the report for {delivery.job_name}")

runner.register("send-report", send_report)
async with runner:
    ...  # keep the process alive; leaving this block finishes in-flight work, reports it, then closes
```
<!-- tron-runner-example:end -->

## What the SDK does

- **Connects and authenticates** with the worker API key. A bad key raises `AuthenticationFailedError`; a first
  attempt that cannot reach Tron raises `UnreachableError` (both are `ConnectError`s carrying the generated
  `ConnectFailure` reason, and neither is retried). Once connected, a lost connection is re-established
  automatically with exponential backoff (100 ms, doubling, capped at 5 s) and a fresh authenticate and announce.
- **Announces** the registered handler keys, `concurrency_capacity`, optional `display_name` and `runner_version`,
  the SDK version and the protocol version. A refused announcement raises `AnnouncementRejectedError`.
- **Carries labels** when you pass `labels` (for example `labels=["env=prod"]`). They are announced on the first
  connection and again on every reconnect. Tron only delivers a job that requires labels to a runner carrying all of
  them. Each label must be one the worker key allows: Tron refuses an announcement with any other label, and
  `start()` raises `AnnouncementRejectedError` (violation `invalid_announcement`). Without `labels` the runner
  announces no labels and only receives jobs that require none.
- **Accepts automatically** when work arrives, then persists the one-time delivery secret *before* running the
  handler. A refused accept (`AcceptRefusedError`, with the generated `AcceptRefusal` reason) means the handler was not run.
- **Reports once** with the stored secret. Returning `Ok(message)` or `Err(message)` is the report; an exception
  from the handler is reported as `Err`. The report may go out on a later connection than the one that accepted.
  A rejected report raises `ReportRejectedError` (generated `ReportRejection` reason) and keeps the stored secret.
- **Shuts down gracefully:** `await runner.stop()` takes no new work, waits for in-flight handlers and Tron's answer
  to their reports, then disconnects.

Errors Tron raises while the runner works in the background are passed to the `on_error` callback (or logged).
`on_connected`, `on_delivery_accepted` and `on_report_recorded` observe the lifecycle.

### Secrets and restarts

The delivery secret is shown once and `report` must echo it, so it is the only state that survives a restart.
`FileSecretStore` keeps one `0600` file per delivery in a directory you choose. Implement the `SecretStore`
protocol (`save`, `load`, `remove`, `pending`) to keep secrets in a database or secret manager instead.
After a restart, `await runner.pending()` lists deliveries accepted but not yet reported and
`await runner.report_pending(delivery_id, Ok("..."))` reports one.

### Several handlers per runner

A runner can register any number of handlers. Each `work` frame names the handler key it was dispatched for, and
the runner runs the handler registered under that key. A delivery for a key with no registered handler is not
accepted and is passed to `on_error` as `UnknownHandlerError` (with `delivery_id` and `handler_key`).
Multi-handler routing needs a Tron whose `work` frame carries `handler_key`.

### Declaring a job beside its handler

Pass `job=JobDeclaration(...)` when registering a handler (`register` or the `@runner.handler` decorator) to also
declare the scheduled job that runs it. The runner sends the declarations in its announcement on every connection, and
Tron creates the job (or brings it back in line with the declaration) as a job managed by code: its declared fields are
locked in Tron's UI.

<!-- declaration-example:start -->
```python
import os

from tron_runner import (
    DeferMissedUntilRunner, Delivery, FileSecretStore, JobDeclaration, NotificationEvent, Notifications, Ok, OneRunner,
    Outcome, OverlapPolicy, Retries, RetryBackoff, Runner,
)

runner = Runner(
    os.environ["TRON_URL"],
    os.environ["TRON_WORKER_KEY"],
    secret_store=FileSecretStore(os.environ["TRON_SECRET_DIR"]),
)

nightly = JobDeclaration(
    "nightly-report",
    "0 30 5 * * *",  # cron with a seconds field
    time_zone="Europe/Stockholm",
    overlap_policy=OverlapPolicy.SKIP,
    retries=Retries(3, RetryBackoff.EXPONENTIAL, backoff_seconds=30, max_backoff_seconds=600, on_err=True),
    missed_run=DeferMissedUntilRunner(limit=1),
    delivery_mode=OneRunner(),
    delivery_timeout_seconds=30,
    lateness_threshold_seconds=600,
    notifications=Notifications([NotificationEvent.FAILED, NotificationEvent.MISSED]),
)

@runner.handler("send-report", job=nightly)
async def send_report(delivery: Delivery) -> Outcome:
    return Ok(f"sent the report for {delivery.job_name}")

@runner.handler("ad-hoc")  # a handler without a declaration, exactly as before
async def ad_hoc(delivery: Delivery) -> Outcome:
    return Ok("ran")
```
<!-- declaration-example:end -->

Every setting left out takes Tron's default for a declared job. Who is notified is set on the job in Tron, never in the
declaration. The other choices are `SkipMissed()` for a missed run, and `EveryConnected(minimum_success_count)`,
`AtMost(count)` and `AtLeast(count)` for the delivery mode. A runner may declare at most `MAX_JOB_DECLARATIONS` (128)
jobs; registering one more raises `ValueError`.

Tron answers each declaration separately on every connection, with a generated `JobDeclarationResult`: `applied`,
`unchanged`, `refused` with a typed `JobDeclarationRefusal` reason (an invalid cron or time zone, a setting out of range,
a name declared twice, …), or `conflict` when another live runner of the same worker key declares the job differently.
Each answer is logged on the `tron_runner` logger, a refusal or conflict at `WARNING` with its reason, and passed to the
`on_job_declared` callback. A refused declaration changes no job and never stops the runner: its handler and every other
handler and declaration keep working. A newer Tron may answer with a status or refusal reason this SDK does not know; it
arrives as a member named `UNKNOWN` outside the enum's known ones, whose `value` is the string Tron sent, is logged at
`WARNING`, and never fails the connection.

Against a Tron that does not take declarations, the runner announces its handlers without them, logs
`declarations not supported by this server` once at `WARNING`, and serves every handler as usual.

## Protocol messages are generated

`tron_runner.generated.protocol` is emitted from Tron's published AsyncAPI document by the repository's
`npm run generate`; nothing in this package hand-writes a frame. `tron_runner.PROTOCOL_VERSION` is the protocol
version this release speaks. CI fails if the generated files are stale (`npm run check:generated`) or if the SDK
does not decode every frame the document defines (importing `tron_runner` checks that against the generated
`ServerFrameKind`).

MIT licensed.

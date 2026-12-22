# Thin-SDK contract

What every Tron runner SDK (Rust, Python, TypeScript, .NET, Go) does, in language-neutral terms.
The wire protocol itself is Tron's published AsyncAPI document ([`protocol/asyncapi.json`](../protocol/asyncapi.json),
served at `GET /api/asyncapi.json`); this file never restates a frame or field. An SDK's protocol messages are
the **generated** bindings in its package (`npm run generate`); an SDK must not hand-write a JSON shape.

Conformance is tested by one shared suite ([`conformance/`](../conformance/README.md)) that drives each SDK through
the adapter protocol ([`adapter-protocol.schema.json`](adapter-protocol.schema.json)). A statement below that the suite
checks is marked **[tested]**.

## Surface

1. **Connect and authenticate** with a worker API key and the Tron base URL. The runner channel's path comes from
   the generated `RUNNER_CHANNEL_ADDRESS` constant, never a literal. **[tested]**
   - Failure to authenticate is a typed error (`authentication_failed`), not retried. **[tested]**
   - The first connection attempt failing at the transport is a typed `unreachable` error, returned to the caller.
     **[tested]**
   - Once connected, a lost connection is re-established automatically with exponential backoff (start small, double,
     cap at a few seconds) and a fresh authenticate + announce; the caller sees a new session, not an exception.
     **[tested]**
2. **Announce** handler keys, concurrency capacity, optional display name and runner version, the SDK's semantic
   version and the protocol version (the generated `PROTOCOL_VERSION`). A rejected announcement is a typed
   `announcement_rejected` error. **[tested]**
   - **Labels.** The caller may give the runner labels (`env=prod`); the SDK announces them as the announcement's
     `labels` on the first connection and again on every reconnect. Without labels the SDK leaves the field out, so the
     announcement is the same as one from an SDK that has no labels option, and the runner carries no labels. Tron
     delivers a job with required labels only to a session carrying all of them. **[tested]**
   - A label outside the authenticated worker key's allowed labels makes Tron answer the announcement with
     `protocol_error`, reason `invalid_announcement`; the SDK surfaces it as the typed `announcement_rejected` error
     carrying that reason and does not retry. **[tested]**
   - **Declarations.** The caller may give a handler a job declaration (name, cron, time zone, retry policy and so on);
     the SDK announces the declarations as the announcement's `jobs`, on the first connection and on every reconnect, and
     Tron creates or updates a code-managed job for each. Tron answers `announced` with one result per job; the SDK
     logs each result, a refusal with its typed reason. A refused job never stops the runner's other handlers or
     declarations. A result status or refusal reason the SDK does not know (Tron adds them without a new protocol
     version) decodes as an "unknown" value, is logged as a warning and passed on, and never fails the `announced`
     frame or the connection. A server without declaration support (it answers the announcement carrying `jobs` with
     `protocol_error` `malformed_message`, or answers `announced` with no `jobs`) makes the SDK log one line,
     "declarations not supported by this server", and announce again without `jobs` on the same connection. A runner
     with no declarations announces exactly as before. **[tested]** (only for adapters declaring the `declarations`
     capability, the rest reported as skipped by capability; the declaration cases run against a Tron that takes
     declarations and the fallback case against one that does not)
3. **Register handlers**: a handler is a function from a delivery (run id, job id, job name, delivery id, deadline)
   to an `Ok(message)` or `Err(message)` outcome. The set of registered handler keys is what is announced; Tron
   only pushes work for a job whose handler key a session announced. **[tested]**
   - A `work` frame's `handler_key` selects the handler the delivery runs, so one runner can register several handlers.
     A key with no registered handler is not accepted and is a typed `unknown_handler` error naming the delivery and
     key; the SDK never falls back to another handler. **[tested]**
4. **Accept immediately.** On `work` the SDK sends `accept` before running the handler. Acceptance past the deadline
   is refused by Tron; that is a typed `accept_refused` error carrying the closed refusal reason and the handler is
   not run. **[tested: delivery_timed_out]**
5. **Persist the delivery secret** Tron returns on acceptance *before* running the handler, through a pluggable
   secret store (see below). **[tested]**
6. **Report once** with the persisted secret when the handler finishes: `Ok` or `Err` with a string message. The
   report may be sent on a different connection than the one that accepted, including after a process restart
   (`report_pending`). **[tested]**
   - A recorded report deletes the stored secret. **[tested]**
   - A rejected report is a typed `report_rejected` error with the closed rejection reason; the SDK does not retry
     it and does not delete the secret. **[tested: wrong_secret, not_in_flight]**
7. **Typed errors.** Every Tron refusal (`AcceptRefusal`, `ReportRejection`, `CheckpointRefusal`, `ProtocolViolation`) and every connect
   failure surfaces as a value of the generated closed enum, never as free text parsed from a message.
8. **Run state** (optional; the `run_state` capability). The SDK gives a handler the run's attempt number and its last
   recorded state, and lets it checkpoint a new state while the delivery runs. An SDK without it ignores both fields of
   `work` and sends no `checkpoint`. **[tested]** (only for adapters declaring the `run_state` capability, the rest
   reported as skipped by capability)
   - The attempt is 1 when Tron does not name one. The state is an opaque string, passed on as recorded; a run without one
     has no state, which is not the same as an empty state.
   - A checkpoint names a delivery and uses the secret the store holds for it, as a report does, and completes only when
     Tron answers `checkpoint_recorded`.
   - `checkpoint_refused` is a typed error carrying the closed `CheckpointRefusal` reason. It ends neither the connection
     nor the delivery, which still reports. **[tested: too_large, superseded, not_single_runner]**
   - A Tron without run state cannot decode a `checkpoint`, or a `report` carrying `state`, and answers `protocol_error`
     `malformed_message`, which names no delivery. Tron answers a connection's frames in order, so the SDK matches it to the
     oldest unanswered one: a checkpoint fails with a typed not-supported error, a report is sent again without its state.
9. **Graceful drain and shutdown.** `stop` stops taking new work, waits for in-flight handlers to finish and for
   their reports to be answered, then closes the connection and returns. **[tested]**

Retries of failed deliveries are Tron's concern and not part of this contract.

## Secret store

```
save(delivery_id, secret)
load(delivery_id) -> secret | none
remove(delivery_id)
pending() -> [delivery_id]       // accepted, not yet reported
```

The SDK ships a **local-file default** (one `0600` file per delivery in a caller-chosen directory) and lets a caller
supply their own implementation (a database, a secret manager). It is the only state that survives a restart.
The conformance suite runs the default plus two wrappers the adapter builds through the same interface:
`tampered` (returns a wrong secret from `load`) and `retaining` (never removes). **[tested]**

## Adapter

An adapter is the smallest program that exposes an SDK to the suite. See
[`conformance/README.md`](../conformance/README.md) for the process protocol and how to register one.

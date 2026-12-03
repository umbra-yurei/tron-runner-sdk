# Tron runner SDK for Go

`github.com/umbra-yurei/tron-runner-sdk/packages/go` connects a Go program to Tron's runner channel: it
authenticates with a worker API key, announces the handlers it can run, accepts each delivery immediately,
persists the delivery's one-time secret, runs your handler and reports exactly one `Ok` or `Err`.

<!-- tron-runner-example:start -->
```go
store, err := tronrunner.NewFileSecretStore(os.Getenv("TRON_SECRET_DIR"))
if err != nil {
	return err
}
runner, err := tronrunner.New(tronrunner.Config{
	BaseURL:     os.Getenv("TRON_URL"),
	Token:       os.Getenv("TRON_WORKER_KEY"),
	SecretStore: store,
})
if err != nil {
	return err
}

runner.Handle("send-report", func(ctx context.Context, d tronrunner.Delivery) tronrunner.Outcome {
	// Ok marks the run succeeded and Err marks it failed; both carry a message.
	return tronrunner.Ok("sent the report for " + d.JobName)
})

if err := runner.Connect(ctx); err != nil {
	return err
}

// ... keep the process alive; when it is told to shut down:
return runner.Stop(context.Background()) // finish in-flight work, report it, then close
```
<!-- tron-runner-example:end -->

What it does is specified once, language-neutrally, in [`contract/sdk-contract.md`](../../contract/sdk-contract.md) and
checked by the shared [conformance suite](../../conformance/README.md); this package is held to the same cases as the
other SDKs.

| Contract item | Go |
| --- | --- |
| Connect, authenticate | `Runner.Connect`; the first failure is a `*ConnectError` with a generated `ConnectFailure` reason (`authentication_failed`, `announcement_rejected`, `unreachable`) |
| Reconnect | automatic after the first success: exponential backoff (`Config.Reconnect`, default 100ms doubling to 5s), fresh authenticate + announce, `Hooks.OnConnected` per session. A refused reconnect (revoked key) ends the runner; see `Runner.Wait` |
| Announce, handlers | `Runner.Handle(key, handler)` before `Connect`; the registered keys are announced with the capacity, SDK version and the generated protocol version |
| Labels | `Config.Labels` (for example `[]string{"env=prod"}`), announced on the first connection and every reconnect. Tron only delivers a job that requires labels to a runner carrying all of them. Each label must be one the worker key allows: Tron refuses an announcement with any other label, and `Connect` returns a `*ConnectError` with reason `announcement_rejected` and violation `invalid_announcement`. Nil or empty announces no labels, and the runner then only receives jobs that require none |
| Accept | sent from the read loop the moment `work` arrives; a refusal is a `*AcceptRefusedError` (generated `AcceptRefusal`) and the handler is not run |
| Secret persistence | `SecretStore` interface; default `FileSecretStore` (one `0600` file per delivery in a directory you choose, or `DefaultSecretDirectory()`). The secret is saved before the handler runs and the report uses the stored copy |
| Report | `Outcome` is `Ok(msg)` or `Err(msg)`; a rejection is a `*ReportRejectedError` (generated `ReportRejection`), not retried, secret kept. `Runner.ReportPending` reports an earlier accepted delivery from the store, e.g. after a restart |
| Declared jobs | `Runner.Handle(key, handler, tronrunner.WithJob(JobDeclaration{...}))`; announced on every connection, each answer logged through `Config.Logger` and passed to `Hooks.OnJobDeclared`; see below |
| Drain | `Runner.Stop(ctx)` |

Errors reach you through `Hooks.OnError` (work the runner does on its own) or a return value, always as the typed
errors in `errors.go`; match them with `errors.As`.

A `work` frame names the handler key it was dispatched for, and the runner calls the handler registered for that key
with `Handle`. A delivery for a key with no registered handler is not accepted and surfaces as `*UnknownHandlerError`
through `OnError`.

## Declaring a job beside its handler

Pass `tronrunner.WithJob(JobDeclaration{...})` to `Handle` to also declare the scheduled job that runs the handler. The
runner sends the declarations in its announcement on every connection, and Tron creates the job (or brings it back in
line with the declaration) as a job managed by code: its declared fields are locked in Tron's UI.

<!-- declaration-example:start -->
```go
runner, err := tronrunner.New(tronrunner.Config{
	BaseURL:     os.Getenv("TRON_URL"),
	Token:       os.Getenv("TRON_WORKER_KEY"),
	SecretStore: store,
	Hooks: tronrunner.Hooks{
		// A refusal or conflict is logged as a warning; every answer, with its typed reason, also arrives here.
		OnJobDeclared: func(result tronrunner.JobDeclared) {
			if result.Outcome.Status == generated.Refused {
				log.Printf("%s was refused: %s", result.Name, *result.Outcome.Reason)
			}
		},
	},
})
if err != nil {
	return err
}

nightly := tronrunner.JobDeclaration{
	Name:     "nightly-report",
	Cron:     "0 30 5 * * *", // cron with a seconds field
	TimeZone: "Europe/Stockholm",
	Overlap:  generated.OverlapPolicySkip,
	Retries: &tronrunner.Retries{
		MaxAttempts: 3, Backoff: generated.Exponential, InitialWait: 30 * time.Second, MaxWait: 10 * time.Minute, OnErr: true,
	},
	MissedRun:         tronrunner.DeferMissedRuns(1),
	Delivery:          tronrunner.DeliverToOneRunner(),
	DeliveryTimeout:   30 * time.Second,
	LatenessThreshold: 10 * time.Minute,
	Notifications:     &tronrunner.Notifications{Events: []generated.NotificationEvent{generated.Failed, generated.Missed}},
}
err = runner.Handle("send-report", func(ctx context.Context, d tronrunner.Delivery) tronrunner.Outcome {
	return tronrunner.Ok("sent the report for " + d.JobName)
}, tronrunner.WithJob(nightly))
if err != nil {
	return err
}
// A handler without a declaration, exactly as before.
runner.Handle("ad-hoc", func(context.Context, tronrunner.Delivery) tronrunner.Outcome { return tronrunner.Ok("ran") })
```
<!-- declaration-example:end -->

The same lines run against a scripted Tron in `declaration_example_test.go`, which keeps this block equal to them. Every
setting left at its zero value takes Tron's default for a declared job. Who is notified is set on the job in Tron, never
in the declaration. The other choices are `SkipMissedRuns()` for a missed run, and
`DeliverToEveryConnected(minimumSuccessCount)` (0: all of them), `DeliverToAtMost(n)` and `DeliverToAtLeast(n)` for the
delivery mode; the enums (`OverlapPolicy`, `RetryBackoff`, `NotificationEvent`) are the generated protocol types, so a
typo does not compile. Durations are sent as whole seconds: `Handle` returns an error for a negative or fractional one.
A runner declares at most `MaxJobDeclarations` (128) jobs; one more makes `Handle` return `ErrTooManyJobDeclarations`.

Tron answers each declaration separately on every connection with a generated `JobDeclarationResult` (`JobDeclared`):
`applied`, `unchanged`, `refused` with a typed `JobDeclarationRefusal` reason (an invalid cron or time zone, a setting
out of range, a name declared twice, …), or `conflict` when another live runner of the same worker key declares the job
differently. Each answer is written to `Config.Logger` (a `*slog.Logger`; nil uses `slog.Default()`) and passed to
`Hooks.OnJobDeclared`: a refusal or conflict is a warning carrying its reason, `applied` is info and `unchanged` debug. A
refused declaration changes no job and never stops the runner: its handler and every other handler and declaration keep
working.

Against a Tron that does not take declarations, the runner announces its handlers without them, logs
`declarations not supported by this server` once as a warning, and serves every handler as usual.

## Layout

| Path | |
| --- | --- |
| `generated/` | Protocol messages and version constants, **generated** from `protocol/asyncapi.json` by `npm run generate`; never edited by hand |
| `*.go` | The SDK (`package tronrunner`) |
| `conformance/adapter/` | The adapter the conformance suite drives (`conformance/adapters.json`) |

## Develop

```sh
cd packages/go
go vet ./... && go test -race ./...
cd ../.. && npm run conformance -- --adapter go   # against a real local Tron; see conformance/README.md
```

## Release

The module lives in a subdirectory, so Go module tags are prefixed with its path: `git tag packages/go/v0.1.0`
makes `go get github.com/umbra-yurei/tron-runner-sdk/packages/go@v0.1.0` resolve. Set `SDKVersion` in `version.go` to
the same version first (it is what the SDK announces to Tron). The supported protocol version and the bindings are
verified in CI (`npm run check` fails if `generated/` is stale; `npm run check:bindings` builds it with Go).
Tagging itself is board task `36ca7e8e`.

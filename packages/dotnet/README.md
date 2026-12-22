# Cruma.Tron.Runner

The .NET runner SDK for [Tron](https://github.com/umbra-yurei/tron). It connects your process to Tron over a
WebSocket with a worker API key, receives the jobs Tron pushes to your handlers, accepts them, and reports the
result as `Outcome.Ok(...)` or `Outcome.Err(...)`.

Protocol messages are generated from Tron's published AsyncAPI document; the SDK holds no hand-written wire model.

For ASP.NET Core or any Generic Host app, use [`Cruma.Tron.Runner.Hosting`](https://www.nuget.org/packages/Cruma.Tron.Runner.Hosting)
(`dotnet add package Cruma.Tron.Runner.Hosting`): `AddTronRunner` binds the runner's options from configuration, runs it
as a hosted service and resolves `[TronJob]` classes and `MapTronJob` delegates from dependency injection. The runnable
[ASP.NET Core worker sample](https://github.com/umbra-yurei/tron-runner-sdk/tree/main/examples/dotnet/aspnetcore-worker) shows both, with an `appsettings.json`.
The rest of this README covers `RunnerClient`, which the hosting package builds on.

<!-- tron-runner-example:start -->
```csharp
using Cruma.Tron.Runner;

await using var runner = new RunnerClient(new RunnerClientOptions
{
    TronUrl = new Uri(Environment.GetEnvironmentVariable("TRON_URL")!),
    Token = Environment.GetEnvironmentVariable("TRON_WORKER_KEY")!,
    SecretDirectory = Environment.GetEnvironmentVariable("TRON_SECRET_DIR")!,
});

runner.Handle("send-report", (delivery, cancellationToken) =>
{
    // Ok marks the run succeeded and Err marks it failed; both carry a message.
    return Task.FromResult(Outcome.Ok($"sent the report for {delivery.JobName}"));
});

await runner.ConnectAsync();

// ... keep the process alive; when it is told to shut down:
await runner.StopAsync(); // finish in-flight work, report it, then close
```
<!-- tron-runner-example:end -->

- Reconnects after a lost connection with a capped backoff and announces again.
- Carries labels when you set `Labels` (for example `Labels = ["env=prod"]`). They are announced on the first
  connection and again on every reconnect; the list is copied when the client is created. Tron only delivers a job
  that requires labels to a runner carrying all of them. Each label must be one the worker key allows: Tron refuses
  an announcement with any other label, and `ConnectAsync` throws `ConnectFailedException` with reason
  `AnnouncementRejected` (inner `ProtocolViolationException`, reason `InvalidAnnouncement`). Without `Labels` the
  runner announces no labels and only receives jobs that require none.
- Accepts each delivery immediately, then runs your handler; a handler that throws is reported as `Err`.
- Keeps each delivery's secret in an `ISecretStore` (a file per delivery, mode 0600, by default) until Tron records
  the report, so a restarted process can still report with `ReportPendingAsync`. A secret directory that does not
  exist is created 0700; an existing one that group or others can access is refused with
  `InsecureSecretDirectoryException` (the SDK never changes permissions on a directory it did not create).
- Typed refusals: `AcceptRefusedException`, `ReportRejectedException`, `CheckpointRefusedException`,
  `ConnectFailedException`, `ProtocolViolationException`.
- Connection state: `IsConnected` is `true` while a session is announced and `false` before `ConnectAsync`
  completes, while reconnecting and once stopped. `SessionLost` (with the session id) is raised when an announced
  session drops, before the reconnect that ends in the next `SessionStarted`; stopping or disposing raises nothing.

Routing: register one handler per key with `Handle(key, handler)`; each `work` frame names the handler it was
dispatched for (`HandlerKey`) and the SDK runs that handler. A delivery whose key has no registered handler is not
accepted and raises `UnknownHandlerException` (with `DeliveryId` and `HandlerKey`) through `Faulted`.

## Attempts and run state

`delivery.Attempt` is 1 for a run's first attempt and 2 for its first retry. `delivery.State` is the string an earlier
attempt last recorded for the run, on any runner, or `null`. Record a new one while the handler runs:

```csharp
runner.Handle("import-orders", async (delivery, cancellationToken) =>
{
    var page = delivery.State is { } last ? int.Parse(last, CultureInfo.InvariantCulture) + 1 : 1;
    while (await ImportPageAsync(page, cancellationToken))
    {
        await runner.CheckpointAsync(delivery.DeliveryId, page.ToString(CultureInfo.InvariantCulture), cancellationToken);
        page++;
    }

    return Outcome.Ok($"imported {page} pages");
});
```

`CheckpointAsync` returns once Tron has stored the state, and each checkpoint replaces the previous one. If the connection
drops before the answer, it is sent again on the next connection. `Outcome.Ok(...).WithState(state)` records a final state
together with the result.

- Only the accepted delivery of a job that delivers to one runner has run state.
- Tron takes at most 32 KiB by default, and stores the string as given.
- Never put secrets in it: Tron shows it to the job's owner.

A refusal is a `CheckpointRefusedException` with a typed `Reason` (`TooLarge`, `NotSingleRunner`, `Superseded`, …). The run
keeps its previous state, the connection stays up and the delivery can still report. `Superseded` means the run moved on to
another attempt or finished: stop the work. A refused final state never loses the result; `ReportReceipt.StateRefused` says
why. Against a Tron that predates run state, `Attempt` is 1, `State` is `null`, `CheckpointAsync` throws
`RunStateNotSupportedException`, and a report with a final state is recorded without it (`ReportReceipt.StateNotSupported`).

## Declaring a job beside its handler

Pass a `JobDeclaration` as the third argument of `Handle` to also declare the job that runs the handler. The
runner sends the declarations in its announcement on every connection, and Tron creates the job (or brings it back in
line with the declaration) as a job managed by code: its declared fields are locked in Tron's UI.

<!-- declaration-example:start -->
```csharp
runner.Handle(
    "cleanup-search-logs",
    (delivery, cancellationToken) => Task.FromResult(Outcome.Ok("cleaned")),
    new JobDeclaration
    {
        Cron = "0 30 5 * * *", // cron with a seconds field
        TimeZone = "Europe/Stockholm",
        Overlap = Overlap.Skip,
        Retries = new Retries { MaxAttempts = 3, Backoff = Backoff.Exponential, BackoffSeconds = 30, MaxBackoffSeconds = 600, OnErr = true },
        MissedRun = MissedRun.DeferUntilRunner(limit: 1),
        DeliveryMode = DeliveryMode.OneRunner,
        LatenessThresholdSeconds = 600,
        Notify = new Notifications { Events = [NotifyOn.Failed, NotifyOn.Missed] },
    });

// A handler without a declaration, exactly as before.
runner.Handle("ad-hoc", (delivery, cancellationToken) => Task.FromResult(Outcome.Ok("ran")));
```
<!-- declaration-example:end -->

The job is named after its handler key unless `Name` is set; names are unique among one runner's declarations. Every
setting left out takes Tron's default for a declared job: UTC, overlapping runs allowed, no retries, one runner per run,
a missed run skipped, and the notification settings the job already has. Who is notified is set on the job in Tron,
never in the declaration. The other choices are `MissedRun.Skip`, and `DeliveryMode.EveryConnected(minimumSuccessCount)`,
`DeliveryMode.AtMost(count)` and `DeliveryMode.AtLeast(count)`. A runner may declare at most `JobDeclaration.MaxPerRunner`
(128) jobs; one more throws `InvalidOperationException` from `Handle`.

Tron answers each declaration separately on every connection, with a generated `JobDeclarationResult`: `Applied`,
`Unchanged`, `Refused` with a typed `JobDeclarationRefusalEnum` reason (an invalid cron or time zone, a setting out of
range, a name declared twice, …), or `Conflict` when another live runner of the same worker key declares the job
differently. Each answer is logged through the `ILogger` in `RunnerClientOptions.Logger` (a refusal or conflict at
`Warning` with its reason) and raised as the `JobDeclared` event. A refused declaration changes no job and never stops
the runner: its handler and every other handler and declaration keep working. A newer Tron may answer with a status or
refusal reason this SDK does not know; it arrives as `Status.Unknown` or `JobDeclarationRefusalEnum.Unknown`, is logged
at `Warning`, and never fails the connection.

### Manual-only jobs

Set `Manual = true` instead of `Cron` to declare a job that has no schedule and runs only when triggered, from Tron's UI
or API:

```csharp
runner.Handle("rebuild-search-index", RebuildAsync, new JobDeclaration { Manual = true });
```

A declaration sets exactly one of `Cron` and `Manual`; neither or both throws `ArgumentException` from `Handle`. A
manual declaration needs a Tron that takes them (v0.1.31 or later). To an older Tron the runner announces its other
declarations without the manual ones, logs each manual one at `Warning` as `declared job <name> refused: manual
declarations not supported by this server`, and raises it through `JobDeclared` as `Refused` with no reason; its handler
is still served. A cron declaration is sent exactly as before, so its job is unchanged.

Against a Tron that does not take declarations, the runner announces its handlers without them, logs
`declarations not supported by this server` once at `Warning`, and serves every handler as usual.

`JobDeclarationResult` lives in `Cruma.Tron.Runner.Generated`, which also has a wire-level `JobDeclaration`; a file
that imports both namespaces names the SDK's one with an alias
(`using JobDeclaration = Cruma.Tron.Runner.JobDeclaration;`).

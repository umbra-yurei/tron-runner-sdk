# Cruma.Tron.Runner.Hosting

Generic Host and ASP.NET Core integration for the [Tron runner SDK](https://www.nuget.org/packages/Cruma.Tron.Runner).

A complete, runnable ASP.NET Core app using everything below is in
[`examples/dotnet/aspnetcore-worker`](https://github.com/umbra-yurei/tron-runner-sdk/tree/main/examples/dotnet/aspnetcore-worker).

<!-- tron-hosting-example:start -->
```csharp
builder.Services.AddTronRunner(builder.Configuration.GetSection("Tron"))
    .AddJob<SendReportJob>();
builder.Services.AddHealthChecks().AddTronRunnerCheck();

[TronJob("send-report", Cron = "0 30 5 * * *", TimeZone = "Europe/Stockholm")]
public sealed class SendReportJob(IReportService reports) : ITronJob
{
    public async Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken)
    {
        await reports.SendAsync(context.ScheduledFor, cancellationToken);
        return Outcome.Ok("sent");
    }
}
```
<!-- tron-hosting-example:end -->

Delegate jobs can be mapped on the built host (or `WebApplication`) before it starts. Parameters other than the run
context and token are resolved from the delivery's DI scope:

```csharp
app.MapTronJob("send-report", "0 30 5 * * *",
    async (TronJobContext context, IReportService reports, CancellationToken cancellationToken) =>
    {
        await reports.SendAsync(context.ScheduledFor, cancellationToken);
        return Outcome.Ok("sent");
    });
```

Filters wrap every class and delegate job in registration order. They are resolved from the run's DI scope and may
short-circuit, translate exceptions, or establish ambient state:

```csharp
builder.Services.AddTronRunner(builder.Configuration.GetSection("Tron"))
    .UseJobFilter<TenantFilter>();
```

`new TronJobInvoker(app)` runs a named job through the same scope, filters, and exception mapping without connecting
to Tron. Pass a `TronJobContext` object initializer to seed a run id or scheduled time in tests.

`Tron` configuration: `Url`, `WorkerKey`, `SecretDirectory`, and optionally `Enabled` (default `true`), `Labels`,
`ConcurrencyCapacity` (default 1), `DisplayName`, `FailOnRefusedDeclaration` (default `false`, see [Health check](#health-check)) and `Jobs:<name>:Cron` / `Jobs:<name>:Manual` / `Jobs:<name>:TimeZone` overrides. The options
are validated when the host starts. The runner connects in the background, resolves each job from a fresh DI scope per
run, reports runs an earlier process left unreported, and finishes in-flight runs on shutdown.

Every scheduled job's cron (the `Jobs:<name>:Cron` override if set, otherwise the attribute's) is checked against Tron's cron
grammar when the host starts, before the runner connects: six fields starting with seconds plus an optional year,
day of week 1 (Sunday) to 7 (Saturday), `?` only in the day fields, no `L`, `W` or `#`. An expression Tron would refuse
fails startup with an `OptionsValidationException` naming the job and the expression, for example
`job 'send-report': Tron:Jobs:send-report:Cron '0 30 5 * *' is not a cron expression Tron accepts`. This check fails fast;
Tron remains the authority and still validates every declaration it receives.

## Running next to web traffic

- **Jobs have no `HttpContext`.** A run is not a request: its scope is a fresh DI scope, so `IHttpContextAccessor.HttpContext`
  is `null` and request-scoped state does not exist. Pass what a job needs through `TronJobContext`, configuration or a service.
- **Scale-to-zero hosts miss runs.** The runner only receives work while the process is up. On a host that stops idle
  instances, set `MissedRunLimit` on the job, for example `[TronJob("send-report", Cron = "0 30 5 * * *", MissedRunLimit = 3)]`, so Tron pushes the missed run when a runner
  connects again, or keep one instance warm.
- **Replicas share one job.** Run N replicas with the same worker key. `Delivery` defaults to `TronDelivery.OneRunner` (setting it explicitly is optional), so
  Tron sends each run to one of them, so no lock table in your database is needed.
- **Separate environments by worker key or labels.** Use a worker key per environment (staging and production never share
  one), or give each environment's runner distinct `Labels`.
- **Keep `ConcurrencyCapacity` low.** Runs share the process, thread pool and database connections with request traffic.
  The default is 1; raise it only as far as the app can spare.

## Manual jobs

A manual job has no schedule and runs only when triggered, from Tron's UI or API. Manual is always explicit:

```csharp
[TronJob("rebuild-search-index", Manual = true)]
public sealed class RebuildSearchIndexJob(ISearchIndex index) : IPlainTronJob { /* ... */ }

app.MapTronJob("replay-webhooks", TronSchedule.Manual, (IWebhookReplayer replayer) => replayer.ReplayAsync());
app.MapTronJob("send-report", TronSchedule.Cron("0 30 5 * * *"), (IReportService reports) => reports.SendAsync());
```

A job with neither a cron nor `Manual`, or with both, fails startup validation, so a forgotten cron never becomes a
manual job. Configuration switches a job per deployment:

| Setting | Effect |
| --- | --- |
| `Tron:Jobs:<name>:Cron` | Runs the job on this cron, even when its `[TronJob]` says `Manual = true`. |
| `Tron:Jobs:<name>:Manual` = `true` | Makes the job manual, replacing its `[TronJob]` cron. Cannot be combined with `Cron`. |
| `Tron:Jobs:<name>:Manual` = `false` | The job needs a cron from its `[TronJob]` or `Tron:Jobs:<name>:Cron`. |

A manual declaration needs a Tron that takes them. An older Tron refuses it; the refusal is logged and reported by the
health check, and the job's handler is still served.

## Health check

`AddTronRunnerCheck` adds the runner to the host's health checks. It needs only `Microsoft.Extensions.Diagnostics.HealthChecks`,
not ASP.NET Core; expose it however the app exposes health, for example with `MapHealthChecks`:

```csharp
builder.Services.AddHealthChecks()
    .AddTronRunnerCheck(options => options.Tags.Add("ready"));
```

| State | Reported |
| --- | --- |
| Connected, every declaration `applied` or `unchanged` | Healthy |
| `Tron:Enabled` is `false` | Healthy, described as disabled |
| A declaration in `conflict` for less than `ConflictWindow` (default 5 minutes, so a rolling deploy stays Healthy) | Healthy, the job named in the description |
| A declaration in `conflict` for longer than `ConflictWindow` | Degraded |
| Not connected (connecting, unreachable, reconnecting, refused) or a declaration `refused` | `FailureStatus` (default Degraded) |

The check is never Unhealthy unless you set `FailureStatus = HealthStatus.Unhealthy`, which makes a disconnect or a
refused declaration Unhealthy; a persisting conflict stays Degraded. The description names the refused and conflicting
jobs, and the data carries them under the keys on `TronRunnerHealthCheckData` (`connected`, `refused` as
`name (reason)`, `conflicting`, `unrecognized`). Set `Name` (default `tron-runner`) to register it under another name.
The conflict's age is measured with the host's `TimeProvider` when one is registered.

A refused declaration changes no job and leaves the runner serving its other jobs. To stop the app instead, so a deploy
whose job configuration Tron will not take does not keep running, set `Tron:FailOnRefusedDeclaration` to `true`: the
runner logs the refusal as critical and stops the host through `IHostApplicationLifetime.StopApplication`.

## Traces and metrics

Each run is traced and measured under the name `Cruma.Tron.Runner.Hosting` (`TronTelemetry.ActivitySourceName` and
`TronTelemetry.MeterName`). Nothing is recorded unless a listener subscribes; with OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(TronTelemetry.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(TronTelemetry.MeterName));
```

| Name | Kind | What it records |
| --- | --- | --- |
| `tron.run` | span (`Consumer`) | One run, from resolving the job to its outcome. Tags `tron.job.name`, `tron.run.id`, `tron.delivery.id`, `tron.run.scheduled_for` (ISO 8601) and `tron.run.outcome`. Status Ok for `Outcome.Ok`; Error for `Outcome.Err`, a thrown exception (also added as an `exception` event) or a run cancelled by shutdown. Spans the job starts are its children. |
| `tron.runner.run.duration` | histogram, `s` | Run duration, tagged `tron.job.name` and `tron.run.outcome`. |
| `tron.runner.run.outcomes` | counter | Finished runs, tagged `tron.job.name` and `tron.run.outcome` (`ok`, `err` or `cancelled`). |
| `tron.runner.report.late` | counter | Reports Tron recorded after the job's lateness threshold, tagged `tron.job.name`. |

The meter comes from the host's `IMeterFactory` when one is registered (every `Host.CreateApplicationBuilder` and
`WebApplication` host has one). The tag and instrument names are constants on `TronTelemetry`.

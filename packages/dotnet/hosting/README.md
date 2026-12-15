# Cruma.Tron.Runner.Hosting

Generic Host and ASP.NET Core integration for the [Tron runner SDK](https://www.nuget.org/packages/Cruma.Tron.Runner).

A complete, runnable ASP.NET Core app using everything below is in
[`examples/dotnet/aspnetcore-worker`](https://github.com/umbra-yurei/tron-runner-sdk/tree/main/examples/dotnet/aspnetcore-worker).

```csharp
builder.Services.AddTronRunner(builder.Configuration.GetSection("Tron"))
    .AddJobsFromAssemblyContaining<Program>();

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
`ConcurrencyCapacity` (default 1), `DisplayName` and `Jobs:<name>:Cron` / `Jobs:<name>:TimeZone` overrides. The options
are validated when the host starts. The runner connects in the background, resolves each job from a fresh DI scope per
run, reports runs an earlier process left unreported, and finishes in-flight runs on shutdown.

Every job's cron (the `Jobs:<name>:Cron` override if set, otherwise the attribute's) is checked against Tron's cron
grammar when the host starts, before the runner connects: six fields starting with seconds plus an optional year,
day of week 1 (Sunday) to 7 (Saturday), `?` only in the day fields, no `L`, `W` or `#`. An expression Tron would refuse
fails startup with an `OptionsValidationException` naming the job and the expression, for example
`job 'send-report': Tron:Jobs:send-report:Cron '0 30 5 * *' is not a cron expression Tron accepts`. This check fails fast;
Tron remains the authority and still validates every declaration it receives.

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

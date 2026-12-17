# ASP.NET Core worker sample

A minimal ASP.NET Core app that runs a Tron runner with
[`Cruma.Tron.Runner.Hosting`](../../../packages/dotnet/hosting/README.md). It shows:

- `AddTronRunner(builder.Configuration.GetSection("Tron"))` binding the runner's options from configuration;
- a `[TronJob]` class, `SendReportJob`, that gets `IReportService` through its constructor;
- `app.MapTronJob(...)` declaring the `hourly-summary` job from a delegate whose `IReportService` parameter comes from
  dependency injection;
- a scoped `ReportDbContext` (SQLite, `ConnectionStrings:Reports`) used by the job through `IReportService`, so each run
  gets its own context from its DI scope;
- `/healthz`, from `AddHealthChecks().AddTronRunnerCheck()`: Healthy while the runner is connected with every declaration
  applied, Degraded otherwise (never Unhealthy by default);
- `appsettings.json` with `Tron:Url`, `Tron:SecretDirectory` and a `Tron:Jobs:send-report:Cron` override.

When it starts, the runner connects to Tron in the background and declares both jobs. Tron creates them, or updates them
to match, as jobs managed by code. Each run is resolved from its own DI scope, and the run's `Ok` is reported back to Tron.

## Run it

1. **Get a worker key.** In Tron, open **Runners**, name the runner and choose **Create worker key**. Tron shows the token
   once.
2. **Store the key outside the repository.** Use user secrets for local development:
   ```sh
   cd examples/dotnet/aspnetcore-worker
   dotnet user-secrets set Tron:WorkerKey '<your worker key>'
   ```
   or set the `Tron__WorkerKey` environment variable. `appsettings.json` deliberately leaves `WorkerKey` empty. Never
   commit a worker key.
3. **Point it at your Tron**, if it is not `https://tron.cruma.io`: set `Tron__Url`, for example
   `Tron__Url=http://127.0.0.1:8090` for a local Tron.
4. **Start it:**
   ```sh
   dotnet run
   ```
   The log shows `declared job send-report applied` and `declared job hourly-summary applied`, then
   `Tron runner connected`.
5. **Check health.** `curl http://localhost:5000/healthz` prints `Healthy` once the runner is connected (use the URL `dotnet run` logs).
6. **Trigger a job.** Open `send-report` or `hourly-summary` on Tron's **Jobs** page and choose **Run now**. The sample
   logs the run, and the run's page shows it succeeded with the job's `Ok` message.

Stopping the app (Ctrl+C) finishes in-flight runs and reports them before the runner disconnects. Delivery secrets are
kept in `.tron-secrets/` (`Tron:SecretDirectory`), so a run accepted just before a restart can still be reported. Keep
that directory across restarts and out of source control.

## Configuration

| Key | In this sample | Meaning |
| --- | --- | --- |
| `Tron:Url` | `https://tron.cruma.io` | The Tron to connect to. |
| `Tron:WorkerKey` | user secrets or `Tron__WorkerKey` | The worker key's token. |
| `Tron:SecretDirectory` | `.tron-secrets` | Where delivery secrets are kept until their result is reported. |
| `ConnectionStrings:Reports` | `Data Source=reports.db` | The SQLite database the jobs write to. |
| `Tron:Jobs:send-report:Cron` | `0 0 6 * * ?` | Replaces the `[TronJob]` attribute's cron for `send-report`. |

Every job's effective cron is checked against Tron's cron grammar when the host starts. A bad expression stops startup
with an `OptionsValidationException`. Try it with
`env 'Tron__Jobs__send-report__Cron=0 30 5 * *' dotnet run`, which fails with
`job 'send-report': Tron:Jobs:send-report:Cron '0 30 5 * *' is not a cron expression Tron accepts`.

The other options (`Enabled`, `Labels`, `ConcurrencyCapacity`, `DisplayName`, `Jobs:<name>:TimeZone`) are described in
the [hosting package README](../../../packages/dotnet/hosting/README.md).

## Use it in your own project

The sample references the hosting project in this repository so it always builds against the code beside it. In your
own app, reference the package instead:

```sh
dotnet add package Cruma.Tron.Runner.Hosting
```

It brings in `Cruma.Tron.Runner` as well.

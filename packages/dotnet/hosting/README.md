# Cruma.Tron.Runner.Hosting

Generic Host and ASP.NET Core integration for the [Tron runner SDK](https://www.nuget.org/packages/Cruma.Tron.Runner).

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

`Tron` configuration: `Url`, `WorkerKey`, `SecretDirectory`, and optionally `Enabled` (default `true`), `Labels`,
`ConcurrencyCapacity` (default 1), `DisplayName` and `Jobs:<name>:Cron` / `Jobs:<name>:TimeZone` overrides. The options
are validated when the host starts. The runner connects in the background, resolves each job from a fresh DI scope per
run, reports runs an earlier process left unreported, and finishes in-flight runs on shutdown.

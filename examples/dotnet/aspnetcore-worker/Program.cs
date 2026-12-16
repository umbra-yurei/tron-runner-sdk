// docs:start
using Cruma.Tron.Runner;
using Cruma.Tron.Runner.Hosting;

var builder = WebApplication.CreateBuilder(args);

// An ordinary application service; Tron jobs get it from dependency injection like any other consumer.
builder.Services.AddSingleton<IReportService, ReportService>();

// Binds the "Tron" section (Url, WorkerKey, SecretDirectory, Jobs:<name>:Cron, ...), validates it when the host
// starts, and runs the runner as a hosted service. Every [TronJob] class in this assembly is declared to Tron.
builder.Services.AddTronRunner(builder.Configuration.GetSection("Tron"))
    .AddJobsFromAssemblyContaining<Program>();

var app = builder.Build();

app.MapGet("/", () => "aspnetcore-worker is running");

// A delegate job: parameters other than the run context and the cancellation token come from the run's DI scope.
app.MapTronJob("hourly-summary", "0 0 * * * ?",
    async (TronJobContext context, IReportService reports, CancellationToken cancellationToken) =>
    {
        await reports.SendAsync("hourly summary", context.ScheduledFor, cancellationToken);
        return Outcome.Ok($"sent the hourly summary for {context.ScheduledFor:O}");
    });

app.Run();

// A class job: resolved from a fresh DI scope for every run, so constructor injection works as usual.
// appsettings.json overrides this cron through Tron:Jobs:send-report:Cron.
[TronJob("send-report", Cron = "0 30 5 * * ?", TimeZone = "Europe/Stockholm")]
public sealed class SendReportJob(IReportService reports, ILogger<SendReportJob> logger) : ITronJob
{
    public async Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("run {RunId} of {JobName} scheduled for {ScheduledFor}", context.RunId, context.JobName, context.ScheduledFor);
        await reports.SendAsync("daily report", context.ScheduledFor, cancellationToken);
        return Outcome.Ok("sent the daily report");
    }
}
// docs:end

public interface IReportService
{
    Task SendAsync(string report, DateTimeOffset scheduledFor, CancellationToken cancellationToken);
}

public sealed class ReportService(ILogger<ReportService> logger) : IReportService
{
    public Task SendAsync(string report, DateTimeOffset scheduledFor, CancellationToken cancellationToken)
    {
        logger.LogInformation("sending the {Report} for {ScheduledFor}", report, scheduledFor);
        return Task.CompletedTask;
    }
}

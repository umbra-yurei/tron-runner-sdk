// docs:start
using Cruma.Tron.Runner;
using Cruma.Tron.Runner.Hosting;
// docs:hide
using Microsoft.EntityFrameworkCore;
// docs:show

var builder = WebApplication.CreateBuilder(args);

// An ordinary application service; Tron jobs get it from dependency injection like any other consumer.
builder.Services.AddScoped<IReportService, ReportService>();

// docs:hide
// A scoped DbContext. A job resolves it from its run's DI scope, exactly like a request handler does, so each run gets
// its own instance. The connection string comes from configuration (ConnectionStrings:Reports).
builder.Services.AddDbContext<ReportDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Reports")));

// docs:show
// /healthz reports the runner: Healthy while connected with every declaration applied, Degraded otherwise. It is
// never Unhealthy unless you set FailureStatus, so a Tron outage does not make the platform restart the app.
builder.Services.AddHealthChecks().AddTronRunnerCheck();

// Binds the "Tron" section (Url, WorkerKey, SecretDirectory, Jobs:<name>:Cron, ...), validates it when the host
// starts, and runs the runner as a hosted service. Every [TronJob] class in this assembly is declared to Tron.
builder.Services.AddTronRunner(builder.Configuration.GetSection("Tron"))
    .AddJobsFromAssemblyContaining<Program>();

var app = builder.Build();

// docs:hide
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<ReportDbContext>().Database.EnsureCreated();
}

// docs:show
app.MapHealthChecks("/healthz");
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

// Scoped, because it depends on the scoped DbContext: the job's run scope hands it the same instance the job sees.
public sealed class ReportService(ReportDbContext db, ILogger<ReportService> logger) : IReportService
{
    public async Task SendAsync(string report, DateTimeOffset scheduledFor, CancellationToken cancellationToken)
    {
        logger.LogInformation("sending the {Report} for {ScheduledFor}", report, scheduledFor);
        db.Sent.Add(new SentReport { Report = report, ScheduledFor = scheduledFor.ToUniversalTime().ToString("O") });
        await db.SaveChangesAsync(cancellationToken);
    }
}

public sealed class SentReport
{
    public int Id { get; set; }

    public string Report { get; set; } = "";

    public string ScheduledFor { get; set; } = "";
}

public sealed class ReportDbContext(DbContextOptions<ReportDbContext> options) : DbContext(options)
{
    public DbSet<SentReport> Sent => Set<SentReport>();
}

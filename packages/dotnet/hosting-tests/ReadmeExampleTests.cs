using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

// The hosting README's first example is the docs:start / docs:end regions of this file, extracted by tools/examples.ts
// (`npm run check:generated` fails when the README differs). The test runs it against a mock Tron: the job is
// declared, runs through the real DI scope, reports Ok, and the health check is Healthy.
public sealed class ReadmeExampleTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-readme-" + Guid.NewGuid().ToString("N"));
    private MockTron tron = null!;

    public Task InitializeAsync()
    {
        tron = new MockTron();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await tron.DisposeAsync();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TheDocumentedExampleDeclaresRunsAndReportsOkAndIsHealthy()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(TestHost.Config(tron.Url, directory));
        builder.Services.AddScoped<IReportService, ReportService>();
        DocumentedExample(builder);
        using var host = builder.Build();
        await host.StartAsync();

        var session = await tron.NextSessionAsync();
        Assert.Contains(session.Announcement.Jobs!, job => job.Name == "send-report" && job.Cron == "0 30 5 * * *");
        var report = await session.RunAsync("send-report");
        Assert.Equal("sent", report.Outcome.Ok?.ToString());

        var health = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        Assert.Equal(HealthStatus.Healthy, health.Status);
        await host.StopAsync();
    }

    // Never shown as written: only the marked lines are. The host above stands in for the app's `builder`.
    private static void DocumentedExample(IHostApplicationBuilder builder)
    {
        // docs:start
        builder.Services.AddTronRunner(builder.Configuration.GetSection("Tron"))
            .AddJob<SendReportJob>();
        builder.Services.AddHealthChecks().AddTronRunnerCheck();
        // docs:end
    }
}

// docs:start
[TronJob("send-report", Cron = "0 30 5 * * *", TimeZone = "Europe/Stockholm")]
public sealed class SendReportJob(IReportService reports) : ITronJob
{
    public async Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken)
    {
        await reports.SendAsync(context.ScheduledFor, cancellationToken);
        return Outcome.Ok("sent");
    }
}
// docs:end

public interface IReportService
{
    Task SendAsync(DateTimeOffset scheduledFor, CancellationToken cancellationToken);
}

public sealed class ReportService : IReportService
{
    public Task SendAsync(DateTimeOffset scheduledFor, CancellationToken cancellationToken) => Task.CompletedTask;
}

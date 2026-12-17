using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

/// <summary>A clock the test moves by hand, registered as the host's <see cref="TimeProvider"/>.</summary>
internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by) => now += by;
}

public sealed class HealthCheckTests : IAsyncLifetime
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-health-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime time = new();
    private readonly TaskCompletionSource releaseReconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int handshakes;
    private MockTron tron = null!;

    public Task InitializeAsync()
    {
        // The first connection handshakes at once; later ones wait for the test, so it can observe the disconnected state.
        tron = new MockTron(async () =>
        {
            if (Interlocked.Increment(ref handshakes) > 1)
            {
                await releaseReconnect.Task;
            }
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        releaseReconnect.TrySetResult();
        await tron.DisposeAsync();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task HealthyWhileConnectedThenDegradedWhenTheConnectionIsLostAndHealthyAfterReconnecting()
    {
        using var host = Build();
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var healthy = await WaitForAsync(host, HealthStatus.Healthy);
        Assert.Equal("connected to Tron; every job declaration is applied", healthy.Description);
        Assert.Equal(true, healthy.Data[TronRunnerHealthCheckData.Connected]);

        session.Drop();
        var lost = await WaitForAsync(host, HealthStatus.Degraded);
        Assert.Contains(TronRunnerHealth.ReconnectingReason, lost.Description, StringComparison.Ordinal);
        Assert.Equal(false, lost.Data[TronRunnerHealthCheckData.Connected]);

        releaseReconnect.SetResult();
        await tron.NextSessionAsync();
        await WaitForAsync(host, HealthStatus.Healthy);
        await host.StopAsync();
    }

    [Fact]
    public async Task DegradedWhileTronIsUnreachableAtStartup()
    {
        var unreachable = new Uri("http://127.0.0.1:1");
        using var host = TestHost.Build(
            TestHost.Config(unreachable, directory),
            jobs => jobs.AddJob<EchoJob>(),
            services => services.AddHealthChecks().AddTronRunnerCheck());
        await host.StartAsync();

        var report = await WaitForAsync(host, HealthStatus.Degraded, entry => entry.Description!.Contains("unreachable", StringComparison.Ordinal));
        Assert.Equal($"not connected: Tron at {unreachable} is unreachable; retrying", report.Description);
        await host.StopAsync();
    }

    [Fact]
    public async Task ARefusedDeclarationIsDegradedAndNamedButTheRunnerKeepsServing()
    {
        tron.Declare = _ => new JobDeclarationOutcome { Status = Status.Refused, Reason = JobDeclarationRefusalEnum.InvalidCron };
        using var host = Build();
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var report = await WaitForAsync(host, HealthStatus.Degraded, entry => entry.Data[TronRunnerHealthCheckData.Connected] is true);
        Assert.Contains("Tron refused the declaration of echo (InvalidCron)", report.Description, StringComparison.Ordinal);
        Assert.Equal(new[] { "echo (InvalidCron)" }, (string[])report.Data[TronRunnerHealthCheckData.Refused]);
        Assert.Equal(true, report.Data[TronRunnerHealthCheckData.Connected]);

        // FailOnRefusedDeclaration is off: the host keeps running and the handler still serves work.
        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        var ran = await session.RunAsync("echo");
        Assert.NotNull(ran.Outcome.Ok);
        await host.StopAsync();
    }

    [Fact]
    public async Task TheOptInFailureStatusMakesARefusalAndADisconnectUnhealthy()
    {
        tron.Declare = _ => new JobDeclarationOutcome { Status = Status.Refused, Reason = JobDeclarationRefusalEnum.UnknownTimeZone };
        using var host = Build(options => options.FailureStatus = HealthStatus.Unhealthy);
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var refused = await WaitForAsync(host, HealthStatus.Unhealthy, report => report.Data[TronRunnerHealthCheckData.Connected] is true);
        Assert.Contains("echo (UnknownTimeZone)", refused.Description, StringComparison.Ordinal);

        tron.Declare = null;
        session.Drop();
        var lost = await WaitForAsync(host, HealthStatus.Unhealthy, report => report.Data[TronRunnerHealthCheckData.Connected] is false);
        Assert.Contains(TronRunnerHealth.ReconnectingReason, lost.Description, StringComparison.Ordinal);

        releaseReconnect.SetResult();
        await tron.NextSessionAsync();
        await WaitForAsync(host, HealthStatus.Healthy);
        await host.StopAsync();
    }

    [Fact]
    public async Task AConflictStaysHealthyInsideTheWindowAcrossReconnectsAndIsDegradedOnceItPersists()
    {
        tron.Declare = _ => Conflict();
        using var host = Build();
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var settling = await WaitForAsync(host, HealthStatus.Healthy, report => ((string[])report.Data[TronRunnerHealthCheckData.Conflicting]).Length > 0);
        Assert.Contains("the declaration of echo is in conflict, within the", settling.Description, StringComparison.Ordinal);
        Assert.Equal(new[] { "echo" }, (string[])settling.Data[TronRunnerHealthCheckData.Conflicting]);

        // A reconnect that still conflicts keeps the time the conflict was first seen.
        time.Advance(Window - TimeSpan.FromMinutes(1));
        session.Drop();
        await WaitForAsync(host, HealthStatus.Degraded);
        releaseReconnect.SetResult();
        session = await tron.NextSessionAsync();
        await WaitForAsync(host, HealthStatus.Healthy);

        time.Advance(TimeSpan.FromMinutes(1));
        var persisting = await WaitForAsync(host, HealthStatus.Degraded);
        Assert.Contains("the declaration of echo has been in conflict for longer than 00:05:00", persisting.Description, StringComparison.Ordinal);

        // The old side of a rolling deploy goes away: the next answer applies it and the check recovers.
        tron.Declare = null;
        session.Drop();
        await tron.NextSessionAsync();
        var applied = await WaitForAsync(host, HealthStatus.Healthy, report => ((string[])report.Data[TronRunnerHealthCheckData.Conflicting]).Length == 0);
        Assert.Equal("connected to Tron; every job declaration is applied", applied.Description);
        await host.StopAsync();
    }

    [Fact]
    public async Task ADisabledRunnerIsHealthyAndSaysSo()
    {
        var config = new Dictionary<string, string?> { [$"{TestHost.Section}:Enabled"] = "false" };
        using var host = TestHost.Build(config, jobs => jobs.AddJob<EchoJob>(), services => services.AddHealthChecks().AddTronRunnerCheck());
        await host.StartAsync();

        var report = await CheckAsync(host);
        Assert.Equal(HealthStatus.Healthy, report.Status);
        Assert.Equal("the Tron runner is disabled (Tron:Enabled is false)", report.Description);
        await host.StopAsync();
    }

    [Fact]
    public async Task FailOnRefusedDeclarationStopsTheHost()
    {
        tron.Declare = _ => new JobDeclarationOutcome { Status = Status.Refused, Reason = JobDeclarationRefusalEnum.InvalidCron };
        using var host = TestHost.Build(
            TestHost.Config(tron.Url, directory, ("FailOnRefusedDeclaration", "true")),
            jobs => jobs.AddJob<EchoJob>());
        Assert.True(host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<TronRunnerOptions>>().Value.FailOnRefusedDeclaration);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => stopping.TrySetResult());

        await host.StartAsync();
        await tron.NextSessionAsync();
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await host.StopAsync();
    }

    [Fact]
    public void TheCheckIsRegisteredWithItsNameFailureStatusAndTags()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddTronRunnerCheck(options =>
        {
            options.Name = "jobs";
            options.Tags.Add("ready");
        });
        var registration = services.BuildServiceProvider()
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single();
        Assert.Equal("jobs", registration.Name);
        Assert.Equal(HealthStatus.Degraded, registration.FailureStatus);
        Assert.Equal(new[] { "ready" }, registration.Tags);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddHealthChecks().AddTronRunnerCheck(options => options.ConflictWindow = TimeSpan.FromSeconds(-1)));
    }

    private IHost Build(Action<TronRunnerHealthCheckOptions>? configure = null) =>
        TestHost.Build(
            TestHost.Config(tron.Url, directory),
            jobs => jobs.AddJob<EchoJob>(),
            services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddHealthChecks().AddTronRunnerCheck(options =>
                {
                    options.ConflictWindow = Window;
                    configure?.Invoke(options);
                });
            });

    private static JobDeclarationOutcome Conflict() => new()
    {
        Status = Status.Conflict,
        JobId = Guid.NewGuid(),
        Conflict = new JobDeclarationConflict
        {
            Pinned = new DeclaredVersion { DeclarationHash = "old-hash", RunnerVersion = "1.0.0", SdkVersion = "0.3.0" },
            Others = [new DeclaredVersion { DeclarationHash = "new-hash", RunnerVersion = "1.1.0", SdkVersion = "0.3.0" }],
        },
    };

    private static async Task<HealthReportEntry> CheckAsync(IHost host)
    {
        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        return report.Entries[TronRunnerHealthCheckOptions.DefaultName];
    }

    /// <summary>Polls the check until it reports <paramref name="status"/> (and <paramref name="also"/> holds).</summary>
    private static async Task<HealthReportEntry> WaitForAsync(IHost host, HealthStatus status, Func<HealthReportEntry, bool>? also = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        HealthReportEntry last;
        do
        {
            last = await CheckAsync(host);
            if (last.Status == status && (also is null || also(last)))
            {
                return last;
            }

            await Task.Delay(20);
        }
        while (DateTime.UtcNow < deadline);

        throw new Xunit.Sdk.XunitException($"expected {status}, last saw {last.Status}: {last.Description}");
    }
}

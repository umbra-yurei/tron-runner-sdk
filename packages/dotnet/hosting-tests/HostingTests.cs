using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

/// <summary>Builds hosts the way an app does: configuration section, <c>AddTronRunner</c>, job registrations.</summary>
internal static class TestHost
{
    public const string Section = "Tron";

    public static Dictionary<string, string?> Config(Uri url, string secretDirectory, params (string Key, string? Value)[] extra)
    {
        var config = new Dictionary<string, string?>
        {
            [$"{Section}:Url"] = url.ToString(),
            [$"{Section}:WorkerKey"] = "test-worker-key",
            [$"{Section}:SecretDirectory"] = secretDirectory,
        };
        foreach (var (key, value) in extra)
        {
            config[$"{Section}:{key}"] = value;
        }

        return config;
    }

    public static IHost Build(
        Dictionary<string, string?> config,
        Action<TronRunnerBuilder> jobs,
        Action<IServiceCollection>? services = null,
        CapturingLoggerProvider? logs = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(config);
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(15));
        builder.Services.AddScoped<Probe>();
        builder.Services.AddSingleton<RunLog>();
        builder.Services.AddSingleton<Gate>();
        jobs(builder.Services.AddTronRunner(builder.Configuration.GetSection(Section)));
        services?.Invoke(builder.Services);
        return builder.Build();
    }

    public static TronRunnerService Runner(this IHost host) =>
        host.Services.GetServices<IHostedService>().OfType<TronRunnerService>().Single();
}

public sealed class OptionsTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-" + Guid.NewGuid().ToString("N"));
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
    public void EverySettingIsBoundFromTheSection()
    {
        using var host = TestHost.Build(
            TestHost.Config(
                tron.Url,
                directory,
                ("Enabled", "true"),
                ("Labels:0", "env=prod"),
                ("Labels:1", "role=jobs"),
                ("ConcurrencyCapacity", "4"),
                ("DisplayName", "billing pod"),
                ("Jobs:echo:Cron", "0 0 6 * * *"),
                ("Jobs:echo:TimeZone", "Europe/Stockholm")),
            jobs => jobs.AddJob<EchoJob>());

        var options = host.Services.GetRequiredService<IOptions<TronRunnerOptions>>().Value;
        Assert.Equal(tron.Url, options.Url);
        Assert.Equal("test-worker-key", options.WorkerKey);
        Assert.True(options.Enabled);
        Assert.Equal(new[] { "env=prod", "role=jobs" }, options.Labels);
        Assert.Equal(4, options.ConcurrencyCapacity);
        Assert.Equal(directory, options.SecretDirectory);
        Assert.Equal("billing pod", options.DisplayName);
        Assert.Equal("0 0 6 * * *", options.Jobs["echo"].Cron);
        Assert.Equal("Europe/Stockholm", options.Jobs["echo"].TimeZone);
    }

    [Fact]
    public void UnsetSettingsTakeTheirDefaults()
    {
        var options = new TronRunnerOptions();
        Assert.True(options.Enabled);
        Assert.Equal(1, options.ConcurrencyCapacity);
        Assert.Empty(options.Labels);
        Assert.Empty(options.Jobs);
    }

    [Fact]
    public Task AMissingUrlFailsStartup() =>
        AssertStartupFails(Without("Url"), jobs => jobs.AddJob<EchoJob>(), "Tron:Url is required");

    [Fact]
    public Task ARelativeUrlFailsStartup() =>
        AssertStartupFails(With(("Url", "tron.example.com")), jobs => jobs.AddJob<EchoJob>(), "Tron:Url must be an absolute http, https, ws or wss URL");

    [Fact]
    public Task AMissingWorkerKeyFailsStartup() =>
        AssertStartupFails(Without("WorkerKey"), jobs => jobs.AddJob<EchoJob>(), "Tron:WorkerKey is required");

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    public Task ACapacityBelowOneFailsStartup(string capacity) =>
        AssertStartupFails(With(("ConcurrencyCapacity", capacity)), jobs => jobs.AddJob<EchoJob>(), "Tron:ConcurrencyCapacity must be at least 1");

    [Fact]
    public Task AMissingSecretDirectoryFailsStartupWithTheDefaultStore() =>
        AssertStartupFails(Without("SecretDirectory"), jobs => jobs.AddJob<EchoJob>(), "Tron:SecretDirectory is required");

    [Fact]
    public Task AnUnknownZoneInTheAttributeFailsStartup() =>
        AssertStartupFails(With(), jobs => jobs.AddJob<BadZoneJob>(), "job 'bad-zone': [TronJob] TimeZone 'Mars/Olympus_Mons' is not a known IANA time zone");

    [Fact]
    public Task AnUnknownZoneInAnOverrideFailsStartup() =>
        AssertStartupFails(
            With(("Jobs:echo:TimeZone", "Atlantis/Central")),
            jobs => jobs.AddJob<EchoJob>(),
            "job 'echo': Tron:Jobs:echo:TimeZone 'Atlantis/Central' is not a known IANA time zone");

    [Fact]
    public Task AJobWithoutACronFailsStartup() =>
        AssertStartupFails(
            With(),
            jobs => jobs.AddJob<NoCronJob>(),
            "job 'no-cron' has no schedule: set Cron or Manual = true on its [TronJob], or Tron:Jobs:no-cron:Cron or Tron:Jobs:no-cron:Manual=true");

    [Fact]
    public Task ABlankCronOverrideDoesNotHideAMissingCron() =>
        AssertStartupFails(With(("Jobs:no-cron:Cron", "  ")), jobs => jobs.AddJob<NoCronJob>(), "job 'no-cron' has no schedule");

    [Fact]
    public Task AnAttributeWithBothCronAndManualFailsStartup() =>
        AssertStartupFails(With(), jobs => jobs.AddJob<CronAndManualJob>(), "job 'cron-and-manual': [TronJob] sets both Cron and Manual; set one");

    [Fact]
    public Task ACronOverrideTogetherWithManualTrueFailsStartup() =>
        AssertStartupFails(
            With(("Jobs:echo:Cron", "0 0 6 * * *"), ("Jobs:echo:Manual", "true")),
            jobs => jobs.AddJob<EchoJob>(),
            "job 'echo': Tron:Jobs:echo:Cron and Tron:Jobs:echo:Manual=true are both set; set one");

    [Fact]
    public Task ManualFalseOnAManualJobWithoutACronFailsStartup() =>
        AssertStartupFails(With(("Jobs:manual:Manual", "false")), jobs => jobs.AddJob<ManualJob>(), "job 'manual' has no schedule");

    [Fact]
    public void AManualJobPassesValidationAndManualIsBoundFromConfiguration()
    {
        using var host = TestHost.Build(With(("Jobs:echo:Manual", "true")), jobs => jobs.AddJob<ManualJob>().AddJob<EchoJob>());
        // Resolving the options runs the validator, which throws OptionsValidationException on any failure.
        Assert.True(host.Services.GetRequiredService<IOptions<TronRunnerOptions>>().Value.Jobs["echo"].Manual);
    }

    [Theory]
    [MemberData(nameof(CronFixture.Invalid), MemberType = typeof(CronFixture))]
    public Task AnAttributeCronTronRejectsFailsStartup(CronCase cronCase) =>
        AssertStartupFails(
            With(),
            jobs => jobs.Services.AddSingleton(new TronJobRegistration(typeof(PlainOkJob), new TronJobAttribute("fixture") { Cron = cronCase.Expression })),
            $"job 'fixture': [TronJob] Cron '{cronCase.Expression}' is not a cron expression Tron accepts");

    [Theory]
    [MemberData(nameof(CronFixture.Invalid), MemberType = typeof(CronFixture))]
    public Task AnOverrideCronTronRejectsFailsStartup(CronCase cronCase) =>
        AssertStartupFails(
            With(("Jobs:echo:Cron", cronCase.Expression)),
            jobs => jobs.AddJob<EchoJob>(),
            $"job 'echo': Tron:Jobs:echo:Cron '{cronCase.Expression}' is not a cron expression Tron accepts");

    [Theory]
    [MemberData(nameof(CronFixture.Valid), MemberType = typeof(CronFixture))]
    public void EveryCronTronAcceptsPassesValidationFromTheAttributeAndAnOverride(CronCase cronCase)
    {
        using var fromAttribute = TestHost.Build(
            With(),
            jobs => jobs.Services.AddSingleton(new TronJobRegistration(typeof(PlainOkJob), new TronJobAttribute("fixture") { Cron = cronCase.Expression })));
        // Resolving the options runs the validator, which throws OptionsValidationException on any failure.
        Assert.Empty(fromAttribute.Services.GetRequiredService<IOptions<TronRunnerOptions>>().Value.Jobs);

        using var fromOverride = TestHost.Build(With(("Jobs:echo:Cron", cronCase.Expression)), jobs => jobs.AddJob<EchoJob>());
        Assert.Equal(cronCase.Expression, fromOverride.Services.GetRequiredService<IOptions<TronRunnerOptions>>().Value.Jobs["echo"].Cron);
    }

    [Fact]
    public Task AnInvalidOverrideIsRefusedEvenWhenTheAttributeCronIsValid() =>
        AssertStartupFails(
            With(("Jobs:echo:Cron", "0 0 12 * *")),
            jobs => jobs.AddJob<EchoJob>(),
            "job 'echo': Tron:Jobs:echo:Cron '0 0 12 * *' is not a cron expression Tron accepts");

    [Fact]
    public Task TwoJobsWithOneNameFailStartup() =>
        AssertStartupFails(With(), jobs => jobs.AddJob<EchoJob>().AddJob<EchoTwinJob>(), "job name 'echo' is used by more than one class");

    [Fact]
    public Task AnOverrideForNoRegisteredJobFailsStartup() =>
        AssertStartupFails(With(("Jobs:ehco:Cron", "0 0 6 * * *")), jobs => jobs.AddJob<EchoJob>(), "Tron:Jobs:ehco names no registered job");

    [Fact]
    public Task MoreJobsThanTronTakesFailStartup() =>
        AssertStartupFails(
            With(),
            jobs =>
            {
                for (var i = 0; i <= JobDeclaration.MaxPerRunner; i++)
                {
                    jobs.Services.AddSingleton(new TronJobRegistration(typeof(PlainOkJob), new TronJobAttribute($"job-{i}") { Cron = "0 0 5 * * *" }));
                }
            },
            $"{JobDeclaration.MaxPerRunner + 1} jobs are registered; Tron takes at most {JobDeclaration.MaxPerRunner} per runner");

    [Fact]
    public Task AnAttributeAskingForACountWithoutOneFailsStartup() =>
        AssertStartupFails(
            With(),
            jobs => jobs.Services.AddSingleton(new TronJobRegistration(typeof(PlainOkJob), new TronJobAttribute("counted") { Cron = "0 0 5 * * *", Delivery = TronDelivery.AtMost })),
            "job 'counted': Delivery AtMost needs a positive DeliveryCount");

    [Fact]
    public async Task ACustomSecretStoreMakesTheDirectoryOptional()
    {
        using var host = TestHost.Build(Without("SecretDirectory"), jobs => jobs.AddJob<PlainOkJob>(), services => services.AddTronSecretStore<MemorySecretStore>());
        Assert.IsType<MemorySecretStore>(host.Services.GetRequiredService<ISecretStore>());
        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task DisabledRegistersNothingThatConnectsAndTheAppStillStarts()
    {
        var config = new Dictionary<string, string?> { [$"{TestHost.Section}:Enabled"] = "false" };
        using var host = TestHost.Build(config, jobs => jobs.AddJob<EchoJob>());

        await host.StartAsync();
        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<TronRunnerService>());
        Assert.Null(host.Services.GetService<ISecretStore>());
        Assert.False(host.Services.GetRequiredService<IOptions<TronRunnerOptions>>().Value.Enabled);
        await Task.Delay(200);
        await host.StopAsync();
        Assert.Equal(0, tron.Connections);
    }

    [Fact]
    public void AJobClassNeedsTheAttributeAndAJobInterface()
    {
        var builder = new ServiceCollection().AddTronRunner(new ConfigurationBuilder().Build());
        Assert.Contains("has no [TronJobAttribute]", Assert.Throws<ArgumentException>(() => builder.AddJob<UnmarkedJob>()).Message);
        Assert.Contains("implements neither ITronJob nor IPlainTronJob", Assert.Throws<ArgumentException>(() => builder.AddJob<NotAJob>()).Message);
    }

    [Fact]
    public void AssemblyScanningRegistersEveryMarkedClassOnceAsAScopedService()
    {
        var services = new ServiceCollection();
        services.AddTronRunner(new ConfigurationBuilder().Build())
            .AddJob<EchoJob>()
            .AddJobsFromAssemblyContaining<OptionsTests>();

        var marked = typeof(OptionsTests).Assembly.GetTypes()
            .Where(type => type.IsDefined(typeof(TronJobAttribute), inherit: false))
            .ToHashSet();
        var registered = services.Where(d => d.ServiceType == typeof(TronJobRegistration))
            .Select(d => ((TronJobRegistration)d.ImplementationInstance!).JobType!)
            .ToList();
        Assert.Equal(marked.Count, registered.Count);
        Assert.Equal(marked, registered.ToHashSet());
        Assert.DoesNotContain(typeof(UnmarkedJob), registered);
        Assert.All(marked, type => Assert.Equal(ServiceLifetime.Scoped, services.Single(d => d.ServiceType == type).Lifetime));
    }

    private Dictionary<string, string?> With(params (string Key, string? Value)[] extra) => TestHost.Config(tron.Url, directory, extra);

    private Dictionary<string, string?> Without(string key)
    {
        var config = With();
        config.Remove($"{TestHost.Section}:{key}");
        return config;
    }

    private async Task AssertStartupFails(Dictionary<string, string?> config, Action<TronRunnerBuilder> jobs, string expected)
    {
        using var host = TestHost.Build(config, jobs);
        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains(failure.Failures, message => message.Contains(expected, StringComparison.Ordinal));
        await Task.Delay(100);
        Assert.Equal(0, tron.Connections);
    }
}

public sealed class DelegateJobTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-delegate-" + Guid.NewGuid().ToString("N"));
    private MockTron tron = null!;

    public Task InitializeAsync() { tron = new MockTron(); return Task.CompletedTask; }
    public async Task DisposeAsync() { await tron.DisposeAsync(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    [Fact]
    public async Task ParametersComeFromTheRunScopeAndAllReturnFormsAreSupported()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), _ => { });
        var probes = new List<Guid>();
        var contexts = new List<TronJobContext>();
        var tokens = new List<CancellationToken>();
        host.MapTronJob("task-outcome", "0 * * * * *", (TronJobContext context, Probe probe, CancellationToken token) =>
        {
            contexts.Add(context); probes.Add(probe.Id); tokens.Add(token); return Task.FromResult(Outcome.Ok("task outcome"));
        });
        host.MapTronJob("task", "0 * * * * *", (Func<Task>)(() => Task.CompletedTask));
        host.MapTronJob("value-task-outcome", "0 * * * * *", (Func<ValueTask<Outcome>>)(() => ValueTask.FromResult(Outcome.Ok("value task outcome"))));
        host.MapTronJob("value-task", "0 * * * * *", (Func<ValueTask>)(() => ValueTask.CompletedTask));
        host.MapTronJob("outcome", "0 * * * * *", (Func<Outcome>)(() => Outcome.Ok("outcome")));
        host.MapTronJob("void", "0 * * * * *", (Action)(() => { }));
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        Assert.Equal("task outcome", (await session.RunAsync("task-outcome")).Outcome.Ok);
        Assert.Equal("task outcome", (await session.RunAsync("task-outcome")).Outcome.Ok);
        Assert.Equal("completed", (await session.RunAsync("task")).Outcome.Ok);
        Assert.Equal("value task outcome", (await session.RunAsync("value-task-outcome")).Outcome.Ok);
        Assert.Equal("completed", (await session.RunAsync("value-task")).Outcome.Ok);
        Assert.Equal("outcome", (await session.RunAsync("outcome")).Outcome.Ok);
        Assert.Equal("completed", (await session.RunAsync("void")).Outcome.Ok);
        await host.StopAsync();

        Assert.Equal(2, contexts.Count);
        Assert.All(contexts, context => Assert.Equal("task-outcome", context.JobName));
        Assert.NotEqual(probes[0], probes[1]);
        Assert.All(tokens, token => Assert.True(token.CanBeCanceled));
    }

    [Fact]
    public async Task InvalidParameterAndReturnTypesFailAtStartup()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), _ => { });
        host.MapTronJob("bad-parameter", "0 * * * * *", (Func<Unregistered, Task>)(_ => Task.CompletedTask));
        host.MapTronJob("bad-return", "0 * * * * *", (Func<int>)(() => 3));
        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains(failure.Failures, message => message.Contains("cannot be resolved", StringComparison.Ordinal));
        Assert.Contains(failure.Failures, message => message.Contains("return type", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADelegateThatThrowsReportsErrWithItsMessage()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), _ => { });
        host.MapTronJob("sync-throw", "0 * * * * *", (Action)(() => throw new InvalidOperationException("disk full")));
        host.MapTronJob("async-throw", "0 * * * * *", (Func<Task<Outcome>>)(async () =>
        {
            await Task.Yield();
            throw new TimeoutException("upstream timed out");
        }));
        host.MapTronJob("value-task-throw", "0 * * * * *", (Func<ValueTask>)(async () =>
        {
            await Task.Yield();
            throw new ArgumentException("bad input");
        }));
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var syncThrew = await session.RunAsync("sync-throw");
        var asyncThrew = await session.RunAsync("async-throw");
        var valueTaskThrew = await session.RunAsync("value-task-throw");
        await host.StopAsync();

        Assert.Null(syncThrew.Outcome.Ok);
        Assert.Equal("disk full", syncThrew.Outcome.Err);
        Assert.Equal("upstream timed out", asyncThrew.Outcome.Err);
        Assert.Equal("bad input", valueTaskThrew.Outcome.Err);
    }

    [Fact]
    public async Task ConfigurationOverridesWinOverADelegatesDeclaration()
    {
        using var host = TestHost.Build(
            TestHost.Config(tron.Url, directory, ("Jobs:mapped:Cron", "0 15 6 * * 1-5"), ("Jobs:mapped:TimeZone", "America/New_York")),
            _ => { });
        host.MapTronJob(new TronJobAttribute("mapped") { Cron = "0 0 1 * * *", TimeZone = "Europe/Stockholm", Overlap = Overlap.Skip },
            (Action)(() => { }));
        host.MapTronJob("plain", "0 30 2 * * *", (Action)(() => { }));
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        await host.StopAsync();

        var mapped = session.Announcement.Jobs.Single(job => job.Name == "mapped");
        Assert.Equal("mapped", mapped.HandlerKey);
        Assert.Equal("0 15 6 * * 1-5", mapped.Cron);
        Assert.Equal("America/New_York", mapped.TimeZone);
        Assert.Equal(OverlapPolicyEnum.Skip, mapped.OverlapPolicy);
        Assert.Equal("0 30 2 * * *", session.Announcement.Jobs.Single(job => job.Name == "plain").Cron);
    }

    [Fact]
    public async Task ADelegateIsDeclaredManualOrOnACronFromATronSchedule()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), _ => { });
        host.MapTronJob("on-demand", TronSchedule.Manual, (Action)(() => { }));
        host.MapTronJob("nightly", TronSchedule.Cron("0 30 2 * * *"), (Action)(() => { }));
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        await host.StopAsync();

        var manual = session.Announcement.Jobs.Single(job => job.Name == "on-demand");
        Assert.True(manual.Manual);
        Assert.Null(manual.Cron);
        var nightly = session.Announcement.Jobs.Single(job => job.Name == "nightly");
        Assert.Equal("0 30 2 * * *", nightly.Cron);
        Assert.Null(nightly.Manual);
        Assert.Throws<ArgumentException>(() => TronSchedule.Cron(" "));
    }

    [Fact]
    public async Task ADelegateNamedLikeAClassJobFailsAtStartup()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<EchoJob>());
        host.MapTronJob("echo", "0 0 1 * * *", (Action)(() => { }));
        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains(exception.Failures, failure => failure.Contains("job name 'echo' is used by more than one job", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DelegatesMappedAfterTheOptionsWereResolvedAreStillValidatedAtStartup()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<EchoJob>());
        // Something (a health check, app code) reads the options before the delegates are mapped. Both option caches then
        // hold a value validated without the delegates, and neither ValidateOnStart nor the runner service validates again.
        Assert.True(host.Services.GetRequiredService<IOptionsMonitor<TronRunnerOptions>>().CurrentValue.Enabled);
        Assert.True(host.Services.GetRequiredService<IOptions<TronRunnerOptions>>().Value.Enabled);
        host.MapTronJob("echo", "0 0 1 * * *", (Action)(() => { }));
        host.MapTronJob("bad-parameter", "0 * * * * *", (Func<Unregistered, Task>)(_ => Task.CompletedTask));
        host.MapTronJob("bad-return", "0 * * * * *", (Func<int>)(() => 3));

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains(failure.Failures, message => message.Contains("job name 'echo' is used by more than one job", StringComparison.Ordinal));
        Assert.Contains(failure.Failures, message => message.Contains("cannot be resolved", StringComparison.Ordinal));
        Assert.Contains(failure.Failures, message => message.Contains("return type", StringComparison.Ordinal));
        Assert.Equal(0, tron.Connections);
    }

    [Fact]
    public void MappingWithoutAddTronRunnerNamesTheMissingCall()
    {
        using var host = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true }).Build();
        var failure = Assert.Throws<InvalidOperationException>(() => host.MapTronJob("job", "0 * * * * *", (Action)(() => { })));
        Assert.Contains("AddTronRunner", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MappingAfterStartIsRejected()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), _ => { });
        host.MapTronJob("before", "0 * * * * *", (Action)(() => { }));
        await host.StartAsync();
        Assert.Contains("before the host is started", Assert.Throws<InvalidOperationException>(() =>
            host.MapTronJob("after", "0 * * * * *", (Action)(() => { }))).Message);
        await host.StopAsync();
    }

    private sealed class Unregistered;
}

public sealed class RunnerHostingTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-" + Guid.NewGuid().ToString("N"));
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
    public async Task TheAttributeIsDeclaredWithConfigurationOverridingCronAndZone()
    {
        using var host = TestHost.Build(
            TestHost.Config(tron.Url, directory, ("Jobs:declared:Cron", "0 15 6 * * 1-5"), ("Jobs:declared:TimeZone", "America/New_York"), ("Labels:0", "env=test"), ("DisplayName", "hosting tests"), ("ConcurrencyCapacity", "3")),
            jobs => jobs.AddJob<DeclaredJob>().AddJob<MinimalJob>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        await host.StopAsync();

        var announcement = session.Announcement;
        Assert.Equal(new[] { "declared", "minimal" }, announcement.HandlerKeys.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "env=test" }, announcement.Labels);
        Assert.Equal("hosting tests", announcement.DisplayName);
        Assert.Equal(3, announcement.ConcurrencyCapacity);

        var declared = announcement.Jobs.Single(job => job.Name == "declared");
        Assert.Equal("declared", declared.HandlerKey);
        Assert.Equal("0 15 6 * * 1-5", declared.Cron);
        Assert.Equal("America/New_York", declared.TimeZone);
        Assert.Equal(OverlapPolicyEnum.Skip, declared.OverlapPolicy);
        Assert.Equal(3, declared.RetryPolicy.MaxAttempts);
        Assert.Equal(RetryBackoffEnum.Fixed, declared.RetryPolicy.Backoff);
        Assert.Equal(10, declared.RetryPolicy.BackoffSeconds);
        Assert.Equal(60, declared.RetryPolicy.MaxBackoffSeconds);
        Assert.True(declared.RetryPolicy.OnErr);
        Assert.True(declared.RetryPolicy.OnAcceptTimeout);
        Assert.True(declared.RetryPolicy.OnDisconnect);
        Assert.Equal(Policy.DeferredUntilRunner, declared.MissedRun.Policy);
        Assert.Equal(3, declared.MissedRun.Limit);
        Assert.Equal(Mode.AdvancedAtLeast, declared.DeliveryMode.Mode);
        Assert.Equal(2, declared.DeliveryMode.Count);
        Assert.Equal(45, declared.DeliveryTimeoutSeconds);
        Assert.Equal(120, declared.LatenessThresholdSeconds);
        Assert.Equal(30, declared.MissGraceSeconds);
        Assert.Equal(new[] { NotificationEventElement.Failed, NotificationEventElement.Recovered }, declared.Notifications.Events);
        Assert.Equal(3600, declared.Notifications.ReminderIntervalSeconds);

        // Unset attribute settings stay unset, so Tron applies its defaults for a declared job.
        var minimal = announcement.Jobs.Single(job => job.Name == "minimal");
        Assert.Equal("0 * * * * *", minimal.Cron);
        Assert.Null(minimal.TimeZone);
        Assert.Null(minimal.OverlapPolicy);
        Assert.Null(minimal.RetryPolicy);
        Assert.Null(minimal.MissedRun);
        Assert.Null(minimal.DeliveryMode);
        Assert.Null(minimal.DeliveryTimeoutSeconds);
        Assert.Null(minimal.LatenessThresholdSeconds);
        Assert.Null(minimal.MissGraceSeconds);
        Assert.Null(minimal.Notifications);
    }

    [Fact]
    public async Task AManualJobIsDeclaredWithoutACronAndConfigurationSwitchesJobsBetweenCronAndManual()
    {
        using (var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<ManualJob>().AddJob<EchoJob>()))
        {
            await host.StartAsync();
            var session = await tron.NextSessionAsync();
            await host.StopAsync();

            var manual = session.Announcement.Jobs.Single(job => job.Name == "manual");
            Assert.True(manual.Manual);
            Assert.Null(manual.Cron);
            var echo = session.Announcement.Jobs.Single(job => job.Name == "echo");
            Assert.Equal("0 0 5 * * *", echo.Cron);
            Assert.Null(echo.Manual);
        }

        using (var host = TestHost.Build(
            TestHost.Config(tron.Url, directory, ("Jobs:manual:Cron", "0 15 6 * * *"), ("Jobs:echo:Manual", "true")),
            jobs => jobs.AddJob<ManualJob>().AddJob<EchoJob>()))
        {
            await host.StartAsync();
            var session = await tron.NextSessionAsync();
            await host.StopAsync();

            var scheduled = session.Announcement.Jobs.Single(job => job.Name == "manual");
            Assert.Equal("0 15 6 * * *", scheduled.Cron);
            Assert.Null(scheduled.Manual);
            var manualEcho = session.Announcement.Jobs.Single(job => job.Name == "echo");
            Assert.True(manualEcho.Manual);
            Assert.Null(manualEcho.Cron);
        }
    }

    [Fact]
    public async Task EachRunGetsItsOwnScopeWhichIsDisposedAfterwards()
    {
        var logs = new CapturingLoggerProvider();
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<EchoJob>(), logs: logs);
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var firstRun = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var scheduledFor = new DateTimeOffset(2026, 12, 9, 5, 0, 0, TimeSpan.Zero);
        await session.SendWorkAsync(deliveryId, "echo", firstRun, jobId, scheduledFor);
        await session.AcceptAsync(deliveryId);
        var first = await session.ReceiveReportAsync();
        var second = await session.RunAsync("echo");
        await host.StopAsync();

        Assert.Equal("ran echo", first.Outcome.Ok);
        Assert.Equal("ran echo", second.Outcome.Ok);
        var runs = host.Services.GetRequiredService<RunLog>().Runs.ToArray();
        Assert.Equal(2, runs.Length);
        Assert.NotEqual(runs[0].Probe.Id, runs[1].Probe.Id);
        Assert.All(runs, run => Assert.True(run.Probe.Disposed));
        Assert.All(runs, run => Assert.Same(run.Probe, run.FromContextScope));

        var context = runs[0].Context;
        Assert.Equal(deliveryId, context.DeliveryId);
        Assert.Equal(firstRun, context.RunId);
        Assert.Equal(jobId, context.JobId);
        Assert.Equal("echo", context.JobName);
        Assert.Equal(scheduledFor, context.ScheduledFor);

        var logged = logs.Entries.First(entry => entry.Message == "echo running");
        Assert.Equal("echo", logged.Scope[TronRunLogScope.JobNameKey]);
        Assert.Equal(firstRun, logged.Scope[TronRunLogScope.RunIdKey]);
    }

    [Fact]
    public async Task APlainJobReportsOkAndAnExceptionReportsErrWithItsMessage()
    {
        using var host = TestHost.Build(
            TestHost.Config(tron.Url, directory),
            jobs => jobs.AddJob<PlainOkJob>().AddJob<PlainThrowsJob>().AddJob<OutcomeThrowsJob>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var ok = await session.RunAsync("plain-ok");
        var plainThrew = await session.RunAsync("plain-throws");
        var outcomeThrew = await session.RunAsync("outcome-throws");
        await host.StopAsync();

        Assert.Equal(TronJobRegistration.PlainJobCompletedMessage, ok.Outcome.Ok);
        Assert.Null(ok.Outcome.Err);
        Assert.Equal("disk full", plainThrew.Outcome.Err);
        Assert.Null(plainThrew.Outcome.Ok);
        Assert.Equal("upstream timed out", outcomeThrew.Outcome.Err);
    }

    [Fact]
    public async Task ADeliveryLeftPendingByACrashIsReportedAsErrOnStart()
    {
        var crashed = Guid.NewGuid();
        await new FileSecretStore(directory).SaveAsync(crashed, "kept-secret", default);

        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<PlainOkJob>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        var report = await session.ReceiveReportAsync();
        await host.Runner().Started.WaitAsync(TimeSpan.FromSeconds(10));
        await host.StopAsync();

        Assert.Equal(crashed, report.DeliveryId);
        Assert.Equal("kept-secret", report.Secret);
        Assert.Equal(TronRunnerService.RestartedBeforeReportingMessage, report.Outcome.Err);
        Assert.Empty(await new FileSecretStore(directory).PendingAsync(default));
    }

    [Fact]
    public async Task PendingRecoveryUsesTheRegisteredSecretStore()
    {
        var store = new MemorySecretStore();
        var crashed = Guid.NewGuid();
        store.Secrets[crashed] = "from-memory";
        var config = TestHost.Config(tron.Url, directory);
        config.Remove($"{TestHost.Section}:SecretDirectory");

        using var host = TestHost.Build(config, jobs => jobs.AddJob<PlainOkJob>(), services =>
        {
            services.AddSingleton(store);
            services.AddTronSecretStore<MemorySecretStore>();
        });
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        var report = await session.ReceiveReportAsync();
        await host.Runner().Started.WaitAsync(TimeSpan.FromSeconds(10));
        await host.StopAsync();

        Assert.Equal("from-memory", report.Secret);
        Assert.Empty(store.Secrets);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task HostShutdownFinishesAndReportsAnInFlightRun()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<BlockingJob>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        var gate = host.Services.GetRequiredService<Gate>();

        var deliveryId = Guid.NewGuid();
        await session.SendWorkAsync(deliveryId, "blocking", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await session.AcceptAsync(deliveryId);
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var stopping = host.StopAsync();
        await Task.Delay(300);
        Assert.False(stopping.IsCompleted, "the host stopped before its in-flight run finished");

        gate.Release.TrySetResult();
        var report = await session.ReceiveReportAsync();
        await stopping.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(deliveryId, report.DeliveryId);
        Assert.Equal("finished after release", report.Outcome.Ok);
        Assert.Empty(await new FileSecretStore(directory).PendingAsync(default));
    }

    [Fact]
    public async Task StartReturnsBeforeTronHasAnswered()
    {
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var slow = new MockTron(beforeHandshake: () => handshake.Task);
        using var host = TestHost.Build(TestHost.Config(slow.Url, directory), jobs => jobs.AddJob<PlainOkJob>());

        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(host.Runner().Started.IsCompleted);

        handshake.TrySetResult();
        var session = await slow.NextSessionAsync();
        Assert.Equal(TronJobRegistration.PlainJobCompletedMessage, (await session.RunAsync("plain-ok")).Outcome.Ok);
        await host.StopAsync();
    }

    [Fact]
    public async Task AnUnreachableTronIsRetriedInTheBackground()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var host = TestHost.Build(TestHost.Config(new Uri($"http://127.0.0.1:{port}"), directory), jobs => jobs.AddJob<PlainOkJob>());

        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        Assert.False(host.Runner().Started.IsCompleted, "the runner gave up on an unreachable Tron");
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(host.Runner().Started.IsCompletedSuccessfully);
    }
}

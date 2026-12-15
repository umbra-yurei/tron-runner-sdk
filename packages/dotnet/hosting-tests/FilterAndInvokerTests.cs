using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

public sealed class FilterAndInvokerTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-invoker-" + Guid.NewGuid().ToString("N"));
    private MockTron tron = null!;

    public Task InitializeAsync()
    {
        tron = new MockTron();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await tron.DisposeAsync();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task FiltersWrapAJobInRegistrationOrder()
    {
        var trace = new FilterTrace();
        using var host = Build(
            jobs => jobs.UseJobFilter<FirstFilter>().UseJobFilter<SecondFilter>(),
            services => services.AddSingleton(trace));
        host.MapTronJob("filtered", "0 * * * * *", (Action)(() => trace.Events.Enqueue("job")));

        var outcome = await new TronJobInvoker(host).InvokeAsync("filtered");

        Assert.True(outcome.IsOk);
        Assert.Equal("completed", outcome.Message);
        Assert.Equal(new[] { "first before", "second before", "job", "second after", "first after" }, trace.Events);
    }

    [Fact]
    public async Task AFilterCanShortCircuitAJob()
    {
        var ran = false;
        using var host = Build(jobs => jobs.UseJobFilter<ShortCircuitFilter>());
        host.MapTronJob("blocked", "0 * * * * *", (Action)(() => ran = true));

        var outcome = await new TronJobInvoker(host).InvokeAsync("blocked");

        Assert.True(outcome.IsOk);
        Assert.Equal("filtered", outcome.Message);
        Assert.False(ran);
    }

    [Fact]
    public async Task AThrowingFilterIsMappedToErrByTheOutermostBoundary()
    {
        using var host = Build(jobs => jobs.UseJobFilter<ThrowingFilter>());
        host.MapTronJob("throwing-filter", "0 * * * * *", (Action)(() => { }));

        var outcome = await new TronJobInvoker(host).InvokeAsync("throwing-filter");

        Assert.False(outcome.IsOk);
        Assert.Equal("filter failed", outcome.Message);
    }

    [Fact]
    public async Task AFilterAndJobResolveDependenciesFromTheSameDisposedScope()
    {
        var observed = new ScopedObservation();
        using var host = Build(
            jobs => jobs.UseJobFilter<ScopedFilter>(),
            services => services.AddSingleton(observed));
        host.MapTronJob("scoped", "0 * * * * *", (Probe probe) => observed.JobProbe = probe);

        await new TronJobInvoker(host).InvokeAsync("scoped");

        Assert.Same(observed.FilterProbe, observed.JobProbe);
        Assert.True(observed.FilterProbe!.Disposed);
    }

    [Fact]
    public async Task InvokerRunsAClassJobWithItsScopedDependencyAndFakeContext()
    {
        using var host = Build(jobs => jobs.AddJob<EchoJob>());
        var runId = Guid.NewGuid();
        var scheduledFor = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        var seed = new TronJobContext { RunId = runId, ScheduledFor = scheduledFor };
        var outcome = await new TronJobInvoker(host.Services).InvokeAsync("echo", seed);

        Assert.True(outcome.IsOk);
        Assert.Equal("ran echo", outcome.Message);
        var run = host.Services.GetRequiredService<RunLog>().Runs.Single();
        Assert.Equal(runId, run.Context.RunId);
        Assert.Equal(scheduledFor, run.Context.ScheduledFor);
        Assert.Equal("echo", run.Context.JobName);
        Assert.Same(run.Probe, run.FromContextScope);
        Assert.True(run.Probe.Disposed);
        Assert.Equal(string.Empty, seed.JobName);
        Assert.Null(seed.Services.GetService(typeof(Probe)));
    }

    [Fact]
    public async Task InvokerRunsAMappedDelegateWithScopedParameters()
    {
        Probe? seen = null;
        using var host = Build(_ => { });
        host.MapTronJob("delegate", "0 * * * * *", (Action<Probe>)(probe => seen = probe));

        var outcome = await new TronJobInvoker(host).InvokeAsync("delegate");

        Assert.True(outcome.IsOk);
        Assert.Equal("completed", outcome.Message);
        Assert.NotNull(seen);
        Assert.True(seen.Disposed);
    }

    private IHost Build(Action<TronRunnerBuilder> jobs, Action<IServiceCollection>? services = null) =>
        TestHost.Build(TestHost.Config(tron.Url, directory), jobs, services);
}

public sealed class FilterTrace
{
    public ConcurrentQueue<string> Events { get; } = new();
}

public sealed class FirstFilter(FilterTrace trace) : ITronJobFilter
{
    public async Task<Outcome> InvokeAsync(TronJobContext context, TronJobDelegate next, CancellationToken cancellationToken)
    {
        trace.Events.Enqueue("first before");
        var outcome = await next(context, cancellationToken);
        trace.Events.Enqueue("first after");
        return outcome;
    }
}

public sealed class SecondFilter(FilterTrace trace) : ITronJobFilter
{
    public async Task<Outcome> InvokeAsync(TronJobContext context, TronJobDelegate next, CancellationToken cancellationToken)
    {
        trace.Events.Enqueue("second before");
        var outcome = await next(context, cancellationToken);
        trace.Events.Enqueue("second after");
        return outcome;
    }
}

public sealed class ShortCircuitFilter : ITronJobFilter
{
    public Task<Outcome> InvokeAsync(TronJobContext context, TronJobDelegate next, CancellationToken cancellationToken) =>
        Task.FromResult(Outcome.Ok("filtered"));
}

public sealed class ThrowingFilter : ITronJobFilter
{
    public Task<Outcome> InvokeAsync(TronJobContext context, TronJobDelegate next, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("filter failed");
}

public sealed class ScopedObservation
{
    public Probe? FilterProbe { get; set; }
    public Probe? JobProbe { get; set; }
}

public sealed class ScopedFilter(Probe probe, ScopedObservation observed) : ITronJobFilter
{
    public async Task<Outcome> InvokeAsync(TronJobContext context, TronJobDelegate next, CancellationToken cancellationToken)
    {
        observed.FilterProbe = probe;
        return await next(context, cancellationToken);
    }
}

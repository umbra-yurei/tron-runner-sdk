using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Cruma.Tron.Runner.Hosting.Tests;

// Every class here marked with [TronJob] is a valid job class, so AddJobsFromAssemblyContaining can scan this
// assembly. Some are deliberately invalid *configurations* (no schedule, both cron and manual, a bad zone, a shared name); validation, not
// registration, refuses those.

/// <summary>A scoped service: one instance per run, disposed when the run's scope ends.</summary>
public sealed class Probe : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();

    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}

/// <summary>What <see cref="EchoJob"/> saw on each run.</summary>
public sealed class RunLog
{
    public ConcurrentQueue<(TronJobContext Context, Probe Probe, Probe FromContextScope)> Runs { get; } = new();
}

/// <summary>Lets a test hold <see cref="BlockingJob"/> mid-run.</summary>
public sealed class Gate
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[TronJob("echo", Cron = "0 0 5 * * *")]
public sealed class EchoJob(Probe probe, RunLog log, ILogger<EchoJob> logger) : ITronJob
{
    public Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("echo running");
        log.Runs.Enqueue((context, probe, (Probe)context.Services.GetService(typeof(Probe))!));
        return Task.FromResult(Outcome.Ok($"ran {context.JobName}"));
    }
}

[TronJob("plain-ok", Cron = "0 0 5 * * *")]
public sealed class PlainOkJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[TronJob("plain-throws", Cron = "0 0 5 * * *")]
public sealed class PlainThrowsJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("disk full");
}

[TronJob("outcome-throws", Cron = "0 0 5 * * *")]
public sealed class OutcomeThrowsJob : ITronJob
{
    public async Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken)
    {
        await Task.Yield();
        throw new TimeoutException("upstream timed out");
    }
}

[TronJob("returns-err", Cron = "0 0 5 * * *")]
public sealed class ReturnsErrJob : ITronJob
{
    public const string Message = "quota exceeded";

    public Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Outcome.Err(Message));
}

[TronJob("blocking", Cron = "0 0 5 * * *")]
public sealed class BlockingJob(Gate gate) : ITronJob
{
    public async Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken)
    {
        gate.Started.TrySetResult();
        await gate.Release.Task.WaitAsync(cancellationToken);
        return Outcome.Ok("finished after release");
    }
}

[TronJob(
    "declared",
    Cron = "0 0 5 * * *",
    TimeZone = "Europe/Stockholm",
    Overlap = Overlap.Skip,
    Retries = 2,
    RetryBackoff = Backoff.Fixed,
    RetryBackoffSeconds = 10,
    RetryMaxBackoffSeconds = 60,
    MissedRunLimit = 3,
    Delivery = TronDelivery.AtLeast,
    DeliveryCount = 2,
    DeliveryTimeoutSeconds = 45,
    LatenessThresholdSeconds = 120,
    MissGraceSeconds = 30,
    Notify = new[] { NotifyOn.Failed, NotifyOn.Recovered },
    ReminderIntervalSeconds = 3600)]
public sealed class DeclaredJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[TronJob("minimal", Cron = "0 * * * * *")]
public sealed class MinimalJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[TronJob("no-cron")]
public sealed class NoCronJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[TronJob("manual", Manual = true)]
public sealed class ManualJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[TronJob("cron-and-manual", Cron = "0 0 5 * * *", Manual = true)]
public sealed class CronAndManualJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[TronJob("bad-zone", Cron = "0 0 5 * * *", TimeZone = "Mars/Olympus_Mons")]
public sealed class BadZoneJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[TronJob("echo", Cron = "0 0 6 * * *")]
public sealed class EchoTwinJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A job without the attribute: it has no name, so it cannot be registered.</summary>
public sealed class UnmarkedJob : IPlainTronJob
{
    public Task RunAsync(TronJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Not a job at all.</summary>
public sealed class NotAJob;

/// <summary>An in-memory secret store, for <c>AddTronSecretStore</c>.</summary>
public sealed class MemorySecretStore : ISecretStore
{
    public ConcurrentDictionary<Guid, string> Secrets { get; } = new();

    public ValueTask SaveAsync(Guid deliveryId, string secret, CancellationToken cancellationToken)
    {
        Secrets[deliveryId] = secret;
        return ValueTask.CompletedTask;
    }

    public ValueTask<string?> LoadAsync(Guid deliveryId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Secrets.TryGetValue(deliveryId, out var secret) ? secret : null);

    public ValueTask RemoveAsync(Guid deliveryId, CancellationToken cancellationToken)
    {
        Secrets.TryRemove(deliveryId, out _);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<Guid>> PendingAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<Guid>>(Secrets.Keys.ToList());
}

/// <summary>Captures log entries with the scope properties active when each was written.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<(string Category, string Message, IReadOnlyDictionary<string, object?> Scope)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => owner.scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scope = new Dictionary<string, object?>(StringComparer.Ordinal);
            owner.scopes.ForEachScope(
                (value, into) =>
                {
                    if (value is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        foreach (var pair in pairs)
                        {
                            into[pair.Key] = pair.Value;
                        }
                    }
                },
                scope);
            owner.Entries.Enqueue((category, formatter(state, exception), scope));
        }
    }
}

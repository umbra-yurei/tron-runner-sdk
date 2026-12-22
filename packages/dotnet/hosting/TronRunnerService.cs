using System.Diagnostics.Metrics;
using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// Runs the <see cref="RunnerClient"/> for the host. <see cref="StartAsync"/> returns at once and connects in the
/// background; once connected it reports every delivery a previous process accepted and never reported. A Tron that
/// cannot be reached is retried with backoff; a refused key or announcement is logged and ends the runner, never the
/// app. <see cref="StopAsync"/> finishes and reports in-flight runs within the host's shutdown token.
/// </summary>
internal sealed class TronRunnerService : IHostedService, IAsyncDisposable
{
    /// <summary>The <see cref="Outcome.Err"/> reported for a delivery a previous process accepted and never reported.</summary>
    internal const string RestartedBeforeReportingMessage = "the runner restarted before reporting this run";

    /// <summary>The category the base SDK logs under (declaration results, the unsupported-declarations notice).</summary>
    internal const string RunnerLogCategory = "Cruma.Tron.Runner";

    private readonly TronRunnerOptions options;
    private readonly TronJobRegistry registry;
    private readonly TronRunnerConfigurationPath path;
    private readonly IServiceProviderIsService services;
    private IReadOnlyList<TronJobRegistration> jobs = [];
    private readonly ISecretStore store;
    private readonly IServiceScopeFactory scopes;
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger logger;
    private readonly TronRunInstruments instruments;
    private readonly TronRunnerHealth health;
    private readonly IHostApplicationLifetime? lifetime;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private Task? background;
    private RunnerClient? client;
    private bool disposed;

    public TronRunnerService(
        IOptions<TronRunnerOptions> options,
        TronJobRegistry jobs,
        ISecretStore store,
        IServiceScopeFactory scopes,
        ILoggerFactory loggerFactory,
        TronRunnerConfigurationPath path,
        IServiceProviderIsService services,
        TronRunnerHealth health,
        IMeterFactory? meterFactory = null,
        IHostApplicationLifetime? lifetime = null)
    {
        this.options = options.Value;
        registry = jobs;
        this.path = path;
        this.services = services;
        this.store = store;
        this.scopes = scopes;
        this.loggerFactory = loggerFactory;
        logger = loggerFactory.CreateLogger<TronRunnerService>();
        instruments = new TronRunInstruments(meterFactory);
        this.health = health;
        this.lifetime = lifetime;
    }

    /// <summary>The first wait before retrying an unreachable Tron; it doubles up to <see cref="MaxConnectRetryDelay"/>.</summary>
    internal TimeSpan InitialConnectRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between attempts to reach Tron at startup.</summary>
    internal TimeSpan MaxConnectRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Completes when the background connect and pending-report recovery have finished (tests).</summary>
    internal Task Started => background ?? Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The options may have been validated before every delegate was mapped (anything resolving them between
        // Build() and MapTronJob caches the result), so the final job list is checked again here.
        jobs = registry.Freeze();
        var failures = TronRunnerOptionsValidator.JobFailures(jobs, options, path, services);
        if (failures.Count > 0)
        {
            throw new OptionsValidationException(Options.DefaultName, typeof(TronRunnerOptions), failures);
        }

        background = Task.Run(() => RunAsync(stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        health.NotConnected(TronRunnerHealth.StoppedReason);
        if (background is not null)
        {
            try
            {
                await background.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        var running = TakeClient();
        if (running is null)
        {
            return;
        }

        try
        {
            await running.StopAsync(cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Tron runner stopped after finishing its in-flight runs");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("host shutdown timed out before in-flight Tron runs finished; they are reported on the next start");
        }
        finally
        {
            await running.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        stopping.Cancel();
        if (TakeClient() is { } running)
        {
            await running.DisposeAsync().ConfigureAwait(false);
        }

        stopping.Dispose();
        instruments.Dispose();
    }

    private RunnerClient? TakeClient()
    {
        lock (gate)
        {
            var taken = client;
            client = null;
            return taken;
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            if (jobs.Count == 0)
            {
                logger.LogWarning("Tron runner is enabled but no job is registered; it does not connect");
                health.NotConnected(TronRunnerHealth.NoJobsReason);
                return;
            }

            // Read before connecting: everything in the store now was accepted by an earlier process.
            var pending = await store.PendingAsync(token).ConfigureAwait(false);
            var connected = await ConnectAsync(token).ConfigureAwait(false);
            if (connected is not null)
            {
                await ReportPendingAsync(connected, pending, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Tron runner failed to start; the app keeps running without it");
            health.NotConnected($"the runner failed to start: {ex.Message}");
        }
    }

    private async Task<RunnerClient?> ConnectAsync(CancellationToken token)
    {
        var delay = InitialConnectRetryDelay;
        while (true)
        {
            var candidate = CreateClient();
            try
            {
                await candidate.ConnectAsync(token).ConfigureAwait(false);
            }
            catch (ConnectFailedException ex) when (ex.Reason == ConnectFailureEnum.Unreachable && !token.IsCancellationRequested)
            {
                await candidate.DisposeAsync().ConfigureAwait(false);
                logger.LogWarning(ex, "Tron at {Url} is unreachable; retrying in {Delay}", options.Url, delay);
                health.NotConnected($"Tron at {options.Url} is unreachable; retrying");
                await Task.Delay(delay, token).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxConnectRetryDelay.Ticks));
                continue;
            }
            catch (ConnectFailedException ex)
            {
                await candidate.DisposeAsync().ConfigureAwait(false);
                logger.LogError(ex, "Tron refused this runner ({Reason}); it does not retry until the app restarts", ex.Reason);
                health.NotConnected($"Tron refused this runner ({ex.Reason}); it does not retry until the app restarts");
                return null;
            }
            catch
            {
                await candidate.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            lock (gate)
            {
                if (!disposed)
                {
                    client = candidate;
                    logger.LogInformation("Tron runner connected to {Url} with {JobCount} job(s)", options.Url, jobs.Count);
                    return candidate;
                }
            }

            await candidate.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private async Task ReportPendingAsync(RunnerClient connected, IReadOnlyList<Guid> pending, CancellationToken token)
    {
        foreach (var deliveryId in pending)
        {
            try
            {
                await connected.ReportPendingAsync(deliveryId, Outcome.Err(RestartedBeforeReportingMessage), token).ConfigureAwait(false);
                logger.LogWarning("reported delivery {DeliveryId}, left unreported by an earlier process, as failed", deliveryId);
            }
            catch (ReportRejectedException ex)
            {
                // Every rejection is final (not in flight, unknown, wrong secret): the secret can never be used again.
                await store.RemoveAsync(deliveryId, token).ConfigureAwait(false);
                logger.LogWarning("Tron rejected the report of delivery {DeliveryId} left by an earlier process ({Reason}); its secret was removed", deliveryId, ex.Reason);
            }
            catch (MissingSecretException)
            {
                logger.LogDebug("delivery {DeliveryId} was reported meanwhile", deliveryId);
            }
        }
    }

    private RunnerClient CreateClient()
    {
        var created = new RunnerClient(new RunnerClientOptions
        {
            TronUrl = options.Url ?? throw new InvalidOperationException("the Tron URL is required"),
            Token = options.WorkerKey ?? throw new InvalidOperationException("the worker key is required"),
            ConcurrencyCapacity = options.ConcurrencyCapacity,
            DisplayName = options.DisplayName,
            Labels = options.Labels.Count > 0 ? options.Labels : null,
            SecretStore = store,
            Logger = loggerFactory.CreateLogger(RunnerLogCategory),
        });
        var jobLogger = loggerFactory.CreateLogger(RunnerLogCategory);
        foreach (var job in jobs)
        {
            created.Handle(job.Name, job.Handler(created, scopes, jobLogger, instruments), job.Declaration(options));
        }

        created.Faulted += ex =>
        {
            if (ex is MissingSecretException missing)
            {
                instruments.Forget(missing.DeliveryId);
            }

            logger.LogError(ex, "Tron runner fault");
        };
        created.AcceptRefused += ex => logger.LogWarning("Tron refused accepting delivery {DeliveryId} ({Reason})", ex.DeliveryId, ex.Reason);
        created.ReportRejected += ex =>
        {
            instruments.Forget(ex.DeliveryId);
            logger.LogWarning("Tron rejected the report of delivery {DeliveryId} ({Reason})", ex.DeliveryId, ex.Reason);
        };
        created.ReportRecorded += instruments.Recorded;
        created.SessionStarted += session =>
        {
            health.Connected();
            logger.LogDebug("Tron session {SessionId} started", session);
        };
        created.SessionLost += session =>
        {
            health.NotConnected(TronRunnerHealth.ReconnectingReason);
            logger.LogWarning("Tron session {SessionId} was lost; reconnecting", session);
        };
        created.JobDeclared += OnJobDeclared;
        return created;
    }

    private void OnJobDeclared(JobDeclarationResult result)
    {
        health.Record(result);
        if (result.Outcome.Status != Status.Refused || !options.FailOnRefusedDeclaration)
        {
            return;
        }

        logger.LogCritical(
            "Tron refused the declaration of job {Name} ({Reason}) and FailOnRefusedDeclaration is set; stopping the host",
            result.Name,
            result.Outcome.Reason);
        if (lifetime is null)
        {
            logger.LogError("no IHostApplicationLifetime is registered, so the host cannot be stopped");
            return;
        }

        // Off the runner's receive loop: stopping runs the host's shutdown, which stops this runner.
        _ = Task.Run(lifetime.StopApplication);
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>Runs registered jobs through their real per-run DI scope and filter pipeline without connecting to Tron.</summary>
public sealed class TronJobInvoker
{
    private readonly IServiceProvider services;
    private readonly ILogger logger;

    /// <summary>Creates an invoker for the jobs registered in <paramref name="services"/>.</summary>
    public TronJobInvoker(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        logger = services.GetService<ILoggerFactory>()?.CreateLogger<TronJobInvoker>() ?? NullLogger<TronJobInvoker>.Instance;
    }

    /// <summary>Creates an invoker for the jobs registered in <paramref name="host"/>.</summary>
    public TronJobInvoker(IHost host)
        : this(host?.Services ?? throw new ArgumentNullException(nameof(host)))
    {
    }

    /// <summary>
    /// Runs the job named by <paramref name="jobName"/>. The optional context supplies fake run fields and is not
    /// mutated; the selected job name and new per-run scope are applied to a copy. The copy shares the context's
    /// <see cref="TronJobContext.State"/>, so a test reads there what the job recorded, and passes the same state with
    /// <see cref="TronJobContext.Attempt"/> 2 to run the retry that resumes from it.
    /// </summary>
    public async Task<Outcome> InvokeAsync(
        string jobName,
        TronJobContext? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        var matches = services.GetRequiredService<TronJobRegistry>().Snapshot()
            .Where(job => string.Equals(job.Name, jobName, StringComparison.Ordinal))
            .ToList();
        var registration = matches.Count switch
        {
            1 => matches[0],
            0 => throw new KeyNotFoundException($"No Tron job named '{jobName}' is registered"),
            _ => throw new InvalidOperationException($"More than one Tron job named '{jobName}' is registered"),
        };

        context ??= new TronJobContext();
        var invocationContext = new TronJobContext
        {
            DeliveryId = context.DeliveryId,
            RunId = context.RunId,
            JobId = context.JobId,
            JobName = jobName,
            ScheduledFor = context.ScheduledFor,
            Attempt = context.Attempt,
            State = context.State,
        };
        return await registration.InvokeAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            logger,
            invocationContext,
            cancellationToken).ConfigureAwait(false);
    }
}

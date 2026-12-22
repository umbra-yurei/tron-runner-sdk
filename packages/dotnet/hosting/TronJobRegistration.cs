using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>One job (a class or a mapped delegate) registered with the runner, and how a delivery for it is run.</summary>
internal sealed class TronJobRegistration
{
    /// <summary>The <see cref="Outcome.Ok"/> message of an <see cref="IPlainTronJob"/> that finished.</summary>
    internal const string PlainJobCompletedMessage = "completed";

    internal TronJobRegistration(Type jobType, TronJobAttribute attribute)
    {
        JobType = jobType;
        Attribute = attribute;
        run = RunClassAsync;
    }

    internal TronJobRegistration(TronJobAttribute attribute, DelegateBinding binding)
    {
        Attribute = attribute;
        run = binding.RunAsync;
        Problems = binding.Problems;
    }

    private readonly Func<IServiceProvider, TronJobContext, CancellationToken, ValueTask<Outcome>> run;

    /// <summary>The job class, or <see langword="null"/> for a delegate mapped with <c>MapTronJob</c>.</summary>
    internal Type? JobType { get; }

    /// <summary>How validation messages name this job's implementation.</summary>
    internal string Implementation => JobType?.FullName ?? "delegate";

    internal TronJobAttribute Attribute { get; }

    internal string Name => Attribute.Name;

    internal Func<IServiceProviderIsService, IEnumerable<string>> Problems { get; } = _ => [];

    /// <summary>The registration for <paramref name="jobType"/>, or why it cannot be a job.</summary>
    internal static TronJobRegistration For(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);
        if (!jobType.IsClass || jobType.IsAbstract || jobType.ContainsGenericParameters)
        {
            throw new ArgumentException($"{jobType} is not a concrete class, so it cannot be a Tron job", nameof(jobType));
        }

        if (!typeof(ITronJob).IsAssignableFrom(jobType) && !typeof(IPlainTronJob).IsAssignableFrom(jobType))
        {
            throw new ArgumentException($"{jobType} implements neither {nameof(ITronJob)} nor {nameof(IPlainTronJob)}", nameof(jobType));
        }

        var attribute = jobType.GetCustomAttribute<TronJobAttribute>(inherit: false)
            ?? throw new ArgumentException($"{jobType} has no [{nameof(TronJobAttribute)}], which names the job", nameof(jobType));
        if (string.IsNullOrWhiteSpace(attribute.Name))
        {
            throw new ArgumentException($"{jobType}'s [{nameof(TronJobAttribute)}] has an empty name", nameof(jobType));
        }

        return new TronJobRegistration(jobType, attribute);
    }

    /// <summary>The configuration override for this job, if any.</summary>
    internal TronJobOverride? OverrideFrom(TronRunnerOptions options) =>
        options.Jobs.TryGetValue(Name, out var found) ? found : null;

    /// <summary>
    /// The schedule that applies, or <see langword="null"/> when the job has none (which fails validation): a
    /// configured <c>Cron</c> first, then a configured <c>Manual = true</c>, then the attribute's <c>Cron</c> or
    /// <c>Manual</c>. A configured <c>Manual = false</c> leaves only the attribute's cron.
    /// </summary>
    internal TronSchedule? EffectiveSchedule(TronRunnerOptions options)
    {
        var configured = OverrideFrom(options);
        if (NonBlank(configured?.Cron) is { } configuredCron)
        {
            return TronSchedule.Cron(configuredCron);
        }

        if (configured?.Manual is true)
        {
            return TronSchedule.Manual;
        }

        if (NonBlank(Attribute.Cron) is { } attributeCron)
        {
            return TronSchedule.Cron(attributeCron);
        }

        return Attribute.Manual && configured?.Manual is not false ? TronSchedule.Manual : null;
    }

    /// <summary>The time zone that applies: configuration first, then the attribute.</summary>
    internal string? EffectiveTimeZone(TronRunnerOptions options) => NonBlank(OverrideFrom(options)?.TimeZone) ?? NonBlank(Attribute.TimeZone);

    /// <summary>The declaration announced for this job; the options have been validated.</summary>
    internal JobDeclaration Declaration(TronRunnerOptions options) =>
        Attribute.ToDeclaration(
            EffectiveSchedule(options) ?? throw new InvalidOperationException($"job '{Name}' has no schedule"),
            EffectiveTimeZone(options));

    /// <summary>
    /// A handler that runs each delivery in its own DI scope with this job resolved inside it, inside a
    /// <see cref="TronTelemetry.RunActivityName"/> span and recorded on the run instruments. The run's state is
    /// recorded through <paramref name="client"/>.
    /// </summary>
    internal RunnerHandler Handler(RunnerClient client, IServiceScopeFactory scopes, ILogger logger, TronRunInstruments instruments) => async (delivery, cancellationToken) =>
    {
        using var telemetry = instruments.Start(delivery);
        var context = new TronJobContext
        {
            DeliveryId = delivery.DeliveryId,
            RunId = delivery.RunId,
            JobId = delivery.JobId,
            JobName = delivery.JobName,
            ScheduledFor = delivery.ScheduledFor,
            Attempt = delivery.Attempt,
            State = new TronRunState(delivery.State, (state, token) => client.CheckpointAsync(delivery.DeliveryId, state, token)),
        };
        return await InvokeAsync(scopes, logger, context, cancellationToken, telemetry).ConfigureAwait(false);
    };

    /// <summary>Runs this job through the production scope, filters and exception boundary.</summary>
    internal async Task<Outcome> InvokeAsync(
        IServiceScopeFactory scopes,
        ILogger logger,
        TronJobContext context,
        CancellationToken cancellationToken,
        TronRunTelemetry? telemetry = null)
    {
        using var logScope = logger.BeginScope(new TronRunLogScope(context.JobName, context.RunId));
        await using var scope = scopes.CreateAsyncScope();
        context.Services = scope.ServiceProvider;
        try
        {
            TronJobDelegate pipeline = (ctx, token) => run(scope.ServiceProvider, ctx, token).AsTask();
            foreach (var filter in scope.ServiceProvider.GetServices<ITronJobFilter>().Reverse())
            {
                var next = pipeline;
                pipeline = (ctx, token) => filter.InvokeAsync(ctx, next, token);
            }

            var outcome = await pipeline(context, cancellationToken).ConfigureAwait(false);
            telemetry?.Ended(outcome);
            return outcome;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            telemetry?.Ended(ex);
            logger.LogError(ex, "job {JobName} failed in run {RunId}", context.JobName, context.RunId);
            return Outcome.Err(string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message);
        }
    }

    private async ValueTask<Outcome> RunClassAsync(IServiceProvider services, TronJobContext context, CancellationToken cancellationToken)
    {
        var job = services.GetRequiredService(JobType!);
        switch (job)
        {
            case ITronJob withOutcome:
                return await withOutcome.RunAsync(context, cancellationToken).ConfigureAwait(false);
            case IPlainTronJob plain:
                await plain.RunAsync(context, cancellationToken).ConfigureAwait(false);
                return Outcome.Ok(PlainJobCompletedMessage);
            default:
                throw new InvalidOperationException($"{JobType} resolved to {job.GetType()}, which is not a Tron job");
        }
    }

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// The logging scope around one run: structured providers see <see cref="JobNameKey"/> and <see cref="RunIdKey"/>
/// as properties.
/// </summary>
internal sealed class TronRunLogScope : IReadOnlyList<KeyValuePair<string, object?>>
{
    internal const string JobNameKey = "JobName";
    internal const string RunIdKey = "RunId";

    private readonly string jobName;
    private readonly Guid runId;

    internal TronRunLogScope(string jobName, Guid runId) => (this.jobName, this.runId) = (jobName, runId);

    public int Count => 2;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new(JobNameKey, jobName),
        1 => new(RunIdKey, runId),
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => $"{JobNameKey}:{jobName} {RunIdKey}:{runId}";
}

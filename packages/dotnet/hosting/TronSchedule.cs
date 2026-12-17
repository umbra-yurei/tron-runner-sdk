namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// When a mapped job runs: on a cron schedule (<see cref="Cron"/>) or only when triggered (<see cref="Manual"/>). Pass
/// it to <see cref="TronHostExtensions.MapTronJob(Microsoft.Extensions.Hosting.IHost, string, TronSchedule, Delegate)"/>.
/// </summary>
public sealed class TronSchedule
{
    private TronSchedule(string? cronExpression) => CronExpression = cronExpression;

    /// <summary>A job with no schedule: it runs only when triggered, from Tron's UI or API.</summary>
    public static TronSchedule Manual { get; } = new(null);

    /// <summary>The cron expression, or <see langword="null"/> for <see cref="Manual"/>.</summary>
    public string? CronExpression { get; }

    /// <summary>Whether this is <see cref="Manual"/>.</summary>
    public bool IsManual => CronExpression is null;

    /// <summary>A job run on the cron expression <paramref name="expression"/>, with a seconds field (<c>0 30 5 * * *</c>).</summary>
    public static TronSchedule Cron(string expression)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        return new TronSchedule(expression);
    }

    /// <inheritdoc/>
    public override string ToString() => CronExpression ?? "manual";
}

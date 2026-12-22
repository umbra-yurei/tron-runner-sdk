using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>Settings for the check added by <see cref="TronRunnerHealthCheckExtensions.AddTronRunnerCheck"/>.</summary>
public sealed class TronRunnerHealthCheckOptions
{
    /// <summary>The check's name when none is set: <c>tron-runner</c>.</summary>
    public const string DefaultName = "tron-runner";

    /// <summary>The check's registration name (default <see cref="DefaultName"/>).</summary>
    public string Name { get; set; } = DefaultName;

    /// <summary>
    /// What the check reports while the runner is not connected to Tron or Tron refused one of its declarations
    /// (default <see cref="HealthStatus.Degraded"/>). Set <see cref="HealthStatus.Unhealthy"/> to have an orchestrator act
    /// on either; a persisting conflict is always reported as <see cref="HealthStatus.Degraded"/>.
    /// </summary>
    public HealthStatus FailureStatus { get; set; } = HealthStatus.Degraded;

    /// <summary>
    /// How long a declaration may stay in conflict before the check reports <see cref="HealthStatus.Degraded"/>
    /// (default five minutes). During a rolling deploy the old and new pods briefly declare different versions of a job;
    /// that conflict clears once the old pods are gone and stays Healthy within this window.
    /// </summary>
    public TimeSpan ConflictWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Tags for filtering the check, for example in <c>MapHealthChecks</c>.</summary>
    public List<string> Tags { get; set; } = new();
}

/// <summary>The keys of the <see cref="HealthCheckResult.Data"/> the Tron runner check reports.</summary>
public static class TronRunnerHealthCheckData
{
    /// <summary><see cref="bool"/>: whether the runner has a live session with Tron.</summary>
    public const string Connected = "connected";

    /// <summary><see cref="string"/> array: the jobs whose declaration Tron refused, each as <c>name (reason)</c>.</summary>
    public const string Refused = "refused";

    /// <summary><see cref="string"/> array: the jobs whose declaration is in conflict, including conflicts still inside the window.</summary>
    public const string Conflicting = "conflicting";

    /// <summary><see cref="string"/> array: the jobs Tron answered with a status this SDK does not know.</summary>
    public const string Unrecognized = "unrecognized";
}

/// <summary>Adds the Tron runner check to <c>services.AddHealthChecks()</c>.</summary>
public static class TronRunnerHealthCheckExtensions
{
    /// <summary>
    /// Adds a check of the runner registered with
    /// <see cref="TronRunnerServiceCollectionExtensions.AddTronRunner"/>. It is Healthy while the runner is connected and
    /// Tron applied (or found unchanged) every job declaration, and Healthy with a note when the runner is disabled. It is
    /// <see cref="TronRunnerHealthCheckOptions.FailureStatus"/> (Degraded unless set) while disconnected or when a
    /// declaration was refused, and Degraded when a declaration stays in conflict longer than
    /// <see cref="TronRunnerHealthCheckOptions.ConflictWindow"/>. The description and data name the jobs concerned.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The conflict window is negative.</exception>
    public static IHealthChecksBuilder AddTronRunnerCheck(this IHealthChecksBuilder builder, Action<TronRunnerHealthCheckOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new TronRunnerHealthCheckOptions();
        configure?.Invoke(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Name, nameof(TronRunnerHealthCheckOptions.Name));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ConflictWindow, TimeSpan.Zero, nameof(TronRunnerHealthCheckOptions.ConflictWindow));

        return builder.Add(new HealthCheckRegistration(
            options.Name,
            provider => new TronRunnerHealthCheck(
                provider.GetService<TronRunnerHealth>()
                    ?? throw new InvalidOperationException("AddTronRunnerCheck needs AddTronRunner to be called on the same service collection"),
                options.ConflictWindow),
            options.FailureStatus,
            options.Tags));
    }
}

/// <summary>Reports the hosted runner's connection and declarations; see <see cref="TronRunnerHealthCheckExtensions.AddTronRunnerCheck"/>.</summary>
internal sealed class TronRunnerHealthCheck : IHealthCheck
{
    private readonly TronRunnerHealth health;
    private readonly TimeSpan conflictWindow;

    public TronRunnerHealthCheck(TronRunnerHealth health, TimeSpan conflictWindow)
    {
        this.health = health;
        this.conflictWindow = conflictWindow;
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!health.Enabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy($"the Tron runner is disabled ({health.EnabledKey} is false)"));
        }

        var failure = context.Registration.FailureStatus;
        var snapshot = health.Read();
        var now = health.Time.GetUtcNow();
        var refused = Named(snapshot, Status.Refused, d => d.Reason is { } reason ? $"{d.Name} ({reason})" : d.Name);
        var conflicting = snapshot.Declarations.Where(d => d.Status == Status.Conflict).ToList();
        var persisting = conflicting.Where(d => now - d.Since >= conflictWindow).Select(d => d.Name).ToArray();
        var unrecognized = Named(snapshot, Status.Unknown, d => d.Name);

        var status = HealthStatus.Healthy;
        var problems = new List<string>();
        if (!snapshot.Connected)
        {
            status = Worst(status, failure);
            problems.Add($"not connected: {snapshot.NotConnectedReason}");
        }

        if (refused.Length > 0)
        {
            status = Worst(status, failure);
            problems.Add($"Tron refused the declaration of {string.Join(", ", refused)}");
        }

        if (persisting.Length > 0)
        {
            status = Worst(status, HealthStatus.Degraded);
            problems.Add($"the declaration of {string.Join(", ", persisting)} has been in conflict for longer than {conflictWindow}");
        }

        if (unrecognized.Length > 0)
        {
            status = Worst(status, HealthStatus.Degraded);
            problems.Add($"Tron answered the declaration of {string.Join(", ", unrecognized)} with a status this SDK does not know");
        }

        var settling = conflicting.Select(d => d.Name).Except(persisting, StringComparer.Ordinal).ToArray();
        if (settling.Length > 0)
        {
            problems.Add($"the declaration of {string.Join(", ", settling)} is in conflict, within the {conflictWindow} window");
        }

        var description = problems.Count == 0
            ? "connected to Tron; every job declaration is applied"
            : string.Join("; ", problems);
        var data = new Dictionary<string, object>
        {
            [TronRunnerHealthCheckData.Connected] = snapshot.Connected,
            [TronRunnerHealthCheckData.Refused] = refused,
            [TronRunnerHealthCheckData.Conflicting] = conflicting.Select(d => d.Name).ToArray(),
            [TronRunnerHealthCheckData.Unrecognized] = unrecognized,
        };
        return Task.FromResult(new HealthCheckResult(status, description, data: data));
    }

    private static string[] Named(TronRunnerHealth.Snapshot snapshot, Status status, Func<TronRunnerHealth.Declared, string> name) =>
        snapshot.Declarations.Where(d => d.Status == status).Select(name).ToArray();

    // HealthStatus orders Unhealthy < Degraded < Healthy.
    private static HealthStatus Worst(HealthStatus current, HealthStatus other) => other < current ? other : current;
}

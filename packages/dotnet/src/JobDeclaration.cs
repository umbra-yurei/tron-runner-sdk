using Microsoft.Extensions.Logging;
using Wire = Cruma.Tron.Runner.Generated;

namespace Cruma.Tron.Runner;

/// <summary>
/// A job declared beside its handler (<c>runner.Handle(key, handler, new JobDeclaration { ... })</c>). Tron creates the
/// job on the runner's announcement, keeps it matching the declaration on every reconnect, and marks it as managed by
/// code. A declaration sets exactly one schedule: a <see cref="Cron"/> expression, or <see cref="Manual"/> for a job
/// that has no schedule and runs only when triggered. Every setting left <c>null</c> takes Tron's default for a
/// declared job: UTC, overlapping runs allowed, no retries, one runner per run, a missed run skipped, Tron's delivery
/// timeout and lateness threshold, and the notification settings the job already has.
/// </summary>
public sealed class JobDeclaration
{
    /// <summary>The most job declarations one runner may announce. Tron rejects a larger announcement as a whole.</summary>
    public const int MaxPerRunner = 128;

    /// <summary>The line logged, once per runner, when Tron does not take job declarations.</summary>
    public const string NotSupportedMessage = "declarations not supported by this server";

    /// <summary>
    /// Why a manual declaration is answered as refused by a Tron that takes declarations but not manual ones: the
    /// runner announces its other declarations without it.
    /// </summary>
    public const string ManualNotSupportedMessage = "manual declarations not supported by this server";

    /// <summary>
    /// The job's name, unique among this runner's declarations. <c>null</c> names the job after its handler key.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// A cron expression with a seconds field, such as <c>0 30 5 * * *</c>. Set this or <see cref="Manual"/>, never
    /// both.
    /// </summary>
    public string? Cron { get; init; }

    /// <summary>
    /// <c>true</c> declares a manual-only job: it has no schedule and runs only when triggered (from Tron's UI or API).
    /// Set this or <see cref="Cron"/>, never both. Needs a Tron that takes manual declarations. To an older one the
    /// runner announces its other declarations without this one, logs it as refused with
    /// <see cref="ManualNotSupportedMessage"/> and raises it as a <c>Refused</c> result; the handler is still served.
    /// </summary>
    public bool Manual { get; init; }

    /// <summary>The IANA time-zone name the cron expression is read in, such as <c>Europe/Stockholm</c> (default UTC).</summary>
    public string? TimeZone { get; init; }

    /// <summary>What to do when an occurrence is due while an earlier run is still active (default: allow).</summary>
    public Overlap? Overlap { get; init; }

    /// <summary>Attempts, backoff and which failures are retried (default: no retries).</summary>
    public Retries? Retries { get; init; }

    /// <summary>What to do when no runner is available at a scheduled time (default: skip the occurrence).</summary>
    public MissedRun? MissedRun { get; init; }

    /// <summary>How many connected runners each run goes to (default: one).</summary>
    public DeliveryMode? DeliveryMode { get; init; }

    /// <summary>Seconds a runner has to accept a delivery before it counts as failed to deliver (Tron's default 30).</summary>
    public int? DeliveryTimeoutSeconds { get; init; }

    /// <summary>Seconds after the scheduled time a result counts as late (Tron's default 60).</summary>
    public int? LatenessThresholdSeconds { get; init; }

    /// <summary>Seconds a missed start may still be dispatched, within the scheduler's window (default: the scheduler's).</summary>
    public int? MissGraceSeconds { get; init; }

    /// <summary>
    /// Which run outcomes notify. Who is notified is set on the job in Tron, never by the declaration. <c>null</c>
    /// leaves the job's notification settings as they are.
    /// </summary>
    public Notifications? Notify { get; init; }

    /// <summary>The wire declaration for the handler registered under <paramref name="handlerKey"/>.</summary>
    internal Wire.JobDeclaration ToWire(string handlerKey)
    {
        switch (Cron, Manual)
        {
            case (not null, true):
                throw new ArgumentException("a job declaration sets Cron or Manual, not both", nameof(Cron));
            case (null, false):
                throw new ArgumentException("a job declaration needs a Cron expression or Manual = true", nameof(Cron));
            case ({ Length: 0 }, false):
                throw new ArgumentException("the Cron expression must not be empty", nameof(Cron));
        }

        return new Wire.JobDeclaration
        {
            Name = Name ?? handlerKey,
            HandlerKey = handlerKey,
            Cron = Cron,
            // Omitted for a cron declaration, so its wire form (and the hash Tron keeps for it) is the one sent before
            // manual declarations existed.
            Manual = Manual ? true : null,
            TimeZone = TimeZone,
            OverlapPolicy = Overlap?.ToWire(),
            RetryPolicy = Retries?.ToWire(),
            MissedRun = MissedRun?.ToWire(),
            DeliveryMode = DeliveryMode?.ToWire(),
            DeliveryTimeoutSeconds = DeliveryTimeoutSeconds,
            LatenessThresholdSeconds = LatenessThresholdSeconds,
            MissGraceSeconds = MissGraceSeconds,
            Notifications = Notify?.ToWire(),
        };
    }

    /// <summary>Logs what Tron did with one declaration: a refusal or conflict at warning, with its typed reason.</summary>
    internal static void Log(ILogger logger, Wire.JobDeclarationResult result)
    {
        var outcome = result.Outcome;
        var job = outcome.JobId?.ToString() ?? "-";
        switch (outcome.Status)
        {
            case Wire.Status.Applied:
                logger.LogInformation("declared job {Name} applied (job {JobId})", result.Name, job);
                break;
            case Wire.Status.Unchanged:
                logger.LogDebug("declared job {Name} unchanged (job {JobId})", result.Name, job);
                break;
            case Wire.Status.Refused:
                if (outcome.Reason is { } reason)
                {
                    logger.LogWarning("declared job {Name} refused: {Reason}", result.Name, reason);
                }
                else
                {
                    logger.LogWarning("declared job {Name} refused without a reason", result.Name);
                }

                break;
            case Wire.Status.Conflict:
                if (outcome.Conflict?.Pinned is { } pinned)
                {
                    logger.LogWarning(
                        "declared job {Name} conflicts with another live declaration; job {JobId} keeps following {DeclarationHash} (sdk {PinnedSdkVersion}, runner {PinnedRunnerVersion})",
                        result.Name,
                        job,
                        pinned.DeclarationHash,
                        pinned.SdkVersion ?? "-",
                        pinned.RunnerVersion ?? "-");
                }
                else
                {
                    logger.LogWarning("declared job {Name} conflicts with another live declaration; job {JobId} is unchanged", result.Name, job);
                }

                break;
            default:
                // A newer Tron's outcome this SDK does not know: reported, never a reason to drop the connection.
                logger.LogWarning("declared job {Name} answered with an outcome this SDK does not know (job {JobId})", result.Name, job);
                break;
        }
    }
}

/// <summary>What a declared job does when an occurrence is due while an earlier run is still active.</summary>
public enum Overlap
{
    /// <summary>Start the occurrence anyway; runs may overlap.</summary>
    Allow,

    /// <summary>Skip the occurrence.</summary>
    Skip,

    /// <summary>Hold one occurrence until the active run ends; further ones are skipped.</summary>
    QueueOne,
}

/// <summary>How the wait between retry attempts grows.</summary>
public enum Backoff
{
    /// <summary>Every wait is the base wait.</summary>
    Fixed,

    /// <summary>Each wait doubles the previous one, up to the maximum.</summary>
    Exponential,
}

/// <summary>A run outcome a declared job notifies on.</summary>
public enum NotifyOn
{
    /// <summary>Every finished run.</summary>
    EveryRun,

    /// <summary>A run failed.</summary>
    Failed,

    /// <summary>A run reported late.</summary>
    Late,

    /// <summary>An occurrence was missed.</summary>
    Missed,

    /// <summary>A run succeeded after a failure, miss or late run.</summary>
    Recovered,
}

/// <summary>
/// A declared job's retry policy: attempts per run, the wait between them, and which runner failures are retried.
/// <see cref="MaxAttempts"/> counts the first attempt. The first wait is <see cref="BackoffSeconds"/> and grows by
/// <see cref="Backoff"/> up to <see cref="MaxBackoffSeconds"/>. No failure is retried unless named. Tron bounds every
/// number; a value outside its bounds refuses the declaration as <c>SettingOutOfRange</c>.
/// </summary>
public sealed class Retries
{
    /// <summary>Total attempts per run, the first one included.</summary>
    public required int MaxAttempts { get; init; }

    /// <summary>How the wait between attempts grows.</summary>
    public required Backoff Backoff { get; init; }

    /// <summary>Seconds to wait after the first failed attempt.</summary>
    public required int BackoffSeconds { get; init; }

    /// <summary>The longest wait between two attempts.</summary>
    public required int MaxBackoffSeconds { get; init; }

    /// <summary>Retry when the handler reports <see cref="Outcome.Err"/>.</summary>
    public bool OnErr { get; init; }

    /// <summary>Retry when a delivery is not accepted in time.</summary>
    public bool OnAcceptTimeout { get; init; }

    /// <summary>Retry when the runner disconnects mid-run.</summary>
    public bool OnDisconnect { get; init; }

    internal Wire.RetryPolicy ToWire() => new()
    {
        MaxAttempts = MaxAttempts,
        Backoff = Backoff.ToWire(),
        BackoffSeconds = BackoffSeconds,
        MaxBackoffSeconds = MaxBackoffSeconds,
        OnErr = OnErr,
        OnAcceptTimeout = OnAcceptTimeout,
        OnDisconnect = OnDisconnect,
        // Webhook-only failures: Tron refuses a runner job's policy that names any of them.
        OnInterrupted = false,
        OnNetworkError = false,
        OnRetryableStatus = false,
        OnTimeout = false,
        RecordResponseExcerpt = false,
        ResponseExcerptMaxBytes = UnusedResponseExcerptMaxBytes,
    };

    // Response excerpts are a webhook-job setting runner jobs never use; Tron still validates the value, so the SDK
    // sends Tron's own default.
    private const long UnusedResponseExcerptMaxBytes = 512;
}

/// <summary>What a declared job does when no runner is available at a scheduled time.</summary>
public sealed class MissedRun
{
    private MissedRun(Wire.Policy policy, int? limit) => (Policy, Limit) = (policy, limit);

    /// <summary>The occurrence is skipped.</summary>
    public static MissedRun Skip { get; } = new(Wire.Policy.Skip, null);

    /// <summary>The policy.</summary>
    internal Wire.Policy Policy { get; }

    /// <summary>How many held occurrences are kept, for <see cref="DeferUntilRunner"/>.</summary>
    public int? Limit { get; }

    /// <summary>The occurrence is held until a runner comes online, keeping at most <paramref name="limit"/> of them.</summary>
    public static MissedRun DeferUntilRunner(int limit) => new(Wire.Policy.DeferredUntilRunner, limit);

    internal Wire.MissedRunClass ToWire() => new() { Policy = Policy, Limit = Limit };
}

/// <summary>How many connected runners each run of a declared job goes to.</summary>
public sealed class DeliveryMode
{
    private DeliveryMode(Wire.Mode mode, int? count, int? minimumSuccessCount) =>
        (Mode, Count, MinimumSuccessCount) = (mode, count, minimumSuccessCount);

    /// <summary>Each run goes to one connected runner.</summary>
    public static DeliveryMode OneRunner { get; } = new(Wire.Mode.OneRunner, null, null);

    internal Wire.Mode Mode { get; }

    /// <summary>The runner count, for <see cref="AtMost"/> and <see cref="AtLeast"/>.</summary>
    public int? Count { get; }

    /// <summary>The <c>Ok</c> reports a run needs to succeed, for <see cref="EveryConnected"/> (<c>null</c>: all).</summary>
    public int? MinimumSuccessCount { get; }

    /// <summary>Each run goes to every connected runner; it succeeds once <paramref name="minimumSuccessCount"/> report <c>Ok</c> (<c>null</c>: all).</summary>
    public static DeliveryMode EveryConnected(int? minimumSuccessCount = null) => new(Wire.Mode.EveryConnected, null, minimumSuccessCount);

    /// <summary>Each run goes to at most <paramref name="count"/> runners.</summary>
    public static DeliveryMode AtMost(int count) => new(Wire.Mode.AdvancedAtMost, count, null);

    /// <summary>Each run goes to at least <paramref name="count"/> runners.</summary>
    public static DeliveryMode AtLeast(int count) => new(Wire.Mode.AdvancedAtLeast, count, null);

    internal Wire.DeliveryModeClass ToWire() => new() { Mode = Mode, Count = Count, MinimumSuccessCount = MinimumSuccessCount };
}

/// <summary>
/// Which run outcomes notify and, while a failure, miss or late condition persists, how often (seconds) to repeat the
/// notification (<c>null</c>: notify once). Who is notified is set on the job in Tron.
/// </summary>
public sealed class Notifications
{
    /// <summary>The outcomes to notify on; at least one.</summary>
    public required IReadOnlyList<NotifyOn> Events { get; init; }

    /// <summary>Seconds between repeated notifications while the condition persists; <c>null</c> notifies once.</summary>
    public int? ReminderIntervalSeconds { get; init; }

    internal Wire.JobDeclarationNotifications ToWire() => new()
    {
        Events = Events.Select(e => e.ToWire()).ToList(),
        ReminderIntervalSeconds = ReminderIntervalSeconds,
    };
}

/// <summary>Maps the SDK's declaration enums onto the generated protocol's, one exhaustive switch each.</summary>
internal static class DeclarationEnums
{
    internal static Wire.OverlapPolicyEnum ToWire(this Overlap overlap) => overlap switch
    {
        Overlap.Allow => Wire.OverlapPolicyEnum.Allow,
        Overlap.Skip => Wire.OverlapPolicyEnum.Skip,
        Overlap.QueueOne => Wire.OverlapPolicyEnum.QueueOne,
        _ => throw new ArgumentOutOfRangeException(nameof(overlap), overlap, "not an Overlap"),
    };

    internal static Wire.RetryBackoffEnum ToWire(this Backoff backoff) => backoff switch
    {
        Backoff.Fixed => Wire.RetryBackoffEnum.Fixed,
        Backoff.Exponential => Wire.RetryBackoffEnum.Exponential,
        _ => throw new ArgumentOutOfRangeException(nameof(backoff), backoff, "not a Backoff"),
    };

    internal static Wire.NotificationEventElement ToWire(this NotifyOn notification) => notification switch
    {
        NotifyOn.EveryRun => Wire.NotificationEventElement.EveryRun,
        NotifyOn.Failed => Wire.NotificationEventElement.Failed,
        NotifyOn.Late => Wire.NotificationEventElement.Late,
        NotifyOn.Missed => Wire.NotificationEventElement.Missed,
        NotifyOn.Recovered => Wire.NotificationEventElement.Recovered,
        _ => throw new ArgumentOutOfRangeException(nameof(notification), notification, "not a NotifyOn"),
    };
}

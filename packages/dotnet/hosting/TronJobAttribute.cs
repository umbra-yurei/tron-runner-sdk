namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// Declares a job class (<see cref="ITronJob"/> or <see cref="IPlainTronJob"/>) as a Tron job. The name is the job's
/// identity in Tron: renaming the class is harmless, renaming the job creates a new one. The handler key the runner
/// announces is the name. A job sets exactly one schedule: <see cref="Cron"/>, or <see cref="Manual"/> for a job that
/// runs only when triggered. Every setting left unset takes Tron's default for a declared job (see
/// <see cref="JobDeclaration"/>); <c>Tron:Jobs:&lt;name&gt;</c> configuration overrides <see cref="Cron"/>,
/// <see cref="Manual"/> and <see cref="TimeZone"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class TronJobAttribute : Attribute
{
    private Overlap? overlap;
    private int? retries;
    private int? missedRunLimit;
    private TronDelivery? delivery;
    private int? deliveryTimeoutSeconds;
    private int? latenessThresholdSeconds;
    private int? missGraceSeconds;
    private int? reminderIntervalSeconds;

    /// <summary>Declares the job <paramref name="name"/>.</summary>
    /// <param name="name">The job's name, unique among this runner's jobs; also its handler key.</param>
    public TronJobAttribute(string name) => Name = name;

    /// <summary>The job's name and handler key.</summary>
    public string Name { get; }

    /// <summary>
    /// A cron expression with a seconds field, such as <c>0 30 5 * * *</c>. A job needs this or <see cref="Manual"/>,
    /// here or in configuration.
    /// </summary>
    public string? Cron { get; set; }

    /// <summary>
    /// <c>true</c> declares a manual-only job: it has no schedule and runs only when triggered, from Tron's UI or API.
    /// It is never implied: a job with neither this nor a <see cref="Cron"/> fails startup validation.
    /// <c>Tron:Jobs:&lt;name&gt;:Cron</c> turns a manual job into a scheduled one for a deployment.
    /// </summary>
    public bool Manual { get; set; }

    /// <summary>The IANA time-zone name the cron expression is read in, such as <c>Europe/Stockholm</c> (default UTC).</summary>
    public string? TimeZone { get; set; }

    /// <summary>What to do when an occurrence is due while an earlier run is still active (default: allow).</summary>
    public Overlap Overlap { get => overlap ?? Overlap.Allow; set => overlap = value; }

    /// <summary>
    /// How many times a failed run is tried again (default 0: no retries). A positive value retries a run that reported
    /// <see cref="Outcome.Err"/>, was not accepted in time, or lost its runner, waiting <see cref="RetryBackoffSeconds"/>
    /// first and growing by <see cref="RetryBackoff"/> up to <see cref="RetryMaxBackoffSeconds"/>. Tron allows at most
    /// 9 retries (10 attempts).
    /// </summary>
    public int Retries { get => retries ?? 0; set => retries = value; }

    /// <summary>How the wait between retries grows (default exponential). Used only when <see cref="Retries"/> is positive.</summary>
    public Backoff RetryBackoff { get; set; } = Backoff.Exponential;

    /// <summary>Seconds to wait before the first retry (default 30). Used only when <see cref="Retries"/> is positive.</summary>
    public int RetryBackoffSeconds { get; set; } = 30;

    /// <summary>The longest wait between two attempts, in seconds (default 600). Used only when <see cref="Retries"/> is positive.</summary>
    public int RetryMaxBackoffSeconds { get; set; } = 600;

    /// <summary>
    /// When set, an occurrence due while no runner is connected is held until one connects, keeping at most this many
    /// (<see cref="MissedRun.DeferUntilRunner"/>). Unset, the occurrence is skipped.
    /// </summary>
    public int MissedRunLimit { get => missedRunLimit ?? 0; set => missedRunLimit = value; }

    /// <summary>How many connected runners each run goes to (default: one). <see cref="TronDelivery.AtMost"/> and <see cref="TronDelivery.AtLeast"/> need <see cref="DeliveryCount"/>.</summary>
    public TronDelivery Delivery { get => delivery ?? TronDelivery.OneRunner; set => delivery = value; }

    /// <summary>The runner count for <see cref="TronDelivery.AtMost"/> and <see cref="TronDelivery.AtLeast"/>, or the <c>Ok</c> reports a run needs for <see cref="TronDelivery.EveryConnected"/> (0: all of them).</summary>
    public int DeliveryCount { get; set; }

    /// <summary>Seconds a runner has to accept a delivery before it counts as failed to deliver (Tron's default 30).</summary>
    public int DeliveryTimeoutSeconds { get => deliveryTimeoutSeconds ?? 0; set => deliveryTimeoutSeconds = value; }

    /// <summary>Seconds after the scheduled time a result counts as late (Tron's default 60).</summary>
    public int LatenessThresholdSeconds { get => latenessThresholdSeconds ?? 0; set => latenessThresholdSeconds = value; }

    /// <summary>Seconds a missed start may still be dispatched (default: the scheduler's).</summary>
    public int MissGraceSeconds { get => missGraceSeconds ?? 0; set => missGraceSeconds = value; }

    /// <summary>Which run outcomes notify. Unset leaves the job's notification settings as they are in Tron.</summary>
    public NotifyOn[]? Notify { get; set; }

    /// <summary>Seconds between repeated notifications while a condition persists; unset notifies once. Used only with <see cref="Notify"/>.</summary>
    public int ReminderIntervalSeconds { get => reminderIntervalSeconds ?? 0; set => reminderIntervalSeconds = value; }

    /// <summary>The declaration this attribute describes, with <paramref name="schedule"/> and <paramref name="timeZone"/> already resolved against configuration.</summary>
    internal JobDeclaration ToDeclaration(TronSchedule schedule, string? timeZone) => new()
    {
        Name = Name,
        Cron = schedule.CronExpression,
        Manual = schedule.IsManual,
        TimeZone = timeZone,
        Overlap = overlap,
        Retries = retries is { } count && count > 0
            ? new Retries
            {
                MaxAttempts = count + 1,
                Backoff = RetryBackoff,
                BackoffSeconds = RetryBackoffSeconds,
                MaxBackoffSeconds = RetryMaxBackoffSeconds,
                OnErr = true,
                OnAcceptTimeout = true,
                OnDisconnect = true,
            }
            : null,
        MissedRun = missedRunLimit is { } limit ? MissedRun.DeferUntilRunner(limit) : null,
        DeliveryMode = delivery switch
        {
            null => null,
            TronDelivery.OneRunner => DeliveryMode.OneRunner,
            TronDelivery.EveryConnected => DeliveryMode.EveryConnected(DeliveryCount > 0 ? DeliveryCount : null),
            TronDelivery.AtMost => DeliveryMode.AtMost(DeliveryCount),
            TronDelivery.AtLeast => DeliveryMode.AtLeast(DeliveryCount),
            _ => throw new ArgumentOutOfRangeException(nameof(Delivery), delivery, "not a TronDelivery"),
        },
        DeliveryTimeoutSeconds = deliveryTimeoutSeconds,
        LatenessThresholdSeconds = latenessThresholdSeconds,
        MissGraceSeconds = missGraceSeconds,
        Notify = Notify is { } events
            ? new Notifications { Events = events.ToArray(), ReminderIntervalSeconds = reminderIntervalSeconds }
            : null,
    };

    /// <summary>The attribute's own mistakes, found without contacting Tron.</summary>
    internal IEnumerable<string> Problems()
    {
        if (Manual && !string.IsNullOrWhiteSpace(Cron))
        {
            yield return $"job '{Name}': [TronJob] sets both Cron and Manual; set one";
        }

        if (retries is < 0)
        {
            yield return $"job '{Name}': Retries must not be negative";
        }

        if (delivery is TronDelivery.AtMost or TronDelivery.AtLeast && DeliveryCount < 1)
        {
            yield return $"job '{Name}': Delivery {delivery} needs a positive DeliveryCount";
        }

        if (missedRunLimit is < 1)
        {
            yield return $"job '{Name}': MissedRunLimit must be positive";
        }

        if (Notify is { Length: 0 })
        {
            yield return $"job '{Name}': Notify needs at least one event";
        }
    }
}

/// <summary>How many connected runners each run of a <see cref="TronJobAttribute"/> job goes to.</summary>
public enum TronDelivery
{
    /// <summary>One connected runner (<see cref="DeliveryMode.OneRunner"/>).</summary>
    OneRunner,

    /// <summary>Every connected runner (<see cref="DeliveryMode.EveryConnected"/>).</summary>
    EveryConnected,

    /// <summary>At most <see cref="TronJobAttribute.DeliveryCount"/> runners (<see cref="DeliveryMode.AtMost"/>).</summary>
    AtMost,

    /// <summary>At least <see cref="TronJobAttribute.DeliveryCount"/> runners (<see cref="DeliveryMode.AtLeast"/>).</summary>
    AtLeast,
}

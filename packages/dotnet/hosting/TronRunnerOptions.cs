namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// The runner's settings, bound from the configuration section passed to
/// <see cref="TronRunnerServiceCollectionExtensions.AddTronRunner"/> (usually <c>Tron</c>). They are validated when the
/// host starts, before any connection: a bad value stops startup with an
/// <see cref="Microsoft.Extensions.Options.OptionsValidationException"/>.
/// </summary>
public sealed class TronRunnerOptions
{
    /// <summary>Tron's base URL (<c>https://tron.example.com</c>). Required while <see cref="Enabled"/>.</summary>
    public Uri? Url { get; set; }

    /// <summary>A worker API key token, shown once when the key is created on the Runners page. Required while <see cref="Enabled"/>.</summary>
    public string? WorkerKey { get; set; }

    /// <summary>
    /// Whether this process runs a runner at all (default <c>true</c>). <c>false</c> registers nothing that connects, so
    /// the same build can run as a web app only. It is read once, when <c>AddTronRunner</c> is called.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Runner labels (<c>env=prod</c>) announced on every connection. Empty announces none.</summary>
    public List<string> Labels { get; set; } = new();

    /// <summary>How many runs this process takes at once (default 1, so jobs stay light next to request traffic).</summary>
    public int ConcurrencyCapacity { get; set; } = 1;

    /// <summary>
    /// The directory the default <see cref="FileSecretStore"/> keeps delivery secrets in. Required unless another store
    /// is registered with <see cref="TronRunnerServiceCollectionExtensions.AddTronSecretStore{TStore}"/>.
    /// </summary>
    public string? SecretDirectory { get; set; }

    /// <summary>Optional name shown to the owner next to this runner.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Whether a declaration Tron refuses stops the host (default <c>false</c>). Off, a refused declaration is logged,
    /// reported by the health check and changes no job, while the runner keeps serving its other jobs. On, the runner
    /// logs it as critical and calls <see cref="Microsoft.Extensions.Hosting.IHostApplicationLifetime.StopApplication"/>,
    /// so a deploy whose job configuration Tron will not take does not keep running.
    /// </summary>
    public bool FailOnRefusedDeclaration { get; set; }

    /// <summary>
    /// Per-job overrides keyed by the job's name (<c>Tron:Jobs:send-report:Cron</c>, <c>Tron:Jobs:send-report:Manual</c>). A value set here wins over the
    /// <see cref="TronJobAttribute"/>. A key that names no registered job fails validation.
    /// </summary>
    public Dictionary<string, TronJobOverride> Jobs { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Configuration that overrides one job's <see cref="TronJobAttribute"/>; a value left unset keeps the attribute's.</summary>
public sealed class TronJobOverride
{
    /// <summary>
    /// A cron expression with a seconds field that replaces the attribute's schedule; it also turns a manual job into a
    /// scheduled one.
    /// </summary>
    public string? Cron { get; set; }

    /// <summary>
    /// <c>true</c> makes the job manual-only for this deployment, replacing the attribute's cron; <c>false</c> makes a
    /// manual job need a cron, from the attribute or <see cref="Cron"/>. Unset keeps the attribute's choice. It cannot be
    /// <c>true</c> together with <see cref="Cron"/>.
    /// </summary>
    public bool? Manual { get; set; }

    /// <summary>An IANA time-zone name that replaces the attribute's.</summary>
    public string? TimeZone { get; set; }
}

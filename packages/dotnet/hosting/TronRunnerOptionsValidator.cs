using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// Checks the runner's options and its registered jobs at startup, before any connection. Tron still validates the
/// declarations it receives; this catches what can be known locally, including every effective cron expression,
/// checked against Tron's cron grammar (<see cref="TronCronGrammar"/>).
/// </summary>
internal sealed class TronRunnerOptionsValidator : IValidateOptions<TronRunnerOptions>
{
    private static readonly string[] Schemes = [Uri.UriSchemeHttp, Uri.UriSchemeHttps, Uri.UriSchemeWs, Uri.UriSchemeWss];

    private readonly TronJobRegistry jobs;
    private readonly bool customSecretStore;
    private readonly TronRunnerConfigurationPath path;
    private readonly IServiceProviderIsService services;

    public TronRunnerOptionsValidator(
        TronJobRegistry jobs,
        IEnumerable<TronCustomSecretStore> customSecretStore,
        TronRunnerConfigurationPath path,
        IServiceProviderIsService services)
    {
        this.jobs = jobs;
        this.customSecretStore = customSecretStore.Any();
        this.path = path;
        this.services = services;
    }

    public ValidateOptionsResult Validate(string? name, TronRunnerOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();
        if (options.Url is null)
        {
            failures.Add($"{path.Key(nameof(options.Url))} is required");
        }
        else if (!options.Url.IsAbsoluteUri || !Schemes.Contains(options.Url.Scheme, StringComparer.Ordinal))
        {
            failures.Add($"{path.Key(nameof(options.Url))} must be an absolute http, https, ws or wss URL");
        }

        if (string.IsNullOrWhiteSpace(options.WorkerKey))
        {
            failures.Add($"{path.Key(nameof(options.WorkerKey))} is required");
        }

        if (options.ConcurrencyCapacity < 1)
        {
            failures.Add($"{path.Key(nameof(options.ConcurrencyCapacity))} must be at least 1");
        }

        if (!customSecretStore && string.IsNullOrWhiteSpace(options.SecretDirectory))
        {
            failures.Add($"{path.Key(nameof(options.SecretDirectory))} is required unless AddTronSecretStore registers another store");
        }

        failures.AddRange(JobFailures(jobs.Snapshot(), options, path, services));
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// What is wrong with <paramref name="jobs"/> under <paramref name="options"/>. The runner service runs this again
    /// on the frozen job list when it starts, so a delegate mapped after the options were first resolved is checked too.
    /// </summary>
    internal static IReadOnlyList<string> JobFailures(
        IReadOnlyList<TronJobRegistration> jobs,
        TronRunnerOptions options,
        TronRunnerConfigurationPath path,
        IServiceProviderIsService services)
    {
        var failures = new List<string>();
        if (jobs.Count > JobDeclaration.MaxPerRunner)
        {
            failures.Add($"{jobs.Count} jobs are registered; Tron takes at most {JobDeclaration.MaxPerRunner} per runner");
        }

        foreach (var duplicate in jobs.GroupBy(job => job.Name, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            var types = string.Join(", ", duplicate.Select(job => job.Implementation));
            var kind = duplicate.All(job => job.JobType is not null) ? "class" : "job";
            failures.Add($"job name '{duplicate.Key}' is used by more than one {kind} ({types})");
        }

        foreach (var job in jobs)
        {
            failures.AddRange(job.Problems(services));
            failures.AddRange(job.Attribute.Problems());
            var configured = job.OverrideFrom(options);
            if (configured?.Manual is true && !string.IsNullOrWhiteSpace(configured.Cron))
            {
                failures.Add(
                    $"job '{job.Name}': {JobKey(path, job.Name, nameof(TronJobOverride.Cron))} and {JobKey(path, job.Name, nameof(TronJobOverride.Manual))}=true are both set; set one");
            }
            else if (job.EffectiveSchedule(options) is not { } schedule)
            {
                failures.Add(
                    $"job '{job.Name}' has no schedule: set Cron or Manual = true on its [TronJob], or {JobKey(path, job.Name, nameof(TronJobOverride.Cron))} or {JobKey(path, job.Name, nameof(TronJobOverride.Manual))}=true");
            }
            else if (schedule.CronExpression is { } cron && !TronCronGrammar.IsValid(cron))
            {
                var source = cron == configured?.Cron ? JobKey(path, job.Name, nameof(TronJobOverride.Cron)) : "[TronJob] Cron";
                failures.Add($"job '{job.Name}': {source} '{cron}' is not a cron expression Tron accepts (six fields, seconds first, and an optional year)");
            }

            if (job.Attribute.TimeZone is { } attributeZone && !IsIanaZone(attributeZone))
            {
                failures.Add($"job '{job.Name}': [TronJob] TimeZone '{attributeZone}' is not a known IANA time zone");
            }

            if (job.OverrideFrom(options)?.TimeZone is { } overrideZone && !IsIanaZone(overrideZone))
            {
                failures.Add($"job '{job.Name}': {JobKey(path, job.Name, nameof(TronJobOverride.TimeZone))} '{overrideZone}' is not a known IANA time zone");
            }
        }

        var names = jobs.Select(job => job.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var unknown in options.Jobs.Keys.Where(key => !names.Contains(key)).Order(StringComparer.Ordinal))
        {
            failures.Add($"{path.Key(nameof(options.Jobs))}:{unknown} names no registered job");
        }

        return failures;
    }

    private static string JobKey(TronRunnerConfigurationPath path, string job, string setting) =>
        $"{path.Key(nameof(TronRunnerOptions.Jobs))}:{job}:{setting}";

    /// <summary>An IANA name of a zone this machine knows; Windows zone ids are refused, because Tron reads IANA names.</summary>
    internal static bool IsIanaZone(string id) =>
        !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId;
}

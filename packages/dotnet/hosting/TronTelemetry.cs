using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Reflection;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// The names under which the hosted runner emits traces and metrics. Instrumentation is inert unless a listener
/// subscribes; with OpenTelemetry, <c>.WithTracing(t =&gt; t.AddSource(TronTelemetry.ActivitySourceName))</c> and
/// <c>.WithMetrics(m =&gt; m.AddMeter(TronTelemetry.MeterName))</c>.
/// </summary>
public static class TronTelemetry
{
    /// <summary>The <see cref="ActivitySource"/> that starts one <see cref="RunActivityName"/> span per run.</summary>
    public const string ActivitySourceName = "Cruma.Tron.Runner.Hosting";

    /// <summary>The <see cref="Meter"/> that owns <see cref="RunDurationInstrument"/>, <see cref="RunOutcomesInstrument"/> and <see cref="LateReportsInstrument"/>.</summary>
    public const string MeterName = "Cruma.Tron.Runner.Hosting";

    /// <summary>
    /// The span around one run of a job: from resolving the job in its DI scope to its outcome. It carries
    /// <see cref="JobNameTag"/>, <see cref="RunIdTag"/>, <see cref="DeliveryIdTag"/>, <see cref="ScheduledForTag"/> and
    /// <see cref="OutcomeTag"/>; its status is Ok for <see cref="Outcome.Ok"/> and Error for <see cref="Outcome.Err"/>,
    /// an exception thrown by the job (also recorded as an <see cref="ExceptionEventName"/> event) or a cancelled run.
    /// </summary>
    public const string RunActivityName = "tron.run";

    /// <summary>Histogram of run durations in seconds, tagged with <see cref="JobNameTag"/> and <see cref="OutcomeTag"/>.</summary>
    public const string RunDurationInstrument = "tron.runner.run.duration";

    /// <summary>Counter of finished runs, tagged with <see cref="JobNameTag"/> and <see cref="OutcomeTag"/>.</summary>
    public const string RunOutcomesInstrument = "tron.runner.run.outcomes";

    /// <summary>
    /// Counter of reports Tron recorded as late (<see cref="ReportReceipt.Late"/>: after the job's lateness threshold),
    /// tagged with <see cref="JobNameTag"/>.
    /// </summary>
    public const string LateReportsInstrument = "tron.runner.report.late";

    /// <summary>The job's name, as declared and as Tron delivers it.</summary>
    public const string JobNameTag = "tron.job.name";

    /// <summary>The run's id (span only).</summary>
    public const string RunIdTag = "tron.run.id";

    /// <summary>The delivery's id (span only).</summary>
    public const string DeliveryIdTag = "tron.delivery.id";

    /// <summary>When the run was due, as an ISO 8601 round-trip string (span only).</summary>
    public const string ScheduledForTag = "tron.run.scheduled_for";

    /// <summary>How the run ended: <see cref="OutcomeOk"/>, <see cref="OutcomeErr"/> or <see cref="OutcomeCancelled"/>.</summary>
    public const string OutcomeTag = "tron.run.outcome";

    /// <summary>The job returned <see cref="Outcome.Ok"/>.</summary>
    public const string OutcomeOk = "ok";

    /// <summary>The job returned <see cref="Outcome.Err"/> or threw; Err is reported.</summary>
    public const string OutcomeErr = "err";

    /// <summary>The run was cancelled by a shutdown that did not wait for it; nothing is reported until the next start.</summary>
    public const string OutcomeCancelled = "cancelled";

    /// <summary>The span event recording an exception thrown by the job, with OpenTelemetry's <c>exception.*</c> attributes.</summary>
    public const string ExceptionEventName = "exception";

    internal const string ExceptionTypeTag = "exception.type";
    internal const string ExceptionMessageTag = "exception.message";
    internal const string ExceptionStacktraceTag = "exception.stacktrace";

    internal static readonly string? Version = typeof(TronTelemetry).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName, Version);
}

/// <summary>The meter and instruments of one runner, and the job of every delivery whose report is still awaited.</summary>
internal sealed class TronRunInstruments : IDisposable
{
    private readonly Meter meter;
    private readonly Histogram<double> duration;
    private readonly Counter<long> outcomes;
    private readonly Counter<long> lateReports;
    private readonly ConcurrentDictionary<Guid, string> awaitingReport = new();

    /// <param name="meterFactory">The host's meter factory when it has one, so the meter is scoped to the host.</param>
    internal TronRunInstruments(IMeterFactory? meterFactory)
    {
        meter = meterFactory?.Create(TronTelemetry.MeterName, TronTelemetry.Version) ?? new Meter(TronTelemetry.MeterName, TronTelemetry.Version);
        duration = meter.CreateHistogram<double>(TronTelemetry.RunDurationInstrument, unit: "s", description: "How long Tron job runs took");
        outcomes = meter.CreateCounter<long>(TronTelemetry.RunOutcomesInstrument, unit: "{run}", description: "Tron job runs by outcome");
        lateReports = meter.CreateCounter<long>(TronTelemetry.LateReportsInstrument, unit: "{report}", description: "Reports Tron recorded after the job's lateness threshold");
    }

    /// <summary>Starts the span and clock of one run; dispose the result when the run has ended.</summary>
    internal TronRunTelemetry Start(Delivery delivery)
    {
        awaitingReport[delivery.DeliveryId] = delivery.JobName;
        var activity = TronTelemetry.ActivitySource.StartActivity(TronTelemetry.RunActivityName, ActivityKind.Consumer);
        if (activity is not null)
        {
            activity.DisplayName = $"{TronTelemetry.RunActivityName} {delivery.JobName}";
            activity.SetTag(TronTelemetry.JobNameTag, delivery.JobName);
            activity.SetTag(TronTelemetry.RunIdTag, delivery.RunId.ToString());
            activity.SetTag(TronTelemetry.DeliveryIdTag, delivery.DeliveryId.ToString());
            activity.SetTag(TronTelemetry.ScheduledForTag, delivery.ScheduledFor.ToString("O", CultureInfo.InvariantCulture));
        }

        return new TronRunTelemetry(this, delivery, activity);
    }

    /// <summary>Tron recorded a report; counts it when it was late.</summary>
    internal void Recorded(ReportReceipt receipt)
    {
        if (awaitingReport.TryRemove(receipt.DeliveryId, out var jobName) && receipt.Late)
        {
            lateReports.Add(1, new KeyValuePair<string, object?>(TronTelemetry.JobNameTag, jobName));
        }
    }

    /// <summary>No receipt will come for <paramref name="deliveryId"/> (rejected, or never reported).</summary>
    internal void Forget(Guid deliveryId) => awaitingReport.TryRemove(deliveryId, out _);

    internal void Finished(string jobName, string outcome, double seconds)
    {
        var job = new KeyValuePair<string, object?>(TronTelemetry.JobNameTag, jobName);
        var ended = new KeyValuePair<string, object?>(TronTelemetry.OutcomeTag, outcome);
        duration.Record(seconds, job, ended);
        outcomes.Add(1, job, ended);
    }

    public void Dispose() => meter.Dispose();
}

/// <summary>The span and clock of one run. Exactly one of the <c>Ended</c> methods is called before disposal.</summary>
internal sealed class TronRunTelemetry : IDisposable
{
    private readonly TronRunInstruments instruments;
    private readonly Delivery delivery;
    private readonly Activity? activity;
    private readonly long started = Stopwatch.GetTimestamp();
    private string outcome = TronTelemetry.OutcomeCancelled;

    internal TronRunTelemetry(TronRunInstruments instruments, Delivery delivery, Activity? activity) =>
        (this.instruments, this.delivery, this.activity) = (instruments, delivery, activity);

    /// <summary>The job returned <paramref name="result"/>.</summary>
    internal void Ended(Outcome result)
    {
        outcome = result.IsOk ? TronTelemetry.OutcomeOk : TronTelemetry.OutcomeErr;
        activity?.SetStatus(result.IsOk ? ActivityStatusCode.Ok : ActivityStatusCode.Error, result.IsOk ? null : result.Message);
    }

    /// <summary>The job threw <paramref name="exception"/>; Err is reported.</summary>
    internal void Ended(Exception exception)
    {
        outcome = TronTelemetry.OutcomeErr;
        if (activity is not null)
        {
            activity.SetStatus(ActivityStatusCode.Error, exception.Message);
            activity.AddEvent(new ActivityEvent(TronTelemetry.ExceptionEventName, tags: new ActivityTagsCollection
            {
                [TronTelemetry.ExceptionTypeTag] = exception.GetType().FullName,
                [TronTelemetry.ExceptionMessageTag] = exception.Message,
                [TronTelemetry.ExceptionStacktraceTag] = exception.ToString(),
            }));
        }
    }

    public void Dispose()
    {
        if (outcome == TronTelemetry.OutcomeCancelled)
        {
            // Cancelled: the base SDK reports nothing, so no receipt will come for this delivery.
            instruments.Forget(delivery.DeliveryId);
            activity?.SetStatus(ActivityStatusCode.Error, TronTelemetry.OutcomeCancelled);
        }

        activity?.SetTag(TronTelemetry.OutcomeTag, outcome);
        activity?.Dispose();
        instruments.Finished(delivery.JobName, outcome, Stopwatch.GetElapsedTime(started).TotalSeconds);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

/// <summary>One measurement the runner's meter recorded.</summary>
internal sealed record Measured(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

/// <summary>
/// Subscribes to the hosting <see cref="TronTelemetry.ActivitySourceName"/> and to the <see cref="TronTelemetry.MeterName"/>
/// meter of one host (its <see cref="IMeterFactory"/> scopes the meter, so parallel tests never see each other's measurements).
/// </summary>
internal sealed class TelemetryCapture : IDisposable
{
    private readonly ActivityListener activities;
    private readonly MeterListener meters = new();
    private readonly ConcurrentQueue<Activity> stopped = new();
    private readonly ConcurrentQueue<Measured> measured = new();

    public TelemetryCapture(IMeterFactory scope)
    {
        activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TronTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(activities);

        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == TronTelemetry.MeterName && ReferenceEquals(instrument.Meter.Scope, scope))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        meters.Start();
    }

    /// <summary>The finished run span of <paramref name="deliveryId"/>.</summary>
    public Activity Run(Guid deliveryId) => stopped.Single(activity =>
        Equals(activity.GetTagItem(TronTelemetry.DeliveryIdTag), deliveryId.ToString()));

    public IReadOnlyList<Measured> Of(string instrument) => measured.Where(m => m.Instrument == instrument).ToList();

    /// <summary>Waits until <paramref name="instrument"/> has recorded <paramref name="count"/> measurements.</summary>
    public async Task<IReadOnlyList<Measured>> WaitForAsync(string instrument, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Of(instrument).Count < count && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        return Of(instrument);
    }

    public void Dispose()
    {
        activities.Dispose();
        meters.Dispose();
    }

    private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        where T : struct
    {
        var copied = new Dictionary<string, object?>();
        foreach (var tag in tags)
        {
            copied[tag.Key] = tag.Value;
        }

        measured.Enqueue(new Measured(instrument.Name, Convert.ToDouble(value), copied));
    }
}

public sealed class TelemetryTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-" + Guid.NewGuid().ToString("N"));
    private MockTron tron = null!;

    public Task InitializeAsync()
    {
        tron = new MockTron();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await tron.DisposeAsync();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheSourceAndMeterShareTheHostingPackagesName()
    {
        Assert.Equal("Cruma.Tron.Runner.Hosting", TronTelemetry.ActivitySourceName);
        Assert.Equal("Cruma.Tron.Runner.Hosting", TronTelemetry.MeterName);
        Assert.Equal(TronTelemetry.ActivitySourceName, typeof(TronTelemetry).Assembly.GetName().Name);
    }

    [Fact]
    public async Task AnOkRunIsAnOkSpanWithItsIdsAndIsCountedAndTimed()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<PlainOkJob>());
        using var capture = new TelemetryCapture(host.Services.GetRequiredService<IMeterFactory>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var deliveryId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var scheduledFor = new DateTimeOffset(2026, 12, 13, 5, 0, 0, TimeSpan.Zero);
        await session.SendWorkAsync(deliveryId, "plain-ok", runId, Guid.NewGuid(), scheduledFor);
        await session.AcceptAsync(deliveryId);
        await session.ReceiveReportAsync();
        await host.StopAsync();

        var span = capture.Run(deliveryId);
        Assert.Equal(TronTelemetry.RunActivityName, span.OperationName);
        Assert.Equal(ActivityKind.Consumer, span.Kind);
        Assert.Equal(ActivityStatusCode.Ok, span.Status);
        Assert.Equal("plain-ok", span.GetTagItem(TronTelemetry.JobNameTag));
        Assert.Equal(runId.ToString(), span.GetTagItem(TronTelemetry.RunIdTag));
        Assert.Equal("2026-12-13T05:00:00.0000000+00:00", span.GetTagItem(TronTelemetry.ScheduledForTag));
        Assert.Equal(TronTelemetry.OutcomeOk, span.GetTagItem(TronTelemetry.OutcomeTag));

        var outcome = Assert.Single(capture.Of(TronTelemetry.RunOutcomesInstrument));
        Assert.Equal(1, outcome.Value);
        Assert.Equal("plain-ok", outcome.Tags[TronTelemetry.JobNameTag]);
        Assert.Equal(TronTelemetry.OutcomeOk, outcome.Tags[TronTelemetry.OutcomeTag]);
        var duration = Assert.Single(capture.Of(TronTelemetry.RunDurationInstrument));
        Assert.InRange(duration.Value, 0, 10);
        Assert.Equal(TronTelemetry.OutcomeOk, duration.Tags[TronTelemetry.OutcomeTag]);
        Assert.Empty(capture.Of(TronTelemetry.LateReportsInstrument));
    }

    [Fact]
    public async Task AnErrRunIsAnErrorSpanAndCountedAsErr()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<ReturnsErrJob>());
        using var capture = new TelemetryCapture(host.Services.GetRequiredService<IMeterFactory>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var deliveryId = Guid.NewGuid();
        await session.SendWorkAsync(deliveryId, "returns-err", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await session.AcceptAsync(deliveryId);
        var report = await session.ReceiveReportAsync();
        await host.StopAsync();

        Assert.Equal(ReturnsErrJob.Message, report.Outcome.Err);
        var span = capture.Run(deliveryId);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal(ReturnsErrJob.Message, span.StatusDescription);
        Assert.Equal(TronTelemetry.OutcomeErr, span.GetTagItem(TronTelemetry.OutcomeTag));
        Assert.Empty(span.Events);

        var outcome = Assert.Single(capture.Of(TronTelemetry.RunOutcomesInstrument));
        Assert.Equal("returns-err", outcome.Tags[TronTelemetry.JobNameTag]);
        Assert.Equal(TronTelemetry.OutcomeErr, outcome.Tags[TronTelemetry.OutcomeTag]);
        Assert.Equal(TronTelemetry.OutcomeErr, Assert.Single(capture.Of(TronTelemetry.RunDurationInstrument)).Tags[TronTelemetry.OutcomeTag]);
    }

    [Fact]
    public async Task AThrowingJobIsAnErrorSpanWithTheExceptionAndCountedAsErr()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<OutcomeThrowsJob>());
        using var capture = new TelemetryCapture(host.Services.GetRequiredService<IMeterFactory>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var deliveryId = Guid.NewGuid();
        await session.SendWorkAsync(deliveryId, "outcome-throws", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await session.AcceptAsync(deliveryId);
        var report = await session.ReceiveReportAsync();
        await host.StopAsync();

        Assert.Equal("upstream timed out", report.Outcome.Err);
        var span = capture.Run(deliveryId);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("upstream timed out", span.StatusDescription);
        Assert.Equal(TronTelemetry.OutcomeErr, span.GetTagItem(TronTelemetry.OutcomeTag));
        var thrown = Assert.Single(span.Events);
        Assert.Equal(TronTelemetry.ExceptionEventName, thrown.Name);
        var tags = thrown.Tags.ToDictionary(tag => tag.Key, tag => tag.Value);
        Assert.Equal(typeof(TimeoutException).FullName, tags["exception.type"]);
        Assert.Equal("upstream timed out", tags["exception.message"]);

        var outcome = Assert.Single(capture.Of(TronTelemetry.RunOutcomesInstrument));
        Assert.Equal(TronTelemetry.OutcomeErr, outcome.Tags[TronTelemetry.OutcomeTag]);
    }

    [Fact]
    public async Task AReportTronRecordsAsLateIsCountedForItsJob()
    {
        using var host = TestHost.Build(TestHost.Config(tron.Url, directory), jobs => jobs.AddJob<PlainOkJob>());
        using var capture = new TelemetryCapture(host.Services.GetRequiredService<IMeterFactory>());
        await host.StartAsync();
        var session = await tron.NextSessionAsync();

        var onTime = Guid.NewGuid();
        await session.SendWorkAsync(onTime, "plain-ok", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await session.AcceptAsync(onTime);
        await session.ReceiveReportAsync(late: false);
        var late = Guid.NewGuid();
        await session.SendWorkAsync(late, "plain-ok", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await session.AcceptAsync(late);
        await session.ReceiveReportAsync(late: true);

        var counted = await capture.WaitForAsync(TronTelemetry.LateReportsInstrument, 1);
        await host.StopAsync();

        var lateReport = Assert.Single(counted);
        Assert.Equal(1, lateReport.Value);
        Assert.Equal("plain-ok", lateReport.Tags[TronTelemetry.JobNameTag]);
        Assert.Equal(2, capture.Of(TronTelemetry.RunOutcomesInstrument).Count);
    }
}

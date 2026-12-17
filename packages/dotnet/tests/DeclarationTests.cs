using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.Logging;
using Xunit;
using JobDeclaration = Cruma.Tron.Runner.JobDeclaration;

namespace Cruma.Tron.Runner.Tests;

public sealed class DeclarationTests : IAsyncLifetime
{
    private readonly HttpListener listener = new();
    private readonly RecordingLogger logger = new();
    private Uri tronUrl = null!;

    public Task InitializeAsync()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        tronUrl = new Uri($"http://127.0.0.1:{port}");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        listener.Stop();
        listener.Close();
        return Task.CompletedTask;
    }

    private static JobDeclaration Nightly() => new()
    {
        Cron = "0 30 5 * * *",
        TimeZone = "Europe/Stockholm",
        Overlap = Overlap.Skip,
        Retries = new Retries { MaxAttempts = 3, Backoff = Backoff.Exponential, BackoffSeconds = 30, MaxBackoffSeconds = 600, OnErr = true },
        MissedRun = MissedRun.DeferUntilRunner(2),
        DeliveryMode = DeliveryMode.AtLeast(2),
        DeliveryTimeoutSeconds = 45,
        LatenessThresholdSeconds = 600,
        Notify = new Notifications { Events = [NotifyOn.Failed, NotifyOn.Missed], ReminderIntervalSeconds = 3600 },
    };

    [Fact]
    public async Task DeclarationsAreAnnouncedAsJobsOnTheFirstConnectAndAgainAfterAReconnect()
    {
        var server = Task.Run(async () =>
        {
            var first = await AnnounceOnceAsync(closeAfter: true);
            var second = await AnnounceOnceAsync(closeAfter: false);
            return (first, second);
        });

        await using var runner = NewRunner();
        runner.Handle("cleanup-search-logs", Ok, Nightly());
        runner.Handle("named", Ok, new JobDeclaration { Name = "hourly", Cron = "0 0 * * * *" });
        runner.Handle("plain", Ok);
        await runner.ConnectAsync();
        var (first, second) = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        Assert.Equal(first, second);
        var announcement = AnnounceFrame.FromJson(first).Announcement;
        Assert.Equal(new[] { "cleanup-search-logs", "named", "plain" }, announcement.HandlerKeys);
        Assert.Equal(2, announcement.Jobs.Count);

        var nightly = announcement.Jobs[0];
        Assert.Equal("cleanup-search-logs", nightly.Name);
        Assert.Equal("cleanup-search-logs", nightly.HandlerKey);
        Assert.Equal("0 30 5 * * *", nightly.Cron);
        Assert.Equal("Europe/Stockholm", nightly.TimeZone);
        Assert.Equal(OverlapPolicyEnum.Skip, nightly.OverlapPolicy);
        Assert.Equal(3, nightly.RetryPolicy.MaxAttempts);
        Assert.Equal(RetryBackoffEnum.Exponential, nightly.RetryPolicy.Backoff);
        Assert.Equal(30, nightly.RetryPolicy.BackoffSeconds);
        Assert.Equal(600, nightly.RetryPolicy.MaxBackoffSeconds);
        Assert.True(nightly.RetryPolicy.OnErr);
        Assert.False(nightly.RetryPolicy.OnAcceptTimeout);
        Assert.False(nightly.RetryPolicy.OnNetworkError);
        Assert.Equal(512, nightly.RetryPolicy.ResponseExcerptMaxBytes);
        Assert.Equal(Policy.DeferredUntilRunner, nightly.MissedRun.Policy);
        Assert.Equal(2, nightly.MissedRun.Limit);
        Assert.Equal(Mode.AdvancedAtLeast, nightly.DeliveryMode.Mode);
        Assert.Equal(2, nightly.DeliveryMode.Count);
        Assert.Equal(45, nightly.DeliveryTimeoutSeconds);
        Assert.Equal(600, nightly.LatenessThresholdSeconds);
        Assert.Equal(new[] { NotificationEventElement.Failed, NotificationEventElement.Missed }, nightly.Notifications.Events);
        Assert.Equal(3600, nightly.Notifications.ReminderIntervalSeconds);

        var hourly = announcement.Jobs[1];
        Assert.Equal("hourly", hourly.Name);
        Assert.Equal("named", hourly.HandlerKey);
        Assert.Null(hourly.OverlapPolicy);
        Assert.Null(hourly.RetryPolicy);
    }

    // The two cron declarations below as the SDK sent them before manual declarations existed: only the fields that
    // existed then, serialized by the generated bindings. Tron hashes what it receives, so a cron declaration must keep
    // sending exactly these bytes; a `manual` member, even `false`, would change them.
    private static string CronDeclarationsBeforeManual() => JsonSerializer.Serialize(
        new List<Cruma.Tron.Runner.Generated.JobDeclaration>
        {
            new()
            {
                Cron = "0 30 5 * * *",
                DeliveryMode = new DeliveryModeClass { Mode = Mode.AdvancedAtLeast, Count = 2 },
                DeliveryTimeoutSeconds = 45,
                HandlerKey = "nightly",
                LatenessThresholdSeconds = 600,
                MissGraceSeconds = 120,
                MissedRun = new MissedRunClass { Policy = Policy.DeferredUntilRunner, Limit = 2 },
                Name = "nightly",
                Notifications = new JobDeclarationNotifications
                {
                    Events = [NotificationEventElement.Failed, NotificationEventElement.Missed],
                    ReminderIntervalSeconds = 3600,
                },
                OverlapPolicy = OverlapPolicyEnum.Skip,
                RetryPolicy = new RetryPolicy
                {
                    Backoff = RetryBackoffEnum.Exponential,
                    BackoffSeconds = 30,
                    MaxAttempts = 3,
                    MaxBackoffSeconds = 600,
                    OnAcceptTimeout = false,
                    OnDisconnect = false,
                    OnErr = true,
                    OnInterrupted = false,
                    OnNetworkError = false,
                    OnRetryableStatus = false,
                    OnTimeout = false,
                    RecordResponseExcerpt = false,
                    ResponseExcerptMaxBytes = 512,
                },
                TimeZone = "Europe/Stockholm",
            },
            new() { Cron = "0 0 * * * *", HandlerKey = "hourly", Name = "hourly" },
        },
        Converter.Settings);

    [Fact]
    public async Task ACronDeclarationIsAnnouncedByteForByteAsBeforeManualDeclarations()
    {
        var server = Task.Run(() => AnnounceOnceAsync(closeAfter: false));

        await using var runner = NewRunner();
        runner.Handle("nightly", Ok, new JobDeclaration
        {
            Cron = "0 30 5 * * *",
            TimeZone = "Europe/Stockholm",
            Overlap = Overlap.Skip,
            Retries = new Retries { MaxAttempts = 3, Backoff = Backoff.Exponential, BackoffSeconds = 30, MaxBackoffSeconds = 600, OnErr = true },
            MissedRun = MissedRun.DeferUntilRunner(2),
            DeliveryMode = DeliveryMode.AtLeast(2),
            DeliveryTimeoutSeconds = 45,
            LatenessThresholdSeconds = 600,
            MissGraceSeconds = 120,
            Notify = new Notifications { Events = [NotifyOn.Failed, NotifyOn.Missed], ReminderIntervalSeconds = 3600 },
        });
        runner.Handle("hourly", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
        await runner.ConnectAsync();
        var raw = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        Assert.Contains(CronDeclarationsBeforeManual(), raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AManualDeclarationIsAnnouncedWithManualTrueAndNoCron()
    {
        var server = Task.Run(() => AnnounceOnceAsync(closeAfter: false));

        await using var runner = NewRunner();
        runner.Handle("rebuild-index", Ok, new JobDeclaration { Manual = true });
        runner.Handle("hourly", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
        await runner.ConnectAsync();
        var raw = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        var jobs = AnnounceFrame.FromJson(raw).Announcement.Jobs;
        Assert.Equal(new[] { "rebuild-index", "hourly" }, jobs.Select(job => job.Name));
        Assert.Equal("rebuild-index", jobs[0].HandlerKey);
        Assert.True(jobs[0].Manual);
        Assert.Null(jobs[0].Cron);
        Assert.Equal("0 0 * * * *", jobs[1].Cron);
        Assert.Null(jobs[1].Manual);
    }

    [Fact]
    public async Task ADeclarationWithNeitherOrBothSchedulesFailsAtHandle()
    {
        await using var runner = NewRunner();

        var neither = Assert.Throws<ArgumentException>(() => runner.Handle("neither", Ok, new JobDeclaration { TimeZone = "UTC" }));
        Assert.Contains("Cron expression or Manual = true", neither.Message, StringComparison.Ordinal);
        var both = Assert.Throws<ArgumentException>(() => runner.Handle("both", Ok, new JobDeclaration { Cron = "0 0 * * * *", Manual = true }));
        Assert.Contains("Cron or Manual, not both", both.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => runner.Handle("empty", Ok, new JobDeclaration { Cron = "" }));

        // Nothing was registered by the refused calls, so the keys are still free.
        runner.Handle("neither", Ok, new JobDeclaration { Manual = true });
        runner.Handle("both", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
    }

    [Fact]
    public async Task ARunnerWithoutDeclarationsLeavesJobsOutOfTheAnnouncement()
    {
        var server = Task.Run(() => AnnounceOnceAsync(closeAfter: false));

        await using var runner = NewRunner();
        runner.Handle("plain", Ok);
        await runner.ConnectAsync();
        var raw = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        Assert.DoesNotContain("\"jobs\"", raw);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task EachResultIsRaisedAndLoggedAndARefusalLeavesTheOtherHandlersWorking()
    {
        var appliedJob = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        ReportFrame? report = null;
        var server = Task.Run(async () =>
        {
            var ws = await AcceptAsync();
            await ReadAsync(ws);
            await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() });
            await ReadAsync(ws);
            await WriteAsync(ws, new AnnouncedFrame
            {
                Type = AnnouncedFrameType.Announced,
                Jobs =
                [
                    new JobDeclarationResult { Name = "bad", Outcome = new JobDeclarationOutcome { Status = Status.Refused, Reason = JobDeclarationRefusalEnum.InvalidCron } },
                    new JobDeclarationResult { Name = "good", Outcome = new JobDeclarationOutcome { Status = Status.Applied, JobId = appliedJob } },
                ],
            });
            await WriteAsync(ws, new WorkFrame
            {
                Type = WorkFrameType.Work,
                DeliveryId = deliveryId,
                JobId = appliedJob,
                HandlerKey = "good",
                JobName = "good",
                RunId = Guid.NewGuid(),
                ScheduledFor = DateTime.UtcNow.ToString("O"),
                AcceptDeadline = DateTime.UtcNow.AddSeconds(30).ToString("O"),
            });
            await ReadAsync(ws);
            await WriteAsync(ws, new AcceptedFrame { Type = AcceptedFrameType.Accepted, DeliveryId = deliveryId, Secret = "s" });
            report = ReportFrame.FromJson(await ReadAsync(ws));
            await WriteAsync(ws, new ReportRecordedFrame { Type = ReportRecordedEventType.ReportRecorded, DeliveryId = deliveryId, Late = false });
            return ws;
        });

        await using var runner = NewRunner();
        var results = new List<JobDeclarationResult>();
        runner.JobDeclared += result => results.Add(result);
        runner.Handle("bad", Ok, new JobDeclaration { Cron = "not a cron" });
        runner.Handle("good", (_, _) => Task.FromResult(Outcome.Ok("ran")), new JobDeclaration { Cron = "0 0 * * * *" });
        await runner.ConnectAsync();
        using var ws = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        Assert.Equal(new[] { Status.Refused, Status.Applied }, results.Select(r => r.Outcome.Status));
        Assert.Equal("ran", report?.Outcome.Ok);
        var refusal = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal("declared job bad refused: InvalidCron", refusal.Message);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message == $"declared job good applied (job {appliedJob})");
    }

    [Fact]
    public async Task AnOutcomeOrRefusalReasonThisSdkDoesNotKnowIsRaisedAsUnknownAndTheRunnerStillConnects()
    {
        // The generated encoder cannot write a value the SDK does not know, so a newer Tron's answer is a typed mirror of
        // the frame whose status is any JSON value (a known one written by the generated encoder) and whose reason is open.
        var announced = new NewerTronAnnouncedFrame(
            AnnouncedFrameType.Announced,
            [
                new NewerTronJobResult("nightly", new NewerTronOutcome(JsonSerializer.SerializeToElement("superseded_by_a_newer_tron"), Guid.NewGuid(), null)),
                new NewerTronJobResult("hourly", new NewerTronOutcome(JsonSerializer.SerializeToElement(Status.Refused, Converter.Settings), null, "refused_by_a_newer_tron")),
            ]);
        var server = Task.Run(async () =>
        {
            var ws = await AcceptAsync();
            await ReadAsync(ws);
            await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() });
            await ReadAsync(ws);
            await WriteAsync(ws, announced);
            return ws;
        });

        await using var runner = NewRunner();
        var results = new List<JobDeclarationResult>();
        runner.JobDeclared += result => results.Add(result);
        runner.Handle("nightly", Ok, new JobDeclaration { Cron = "0 30 5 * * *" });
        runner.Handle("hourly", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
        await runner.ConnectAsync();
        using var ws = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        Assert.Equal(new[] { Status.Unknown, Status.Refused }, results.Select(r => r.Outcome.Status));
        Assert.Equal(JobDeclarationRefusalEnum.Unknown, results[1].Outcome.Reason);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.StartsWith("declared job nightly answered with an outcome this SDK does not know"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message == "declared job hourly refused: Unknown");
    }

    [Fact]
    public async Task ATronWithoutDeclarationSupportIsAnnouncedAgainWithoutJobsAndLoggedOnce()
    {
        var server = Task.Run(async () =>
        {
            var announces = new List<string>();
            for (var connection = 0; connection < 2; connection++)
            {
                var ws = await AcceptAsync();
                await ReadAsync(ws);
                await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() });
                var withJobs = await ReadAsync(ws);
                announces.Add(withJobs);
                await WriteAsync(ws, new ProtocolErrorFrame { Type = ProtocolErrorFrameType.ProtocolError, Reason = ProtocolViolationEnum.MalformedMessage });
                var withoutJobs = await ReadAsync(ws);
                announces.Add(withoutJobs);
                await WriteAsync(ws, new AnnouncedFrame { Type = AnnouncedFrameType.Announced });
                if (connection == 0)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "reconnect please", default);
                    ws.Dispose();
                }
            }

            return announces;
        });

        await using var runner = NewRunner();
        Exception? fault = null;
        runner.Faulted += exception => fault = exception;
        runner.Handle("declared", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
        await runner.ConnectAsync();
        var announces = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        Assert.Contains("\"jobs\"", announces[0]);
        Assert.DoesNotContain("\"jobs\"", announces[1]);
        Assert.Equal(new[] { "declared" }, AnnounceFrame.FromJson(announces[1]).Announcement.HandlerKeys);
        Assert.Contains("\"jobs\"", announces[2]);
        Assert.DoesNotContain("\"jobs\"", announces[3]);
        Assert.Null(fault);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal((LogLevel.Warning, "declarations not supported by this server"), (entry.Level, entry.Message));
    }

    [Fact]
    public async Task ATronWithoutManualDeclarationsTakesTheScheduledOnesAndEachManualOneIsReportedRefused()
    {
        var cronJob = Guid.NewGuid();
        var server = Task.Run(async () =>
        {
            // Like a Tron before manual declarations: an announced declaration without `cron` does not decode.
            var ws = await AcceptAsync();
            await ReadAsync(ws);
            await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() });
            var withManual = await ReadAsync(ws);
            await WriteAsync(ws, new ProtocolErrorFrame { Type = ProtocolErrorFrameType.ProtocolError, Reason = ProtocolViolationEnum.MalformedMessage });
            var scheduledOnly = await ReadAsync(ws);
            await WriteAsync(ws, new AnnouncedFrame
            {
                Type = AnnouncedFrameType.Announced,
                Jobs = [new JobDeclarationResult { Name = "hourly", Outcome = new JobDeclarationOutcome { Status = Status.Applied, JobId = cronJob } }],
            });
            return (withManual, scheduledOnly);
        });

        await using var runner = NewRunner();
        Exception? fault = null;
        runner.Faulted += exception => fault = exception;
        var results = new List<JobDeclarationResult>();
        runner.JobDeclared += result => { lock (results) results.Add(result); };
        runner.Handle("on-demand", Ok, new JobDeclaration { Manual = true });
        runner.Handle("hourly", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
        await runner.ConnectAsync();
        var (withManual, scheduledOnly) = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        var sentFirst = AnnounceFrame.FromJson(withManual).Announcement.Jobs;
        Assert.Equal(new[] { ("on-demand", (bool?)true), ("hourly", null) }, sentFirst.Select(job => (job.Name, job.Manual)));
        var announcement = AnnounceFrame.FromJson(scheduledOnly).Announcement;
        Assert.Equal(new[] { "hourly", "on-demand" }, announcement.HandlerKeys);
        Assert.Equal(new[] { "hourly" }, announcement.Jobs.Select(job => job.Name));
        Assert.Null(fault);
        lock (results)
        {
            Assert.Equal(new[] { ("on-demand", Status.Refused), ("hourly", Status.Applied) }, results.Select(r => (r.Name, r.Outcome.Status)));
            Assert.Null(results[0].Outcome.Reason);
        }

        Assert.Contains((LogLevel.Warning, "declared job on-demand refused: manual declarations not supported by this server"), logger.Entries);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message == JobDeclaration.NotSupportedMessage);
    }

    [Fact]
    public async Task ATronWithoutDeclarationSupportGetsNoJobsWhenManualOnesAreDeclaredToo()
    {
        var server = Task.Run(async () =>
        {
            var ws = await AcceptAsync();
            await ReadAsync(ws);
            await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() });
            var announces = new List<string>();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                announces.Add(await ReadAsync(ws));
                await WriteAsync(ws, new ProtocolErrorFrame { Type = ProtocolErrorFrameType.ProtocolError, Reason = ProtocolViolationEnum.MalformedMessage });
            }

            announces.Add(await ReadAsync(ws));
            await WriteAsync(ws, new AnnouncedFrame { Type = AnnouncedFrameType.Announced });
            return announces;
        });

        await using var runner = NewRunner();
        Exception? fault = null;
        runner.Faulted += exception => fault = exception;
        runner.Handle("on-demand", Ok, new JobDeclaration { Manual = true });
        runner.Handle("hourly", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
        await runner.ConnectAsync();
        var announces = await server.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopAsync();

        Assert.Equal(2, AnnounceFrame.FromJson(announces[0]).Announcement.Jobs.Count);
        Assert.Equal(new[] { "hourly" }, AnnounceFrame.FromJson(announces[1]).Announcement.Jobs.Select(job => job.Name));
        Assert.Null(AnnounceFrame.FromJson(announces[2]).Announcement.Jobs);
        Assert.Null(fault);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal((LogLevel.Warning, "declarations not supported by this server"), (entry.Level, entry.Message));
    }

    [Fact]
    public async Task AMalformedMessageAnswerWithoutDeclarationsIsStillARejectedAnnouncement()
    {
        var server = Task.Run(async () =>
        {
            var ws = await AcceptAsync();
            await ReadAsync(ws);
            await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() });
            await ReadAsync(ws);
            await WriteAsync(ws, new ProtocolErrorFrame { Type = ProtocolErrorFrameType.ProtocolError, Reason = ProtocolViolationEnum.MalformedMessage });
            return ws;
        });

        await using var runner = NewRunner();
        runner.Handle("plain", Ok);
        var failure = await Assert.ThrowsAsync<ConnectFailedException>(() => runner.ConnectAsync());
        (await server).Dispose();

        Assert.Equal(ConnectFailureEnum.AnnouncementRejected, failure.Reason);
    }

    [Fact]
    public void ARunnerDeclaresAtMostTheProtocolLimit()
    {
        var runner = NewRunner();
        for (var index = 0; index < JobDeclaration.MaxPerRunner; index++)
        {
            runner.Handle($"job-{index}", Ok, new JobDeclaration { Cron = "0 0 * * * *" });
        }

        Assert.Throws<InvalidOperationException>(() => runner.Handle("one-too-many", Ok, new JobDeclaration { Cron = "0 0 * * * *" }));
        runner.Handle("undeclared", Ok);
    }

    [Fact]
    public void EverySdkEnumValueMapsToADistinctProtocolValueAndCoversIt()
    {
        Assert.Equal(Enum.GetValues<OverlapPolicyEnum>().Order(), Enum.GetValues<Overlap>().Select(v => v.ToWire()).Order());
        Assert.Equal(Enum.GetValues<RetryBackoffEnum>().Order(), Enum.GetValues<Backoff>().Select(v => v.ToWire()).Order());
        Assert.Equal(Enum.GetValues<NotificationEventElement>().Order(), Enum.GetValues<NotifyOn>().Select(v => v.ToWire()).Order());
    }

    [Fact]
    public void TheReadmeDeclarationExampleIsTheCompiledOne()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "README.md")) || !Directory.Exists(Path.Combine(root, "tests")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("packages/dotnet not found above the test binary");
        }

        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        var start = readme.IndexOf("<!-- declaration-example:start -->\n```csharp\n", StringComparison.Ordinal);
        var end = readme.IndexOf("```\n<!-- declaration-example:end -->", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "README.md has no declaration example block");
        var documented = readme[(start + "<!-- declaration-example:start -->\n```csharp\n".Length)..end];

        var source = File.ReadAllLines(Path.Combine(root, "tests", "DeclarationTests.cs"));
        var from = Array.FindIndex(source, line => line.Trim() == "// declaration-example:start") + 1;
        var to = Array.FindIndex(source, line => line.Trim() == "// declaration-example:end");
        var compiled = string.Concat(source[from..to].Select(line => (line.Length >= 8 ? line[8..] : line.TrimStart()) + "\n"));
        Assert.Equal(compiled, documented);
    }

    // Never run: it only has to compile, and TheReadmeDeclarationExampleIsTheCompiledOne keeps README.md equal to it.
    internal static void DocumentedDeclarationExample(RunnerClient runner)
    {
        // declaration-example:start
        runner.Handle(
            "cleanup-search-logs",
            (delivery, cancellationToken) => Task.FromResult(Outcome.Ok("cleaned")),
            new JobDeclaration
            {
                Cron = "0 30 5 * * *", // cron with a seconds field
                TimeZone = "Europe/Stockholm",
                Overlap = Overlap.Skip,
                Retries = new Retries { MaxAttempts = 3, Backoff = Backoff.Exponential, BackoffSeconds = 30, MaxBackoffSeconds = 600, OnErr = true },
                MissedRun = MissedRun.DeferUntilRunner(limit: 1),
                DeliveryMode = DeliveryMode.OneRunner,
                LatenessThresholdSeconds = 600,
                Notify = new Notifications { Events = [NotifyOn.Failed, NotifyOn.Missed] },
            });

        // A handler without a declaration, exactly as before.
        runner.Handle("ad-hoc", (delivery, cancellationToken) => Task.FromResult(Outcome.Ok("ran")));
        // declaration-example:end
    }

    private static Task<Outcome> Ok(Delivery delivery, CancellationToken cancellationToken) => Task.FromResult(Outcome.Ok("ok"));

    private RunnerClient NewRunner() => new(new RunnerClientOptions
    {
        TronUrl = tronUrl,
        Token = "declaring-key",
        SecretStore = new MemorySecrets(),
        Logger = logger,
        ReconnectInitialDelay = TimeSpan.FromMilliseconds(10),
    });

    private async Task<WebSocket> AcceptAsync()
    {
        var context = await listener.GetContextAsync();
        return (await context.AcceptWebSocketAsync(null)).WebSocket;
    }

    private async Task<string> AnnounceOnceAsync(bool closeAfter)
    {
        var ws = await AcceptAsync();
        await ReadAsync(ws);
        await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() });
        var announce = await ReadAsync(ws);
        await WriteAsync(ws, new AnnouncedFrame { Type = AnnouncedFrameType.Announced, Jobs = [] });
        if (closeAfter)
        {
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "reconnect please", default);
            ws.Dispose();
        }

        return announce;
    }

    private static async Task<string> ReadAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult received;
        do
        {
            received = await ws.ReceiveAsync(buffer.AsMemory(), default);
            message.Write(buffer, 0, received.Count);
        }
        while (!received.EndOfMessage);

        return Encoding.UTF8.GetString(message.ToArray());
    }

    private static Task WriteAsync(WebSocket ws, object frame) => ws.SendAsync(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame, frame.GetType(), Converter.Settings)),
        WebSocketMessageType.Text,
        endOfMessage: true,
        default);

    private sealed record NewerTronAnnouncedFrame(
        [property: JsonPropertyName("type")] AnnouncedFrameType Type,
        [property: JsonPropertyName("jobs")] List<NewerTronJobResult> Jobs);

    private sealed record NewerTronJobResult(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("outcome")] NewerTronOutcome Outcome);

    private sealed record NewerTronOutcome(
        [property: JsonPropertyName("status")] JsonElement Status,
        [property: JsonPropertyName("job_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? JobId,
        [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Message)> entries = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (entries)
                {
                    return entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries)
            {
                entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<Guid, string> secrets = new();

        public ValueTask SaveAsync(Guid deliveryId, string secret, CancellationToken cancellationToken)
        {
            lock (secrets)
            {
                secrets[deliveryId] = secret;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> LoadAsync(Guid deliveryId, CancellationToken cancellationToken)
        {
            lock (secrets)
            {
                return ValueTask.FromResult(secrets.TryGetValue(deliveryId, out var secret) ? secret : null);
            }
        }

        public ValueTask RemoveAsync(Guid deliveryId, CancellationToken cancellationToken)
        {
            lock (secrets)
            {
                secrets.Remove(deliveryId);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<Guid>> PendingAsync(CancellationToken cancellationToken)
        {
            lock (secrets)
            {
                return ValueTask.FromResult<IReadOnlyList<Guid>>(secrets.Keys.ToList());
            }
        }
    }
}

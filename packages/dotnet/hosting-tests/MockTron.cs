using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Cruma.Tron.Runner.Generated;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

/// <summary>
/// A scripted Tron on a loopback port, speaking the generated protocol frames like the base SDK's tests do. Each
/// runner connection is authenticated and its announcement answered (every declaration <c>Applied</c> unless
/// <see cref="Declare"/> says otherwise); the test then drives the session.
/// </summary>
internal sealed class MockTron : IAsyncDisposable
{
    private readonly HttpListener listener = new();
    private readonly Channel<MockSession> sessions = Channel.CreateUnbounded<MockSession>();
    private readonly Task acceptLoop;
    private int connections;

    public MockTron(Func<Task>? beforeHandshake = null)
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Url = new Uri($"http://127.0.0.1:{port}");
        acceptLoop = Task.Run(() => AcceptAsync(beforeHandshake));
    }

    public Uri Url { get; }

    /// <summary>Tron's answer to each declaration on the next handshakes; <see langword="null"/> applies every one.</summary>
    public Func<Generated.JobDeclaration, JobDeclarationOutcome>? Declare { get; set; }

    /// <summary>How many WebSocket connections a runner opened.</summary>
    public int Connections => Volatile.Read(ref connections);

    /// <summary>The next runner session, after its handshake.</summary>
    public async Task<MockSession> NextSessionAsync() =>
        await sessions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

    public async ValueTask DisposeAsync()
    {
        listener.Stop();
        listener.Close();
        try
        {
            await acceptLoop;
        }
        catch
        {
        }
    }

    private async Task AcceptAsync(Func<Task>? beforeHandshake)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception) when (!listener.IsListening)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!context.Request.IsWebSocketRequest)
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                continue;
            }

            Interlocked.Increment(ref connections);
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            _ = Task.Run(async () =>
            {
                if (beforeHandshake is not null)
                {
                    await beforeHandshake();
                }

                var session = new MockSession(socket, context);
                await session.HandshakeAsync(Declare);
                await sessions.Writer.WriteAsync(session);
            });
        }
    }
}

/// <summary>One runner connection to <see cref="MockTron"/>.</summary>
internal sealed class MockSession
{
    private readonly WebSocket socket;
    private readonly HttpListenerContext context;

    public MockSession(WebSocket socket, HttpListenerContext context)
    {
        this.socket = socket;
        this.context = context;
    }

    /// <summary>The runner's announcement on this connection.</summary>
    public RunnerAnnouncement Announcement { get; private set; } = null!;

    internal async Task HandshakeAsync(Func<Generated.JobDeclaration, JobDeclarationOutcome>? declare)
    {
        AuthenticateFrame.FromJson(await ReadAsync());
        await WriteAsync(new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = Guid.NewGuid() }.ToJson());
        Announcement = AnnounceFrame.FromJson(await ReadAsync()).Announcement;
        await WriteAsync(new AnnouncedFrame
        {
            Type = AnnouncedFrameType.Announced,
            Jobs = (Announcement.Jobs ?? [])
                .Select(job => new JobDeclarationResult
                {
                    Name = job.Name,
                    Outcome = declare?.Invoke(job) ?? new JobDeclarationOutcome { Status = Status.Applied, JobId = Guid.NewGuid() },
                })
                .ToList(),
        }.ToJson());
    }

    /// <summary>Pushes work for <paramref name="handlerKey"/>.</summary>
    public Task SendWorkAsync(
        Guid deliveryId,
        string handlerKey,
        Guid runId,
        Guid jobId,
        DateTimeOffset scheduledFor,
        long? attempt = null,
        string? state = null) =>
        WriteAsync(new WorkFrame
        {
            Type = WorkFrameType.Work,
            DeliveryId = deliveryId,
            JobId = jobId,
            HandlerKey = handlerKey,
            JobName = handlerKey,
            RunId = runId,
            Attempt = attempt,
            State = state,
            ScheduledFor = scheduledFor.UtcDateTime.ToString("O"),
            AcceptDeadline = DateTime.UtcNow.AddSeconds(30).ToString("O"),
        }.ToJson());

    /// <summary>Reads the runner's accept for <paramref name="deliveryId"/> and answers it with a secret.</summary>
    public async Task AcceptAsync(Guid deliveryId)
    {
        var accept = AcceptFrame.FromJson(await ReadAsync());
        if (accept.DeliveryId != deliveryId)
        {
            throw new InvalidOperationException($"accept for {accept.DeliveryId}, expected {deliveryId}");
        }

        await WriteAsync(new AcceptedFrame { Type = AcceptedFrameType.Accepted, DeliveryId = deliveryId, Secret = SecretFor(deliveryId) }.ToJson());
    }

    /// <summary>Pushes work for <paramref name="handlerKey"/> and answers its accept; returns the delivery's id.</summary>
    public async Task<Guid> StartRunAsync(string handlerKey, long? attempt = null, string? state = null)
    {
        var deliveryId = Guid.NewGuid();
        await SendWorkAsync(deliveryId, handlerKey, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, attempt, state);
        await AcceptAsync(deliveryId);
        return deliveryId;
    }

    /// <summary>Reads the next report and records it, as late when <paramref name="late"/> is set.</summary>
    public async Task<ReportFrame> ReceiveReportAsync(bool late = false, CheckpointRefusalEnum? stateRefused = null)
    {
        var report = await ReadReportAsync();
        await WriteAsync(new ReportRecordedFrame { Type = ReportRecordedEventType.ReportRecorded, DeliveryId = report.DeliveryId, Late = late, StateRefused = stateRefused }.ToJson());
        return report;
    }

    /// <summary>Reads the next report without answering it.</summary>
    public async Task<ReportFrame> ReadReportAsync()
    {
        var json = await ReadAsync();
        Assert.Equal(RunnerFrameKindEnum.Report, RunnerFrameTag.FromJson(json).Type);
        return ReportFrame.FromJson(json);
    }

    /// <summary>Reads the next checkpoint, which must be the runner's next frame, without answering it.</summary>
    public async Task<CheckpointFrame> ReadCheckpointAsync()
    {
        var json = await ReadAsync();
        Assert.Equal(RunnerFrameKindEnum.Checkpoint, RunnerFrameTag.FromJson(json).Type);
        return CheckpointFrame.FromJson(json);
    }

    /// <summary>Answers a checkpoint: recorded, or refused with <paramref name="refusal"/>.</summary>
    public Task AnswerCheckpointAsync(Guid deliveryId, CheckpointRefusalEnum? refusal = null) => WriteAsync(refusal is { } reason
        ? new CheckpointRefusedFrame { Type = CheckpointRefusedEventType.CheckpointRefused, DeliveryId = deliveryId, Reason = reason }.ToJson()
        : new CheckpointRecordedFrame { Type = CheckpointRecordedEventType.CheckpointRecorded, DeliveryId = deliveryId }.ToJson());

    /// <summary>Answers as a Tron that cannot decode the runner's last frame does; the connection stays open.</summary>
    public Task AnswerMalformedAsync() =>
        WriteAsync(new ProtocolErrorFrame { Type = ProtocolErrorFrameType.ProtocolError, Reason = ProtocolViolationEnum.MalformedMessage }.ToJson());

    /// <summary>A whole delivery: work, accept, report. Returns the report.</summary>
    public async Task<ReportFrame> RunAsync(string handlerKey, Guid? runId = null)
    {
        var deliveryId = Guid.NewGuid();
        await SendWorkAsync(deliveryId, handlerKey, runId ?? Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await AcceptAsync(deliveryId);
        return await ReceiveReportAsync();
    }

    /// <summary>Drops the connection without a close handshake, as a Tron that went away does.</summary>
    public void Drop() => context.Response.Abort();

    public static string SecretFor(Guid deliveryId) => "secret-" + deliveryId;

    private async Task<string> ReadAsync()
    {
        var buffer = new byte[64 * 1024];
        var length = 0;
        WebSocketReceiveResult received;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        do
        {
            received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), timeout.Token);
            length += received.Count;
        }
        while (!received.EndOfMessage);

        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    private Task WriteAsync(string json) => socket.SendAsync(
        Encoding.UTF8.GetBytes(json),
        WebSocketMessageType.Text,
        endOfMessage: true,
        CancellationToken.None);
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Cruma.Tron.Runner.Generated;
using Xunit;

namespace Cruma.Tron.Runner.Tests;

public sealed class ConnectionStateTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly HttpListener listener = new();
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostSessionTurnsIsConnectedOffRaisesSessionLostAndReconnects(bool abort)
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var dropFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            var (firstContext, first) = await AnnounceAsync(firstId);
            await dropFirst.Task;
            if (abort)
            {
                // Drop the TCP connection without a close handshake, as a crashed or unreachable Tron would.
                firstContext.Response.Abort();
            }
            else
            {
                await first.CloseAsync(WebSocketCloseStatus.NormalClosure, "going away", default);
            }

            first.Dispose();
            var (_, second) = await AnnounceAsync(secondId);
            await DrainUntilClosedAsync(second);
        });

        var started = new ConcurrentQueue<(Guid Id, bool Connected)>();
        var lost = new ConcurrentQueue<(Guid Id, bool Connected)>();
        var lostSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runner = NewRunner();
        runner.SessionStarted += id =>
        {
            started.Enqueue((id, runner.IsConnected));
            if (id == secondId)
            {
                reconnected.TrySetResult();
            }
        };
        runner.SessionLost += id =>
        {
            lost.Enqueue((id, runner.IsConnected));
            lostSignal.TrySetResult();
        };

        Assert.False(runner.IsConnected);
        await runner.ConnectAsync();
        Assert.True(runner.IsConnected);

        dropFirst.SetResult();
        await lostSignal.Task.WaitAsync(Wait);
        await reconnected.Task.WaitAsync(Wait);
        Assert.True(runner.IsConnected);

        await runner.StopAsync();
        Assert.False(runner.IsConnected);
        await server.WaitAsync(Wait);

        Assert.Equal(new[] { (firstId, true), (secondId, true) }, started.ToArray());
        // Raised once, for the first session, with IsConnected already off; stopping raised nothing.
        Assert.Equal(new[] { (firstId, false) }, lost.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingOrDisposingRaisesNoSessionLost(bool dispose)
    {
        var server = Task.Run(async () => await DrainUntilClosedAsync((await AnnounceAsync(Guid.NewGuid())).Socket));
        var lost = 0;
        var runner = NewRunner();
        runner.SessionLost += _ => Interlocked.Increment(ref lost);

        await runner.ConnectAsync();
        Assert.True(runner.IsConnected);
        if (dispose)
        {
            await runner.DisposeAsync();
        }
        else
        {
            await runner.StopAsync();
        }

        Assert.False(runner.IsConnected);
        await server.WaitAsync(Wait);
        Assert.Equal(0, Volatile.Read(ref lost));
        if (!dispose)
        {
            await runner.DisposeAsync();
        }

        Assert.Equal(0, Volatile.Read(ref lost));
    }

    private RunnerClient NewRunner()
    {
        var runner = new RunnerClient(new RunnerClientOptions
        {
            TronUrl = tronUrl,
            Token = "state-key",
            SecretStore = new NoSecrets(),
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(10),
        });
        runner.Handle("h", (_, _) => Task.FromResult(Outcome.Ok("ok")));
        return runner;
    }

    private async Task<(HttpListenerContext Context, WebSocket Socket)> AnnounceAsync(Guid sessionId)
    {
        var context = await listener.GetContextAsync();
        var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
        await ReadAsync(ws);
        await WriteAsync(ws, new AuthenticatedFrame { Type = AuthenticatedFrameType.Authenticated, SessionId = sessionId });
        await ReadAsync(ws);
        await WriteAsync(ws, new AnnouncedFrame { Type = AnnouncedFrameType.Announced });
        return (context, ws);
    }

    // Answers the runner's close handshake, so a stop ends promptly.
    private static async Task DrainUntilClosedAsync(WebSocket ws)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var received = await ws.ReceiveAsync(buffer, default);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
                    return;
                }
            }
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            ws.Dispose();
        }
    }

    private static async Task<string> ReadAsync(WebSocket ws)
    {
        var buffer = new byte[16 * 1024];
        var received = await ws.ReceiveAsync(buffer, default);
        return Encoding.UTF8.GetString(buffer, 0, received.Count);
    }

    private static Task WriteAsync(WebSocket ws, object frame) => ws.SendAsync(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame, frame.GetType(), Converter.Settings)),
        WebSocketMessageType.Text,
        endOfMessage: true,
        default);

    private sealed class NoSecrets : ISecretStore
    {
        public ValueTask SaveAsync(Guid deliveryId, string secret, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<string?> LoadAsync(Guid deliveryId, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);

        public ValueTask RemoveAsync(Guid deliveryId, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<Guid>> PendingAsync(CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<Guid>>([]);
    }
}

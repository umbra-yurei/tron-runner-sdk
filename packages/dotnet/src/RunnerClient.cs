using System.Globalization;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cruma.Tron.Runner;

/// <summary>
/// A Tron runner: it connects with a worker API key, announces its handlers, accepts the work Tron pushes, runs the
/// handler, and reports <see cref="Outcome.Ok"/> or <see cref="Outcome.Err"/>. A lost connection is re-established
/// automatically with exponential backoff; the delivery secret is persisted before a handler runs, so a delivery can
/// still be reported by a restarted process (<see cref="ReportPendingAsync"/>).
/// </summary>
public sealed class RunnerClient : IAsyncDisposable
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    // Tron's WebSocket drops the connection on a longer frame, far above its run-state limit, instead of refusing the state.
    private const int MaxFrameBytes = 16 * 1024 * 1024;

    private readonly RunnerClientOptions options;
    private readonly ISecretStore store;
    private readonly Uri channelUri;
    private readonly Dictionary<string, RunnerHandler> handlers = new(StringComparer.Ordinal);
    private readonly List<Generated.JobDeclaration> declarations = new();
    private readonly ILogger logger;
    private bool declarationsUnsupportedReported;
    private readonly object gate = new();
    private readonly HashSet<Guid> unanswered = new();
    private readonly Dictionary<Guid, (Delivery Delivery, RunnerHandler Handler)> awaitingAcceptance = new();
    private readonly Dictionary<Guid, TaskCompletionSource<ReportReceipt>> reportWaiters = new();
    private readonly TaskCompletionSource firstOutcome = NewSignal();
    private readonly CancellationTokenSource loopCts = new();
    private readonly CancellationTokenSource handlerCts = new();
    private TaskCompletionSource idle = NewSignal();
    private TaskCompletionSource<Session> currentSession = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? loopTask;
    private bool started;
    private volatile bool stopping;
    private bool connectedOnce;
    private volatile bool connected;
    private TimeSpan reconnectDelay;
    private readonly IReadOnlyList<string>? labels;

    /// <summary>Creates a runner; register handlers with <c>Handle</c>, then call <see cref="ConnectAsync"/>.</summary>
    public RunnerClient(RunnerClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ConcurrencyCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ConcurrencyCapacity must be positive");
        }

        this.options = options;
        store = options.SecretStore
            ?? new FileSecretStore(options.SecretDirectory
                ?? throw new ArgumentException("either SecretStore or SecretDirectory is required", nameof(options)));
        channelUri = ChannelUriFor(options.TronUrl);
        reconnectDelay = options.ReconnectInitialDelay;
        labels = options.Labels?.ToArray();
        logger = options.Logger ?? NullLogger.Instance;
    }

    /// <summary>The semantic version of this package, announced to Tron.</summary>
    public static string SdkVersion { get; } = ReadSdkVersion();

    /// <summary>The protocol version this package speaks, from the generated <see cref="ProtocolVersion.Current"/>.</summary>
    public static RunnerProtocolVersionEnum SupportedProtocolVersion { get; } =
        RunnerProtocolVersion.FromJson(ProtocolVersion.Current.ToJson());

    /// <summary>A new session was established and announced (also after every reconnect).</summary>
    public event Action<Guid>? SessionStarted;

    /// <summary>
    /// An established session was lost: the connection dropped or Tron closed it after the runner was announced. Raised
    /// with that session's id, after <see cref="IsConnected"/> turned <see langword="false"/> and before the runner
    /// reconnects; the next <see cref="SessionStarted"/> marks the reconnect. Not raised when the session ends because
    /// of <see cref="StopAsync"/> or <see cref="DisposeAsync"/>, nor for a connection that never got announced.
    /// </summary>
    public event Action<Guid>? SessionLost;

    /// <summary>
    /// <see langword="true"/> while a session is established and announced, so Tron can push work to this runner;
    /// <see langword="false"/> before <see cref="ConnectAsync"/> completes, while reconnecting after
    /// <see cref="SessionLost"/>, and once stopped or disposed. Already <see langword="true"/> when
    /// <see cref="SessionStarted"/> is raised.
    /// </summary>
    public bool IsConnected => connected;

    /// <summary>Tron accepted a delivery and its secret was persisted; the handler is about to run.</summary>
    public event Action<Guid>? DeliveryAccepted;

    /// <summary>Tron refused an acceptance; the handler was not run.</summary>
    public event Action<AcceptRefusedException>? AcceptRefused;

    /// <summary>A handler's report was recorded and its secret deleted.</summary>
    public event Action<ReportReceipt>? ReportRecorded;

    /// <summary>A handler's report was rejected; it is not retried and the secret is kept.</summary>
    public event Action<ReportRejectedException>? ReportRejected;

    /// <summary>
    /// Something failed outside the typed paths above: an undecodable frame, a protocol violation, work that cannot be
    /// routed, a secret store failure, or an authentication failure on a reconnect (which ends the runner).
    /// </summary>
    public event Action<Exception>? Faulted;

    /// <summary>
    /// Tron answered one of this runner's job declarations, on the first connection and on every reconnect:
    /// <c>Applied</c>, <c>Unchanged</c>, <c>Refused</c> with a typed reason, or <c>Conflict</c>. A refused declaration
    /// changes no job and never stops the runner or its other handlers.
    /// </summary>
    public event Action<JobDeclarationResult>? JobDeclared;

    /// <summary>Registers an async handler for a job's handler key; the registered keys are what is announced.</summary>
    public RunnerClient Handle(string handlerKey, RunnerHandler handler) => Register(handlerKey, handler, null);

    /// <summary>
    /// Registers an async handler and declares the scheduled job that runs it. The declarations are announced on every
    /// connection and Tron creates or updates each as a job managed by code; its answer is logged through
    /// <see cref="RunnerClientOptions.Logger"/> and raised as <see cref="JobDeclared"/>. Against a Tron that does not
    /// take declarations the runner announces its handlers without them and logs
    /// <see cref="JobDeclaration.NotSupportedMessage"/> once. A runner declares at most
    /// <see cref="JobDeclaration.MaxPerRunner"/> jobs.
    /// </summary>
    public RunnerClient Handle(string handlerKey, RunnerHandler handler, JobDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        return Register(handlerKey, handler, declaration);
    }

    private RunnerClient Register(string handlerKey, RunnerHandler handler, JobDeclaration? declaration)
    {
        ArgumentException.ThrowIfNullOrEmpty(handlerKey);
        ArgumentNullException.ThrowIfNull(handler);
        // Converted now, so the announcement is fixed at registration and a bad value fails here, not on connect.
        var wire = declaration?.ToWire(handlerKey);
        lock (gate)
        {
            if (started)
            {
                throw new InvalidOperationException("handlers must be registered before ConnectAsync");
            }

            if (wire is not null && declarations.Count >= JobDeclaration.MaxPerRunner)
            {
                throw new InvalidOperationException($"Tron takes at most {JobDeclaration.MaxPerRunner} job declarations per runner");
            }

            if (!handlers.TryAdd(handlerKey, handler))
            {
                throw new ArgumentException($"a handler for '{handlerKey}' is already registered", nameof(handlerKey));
            }

            if (wire is not null)
            {
                declarations.Add(wire);
            }
        }

        return this;
    }

    /// <summary>
    /// Connects, authenticates and announces. Throws <see cref="ConnectFailedException"/> when the first attempt cannot:
    /// <c>Unreachable</c> at the transport, <c>AuthenticationFailed</c> for a bad token, <c>AnnouncementRejected</c>
    /// when Tron refuses the announcement. These are not retried. Once connected, later losses are retried silently.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (started)
            {
                throw new InvalidOperationException("ConnectAsync was already called");
            }

            if (handlers.Count == 0)
            {
                throw new InvalidOperationException("register at least one handler before ConnectAsync");
            }

            started = true;
        }

        loopTask = Task.Run(RunLoopAsync, CancellationToken.None);
        try
        {
            await firstOutcome.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await ShutdownAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Stops taking new work, waits for in-flight handlers and for Tron to answer their reports, then closes the
    /// connection. Cancelling <paramref name="cancellationToken"/> abandons the wait: handlers are cancelled, the
    /// connection is closed and the unreported secrets stay in the store.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        stopping = true;
        try
        {
            await WaitIdle().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            handlerCts.Cancel();
            await ShutdownAsync().ConfigureAwait(false);
            throw;
        }

        await ShutdownAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Reports an accepted delivery from the secret store, for example after a restart. Returns once Tron recorded it;
    /// throws <see cref="ReportRejectedException"/> when Tron rejects it, <see cref="MissingSecretException"/> when the
    /// store has no secret.
    /// </summary>
    public async Task<ReportReceipt> ReportPendingAsync(Guid deliveryId, Outcome outcome, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!Begin(deliveryId))
        {
            throw new InvalidOperationException($"delivery {deliveryId} is already in progress");
        }

        try
        {
            return await ReportAsync(deliveryId, outcome, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End(deliveryId);
        }
    }

    /// <summary>
    /// Records <paramref name="state"/> as the run's state, so a retry of the run, on this or any other runner, gets it as
    /// <see cref="Delivery.State"/>. Each checkpoint replaces the previous state. Returns once Tron stored it; if the connection
    /// drops first it is sent again on the next one. Uses the delivery's stored secret, like a report.
    /// <para>
    /// Only the accepted delivery of a job that delivers to one runner has run state, and Tron limits its size (32 KiB by
    /// default). Tron keeps the string as given and shows it to the job's owner: never put secrets in it.
    /// </para>
    /// </summary>
    /// <param name="deliveryId">The accepted delivery whose run the state belongs to.</param>
    /// <param name="state">The new state; opaque to Tron.</param>
    /// <param name="cancellationToken">Stops waiting. A checkpoint already sent may still be recorded.</param>
    /// <exception cref="CheckpointRefusedException">Tron refused it, for the typed reason; the connection and the delivery are unaffected.</exception>
    /// <exception cref="RunStateNotSupportedException">The connected Tron predates run state.</exception>
    /// <exception cref="MissingSecretException">The store has no secret for the delivery.</exception>
    public async Task CheckpointAsync(Guid deliveryId, string state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var secret = await store.LoadAsync(deliveryId, cancellationToken).ConfigureAwait(false) ?? throw new MissingSecretException(deliveryId);
        var json = new CheckpointFrame { Type = CheckpointCommandType.Checkpoint, DeliveryId = deliveryId, Secret = secret, State = state }.ToJson();
        if (!FitsInFrame(json))
        {
            throw new CheckpointRefusedException(deliveryId, CheckpointRefusalEnum.TooLarge);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = await WaitForSessionAsync(cancellationToken).ConfigureAwait(false);
            if (session.RunStateUnsupported)
            {
                throw new RunStateNotSupportedException(deliveryId);
            }

            var sent = new StateFrame(deliveryId, IsReport: false);
            try
            {
                // Cancelling a WebSocket send aborts the connection every delivery shares, so the caller's token only ends the wait.
                await session.SendAsync(json, CancellationToken.None, sent).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsConnectionFailure(ex, cancellationToken))
            {
                await Task.WhenAny(session.Lost, Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)).ConfigureAwait(false);
                continue;
            }

            await Task.WhenAny(sent.Answer.Task, session.Lost).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!sent.Answer.Task.IsCompleted)
            {
                continue;
            }

            var answer = await sent.Answer.Task.ConfigureAwait(false);
            if (!answer.Understood)
            {
                throw new RunStateNotSupportedException(deliveryId);
            }

            if (answer.Refusal is { } reason)
            {
                throw new CheckpointRefusedException(deliveryId, reason);
            }

            return;
        }
    }

    /// <summary>The deliveries accepted and not yet reported, according to the secret store.</summary>
    public ValueTask<IReadOnlyList<Guid>> PendingDeliveriesAsync(CancellationToken cancellationToken = default) =>
        store.PendingAsync(cancellationToken);

    /// <summary>Stops immediately: running handlers are cancelled and the connection is closed.</summary>
    public async ValueTask DisposeAsync()
    {
        stopping = true;
        handlerCts.Cancel();
        await ShutdownAsync().ConfigureAwait(false);
        loopCts.Dispose();
        handlerCts.Dispose();
    }

    internal static Uri ChannelUriFor(Uri tronUrl)
    {
        var scheme = tronUrl.Scheme switch
        {
            "http" or "ws" => "ws",
            "https" or "wss" => "wss",
            var other => throw new ArgumentException($"unsupported Tron URL scheme '{other}'", nameof(tronUrl)),
        };
        var builder = new UriBuilder(tronUrl) { Scheme = scheme, Path = tronUrl.AbsolutePath.TrimEnd('/') + ProtocolVersion.ChannelAddress, Query = string.Empty, Fragment = string.Empty };
        if (builder.Uri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return builder.Uri;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string ReadSdkVersion()
    {
        var informational = typeof(RunnerClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "0.0.0";
        var metadata = informational.IndexOf('+', StringComparison.Ordinal);
        return metadata < 0 ? informational : informational[..metadata];
    }

    private async Task ShutdownAsync()
    {
        loopCts.Cancel();
        if (loopTask is not null)
        {
            await loopTask.ConfigureAwait(false);
        }
    }

    private async Task RunLoopAsync()
    {
        var token = loopCts.Token;
        Exception? terminal = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var socket = new ClientWebSocket();
                var session = new Session(socket);
                try
                {
                    await socket.ConnectAsync(channelUri, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException)
                {
                    if (!connectedOnce)
                    {
                        terminal = new ConnectFailedException(ConnectFailureEnum.Unreachable, ex);
                        return;
                    }

                    await BackOffAsync(token).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await ServeAsync(session, token).ConfigureAwait(false);
                    if (!connectedOnce)
                    {
                        terminal = new ConnectFailedException(ConnectFailureEnum.Unreachable);
                        return;
                    }
                }
                catch (ConnectFailedException ex)
                {
                    terminal = ex;
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is WebSocketException or IOException)
                {
                    if (!connectedOnce)
                    {
                        terminal = new ConnectFailedException(ConnectFailureEnum.Unreachable, ex);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Fault(ex);
                }
                finally
                {
                    Retire(session);
                    if (session.Announced)
                    {
                        connected = false;
                        // A session ended by StopAsync or DisposeAsync was not lost.
                        if (!token.IsCancellationRequested)
                        {
                            Raise(SessionLost, session.Id);
                        }
                    }

                    await CloseQuietlyAsync(socket).ConfigureAwait(false);
                }

                await BackOffAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            lock (gate)
            {
                if (terminal is null)
                {
                    currentSession.TrySetCanceled();
                }
                else
                {
                    currentSession.TrySetException(terminal);
                }
            }

            if (terminal is not null)
            {
                if (connectedOnce)
                {
                    Fault(terminal);
                }

                firstOutcome.TrySetException(terminal);
            }
            else
            {
                firstOutcome.TrySetCanceled();
            }
        }
    }

    private async Task BackOffAsync(CancellationToken token)
    {
        await Task.Delay(reconnectDelay, token).ConfigureAwait(false);
        reconnectDelay = TimeSpan.FromTicks(Math.Min(reconnectDelay.Ticks * 2, options.ReconnectMaxDelay.Ticks));
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(CloseTimeout);
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(Session session, CancellationToken token)
    {
        await session.SendAsync(new AuthenticateFrame { Type = AuthenticateFrameType.Authenticate, Token = options.Token }.ToJson(), token)
            .ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult received;
            do
            {
                received = await session.Socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                message.Write(buffer, 0, received.Count);
            }
            while (!received.EndOfMessage);

            if (received.MessageType != WebSocketMessageType.Text)
            {
                Fault(new InvalidDataException("Tron sent a binary frame"));
                continue;
            }

            await OnFrameAsync(session, Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length), token).ConfigureAwait(false);
        }
    }

    private async Task OnFrameAsync(Session session, string text, CancellationToken token)
    {
        ServerFrameKindEnum kind;
        try
        {
            kind = ServerFrameTag.FromJson(text).Type;
        }
        catch (Exception ex)
        {
            Fault(new InvalidDataException("Tron sent a frame that is not part of the protocol", ex));
            return;
        }

        switch (kind)
        {
            case ServerFrameKindEnum.Authenticated:
                session.Id = AuthenticatedFrame.FromJson(text).SessionId;
                await session.SendAsync(AnnouncementFrame(AnnouncedJobs.All), token).ConfigureAwait(false);
                break;
            case ServerFrameKindEnum.Announced:
                OnDeclarationResults(session, AnnouncedFrame.FromJson(text).Jobs);
                session.Announced = true;
                connectedOnce = true;
                reconnectDelay = options.ReconnectInitialDelay;
                connected = true;
                Publish(session);
                Raise(SessionStarted, session.Id);
                firstOutcome.TrySetResult();
                break;
            case ServerFrameKindEnum.AuthenticationFailed:
                throw new ConnectFailedException(ConnectFailureEnum.AuthenticationFailed);
            case ServerFrameKindEnum.ProtocolError:
                var reason = ProtocolErrorFrame.FromJson(text).Reason;
                // A Tron that cannot decode the announcement's jobs answers it as a malformed message, leaving the
                // connection unannounced: announce again on it with less. One without manual declarations gets the
                // scheduled declarations alone; one without declaration support, none.
                if (!session.Announced && reason == ProtocolViolationEnum.MalformedMessage && Fallback(session.Jobs) is { } fallback)
                {
                    session.Jobs = fallback;
                    await session.SendAsync(AnnouncementFrame(fallback), token).ConfigureAwait(false);
                    break;
                }

                if (session.Announced && reason == ProtocolViolationEnum.MalformedMessage && session.StateFrameNotUnderstood())
                {
                    break;
                }

                var violation = new ProtocolViolationException(reason);
                if (!connectedOnce)
                {
                    throw new ConnectFailedException(ConnectFailureEnum.AnnouncementRejected, violation);
                }

                Fault(violation);
                break;
            case ServerFrameKindEnum.Work:
                await OnWorkAsync(session, WorkFrame.FromJson(text), token).ConfigureAwait(false);
                break;
            case ServerFrameKindEnum.Accepted:
                await OnAcceptedAsync(AcceptedFrame.FromJson(text), token).ConfigureAwait(false);
                break;
            case ServerFrameKindEnum.AcceptRefused:
                var refused = AcceptRefusedFrame.FromJson(text);
                lock (gate)
                {
                    awaitingAcceptance.Remove(refused.DeliveryId);
                }

                Raise(AcceptRefused, new AcceptRefusedException(refused.DeliveryId, refused.Reason));
                End(refused.DeliveryId);
                break;
            case ServerFrameKindEnum.ReportRecorded:
                var recorded = ReportRecordedFrame.FromJson(text);
                CompleteReport(recorded.DeliveryId, waiter => waiter.TrySetResult(new ReportReceipt(recorded.DeliveryId, recorded.Late) { StateRefused = recorded.StateRefused }));
                session.ReportAnswered(recorded.DeliveryId);
                break;
            case ServerFrameKindEnum.ReportRejected:
                var rejected = ReportRejectedFrame.FromJson(text);
                CompleteReport(rejected.DeliveryId, waiter => waiter.TrySetException(new ReportRejectedException(rejected.DeliveryId, rejected.Reason)));
                session.ReportAnswered(rejected.DeliveryId);
                break;
            case ServerFrameKindEnum.CheckpointRecorded:
                OnCheckpointAnswer(session, CheckpointRecordedFrame.FromJson(text).DeliveryId, refusal: null);
                break;
            case ServerFrameKindEnum.CheckpointRefused:
                var checkpointRefused = CheckpointRefusedFrame.FromJson(text);
                OnCheckpointAnswer(session, checkpointRefused.DeliveryId, checkpointRefused.Reason);
                break;
        }
    }

    private void OnCheckpointAnswer(Session session, Guid deliveryId, CheckpointRefusalEnum? refusal)
    {
        if (!session.CheckpointAnswered(deliveryId, refusal))
        {
            Fault(new InvalidDataException($"Tron answered a checkpoint for delivery {deliveryId} that was never sent"));
        }
    }

    private void OnDeclarationResults(Session session, List<JobDeclarationResult>? results)
    {
        if (declarations.Count == 0)
        {
            return;
        }

        if (session.Jobs == AnnouncedJobs.None)
        {
            ReportDeclarationsUnsupported();
            return;
        }

        if (session.Jobs == AnnouncedJobs.Scheduled)
        {
            // Left out of the announcement Tron took: each is answered here as Tron would answer a declaration it
            // refuses, so callers and health checks see it.
            foreach (var manual in declarations.Where(IsManual))
            {
                logger.LogWarning("declared job {Name} refused: {Reason}", manual.Name, JobDeclaration.ManualNotSupportedMessage);
                Raise(JobDeclared, new JobDeclarationResult { Name = manual.Name, Outcome = new JobDeclarationOutcome { Status = Status.Refused } });
            }
        }

        if (Announced(session.Jobs).Count == 0)
        {
            return;
        }

        if (results is null)
        {
            // A Tron that reads the announcement but does not answer its jobs did not take them either.
            ReportDeclarationsUnsupported();
            return;
        }

        foreach (var result in results)
        {
            JobDeclaration.Log(logger, result);
            Raise(JobDeclared, result);
        }
    }

    private void ReportDeclarationsUnsupported()
    {
        if (!declarationsUnsupportedReported)
        {
            declarationsUnsupportedReported = true;
            logger.LogWarning(JobDeclaration.NotSupportedMessage);
        }
    }

    private static bool IsManual(Generated.JobDeclaration declaration) => declaration.Manual == true;

    /// <summary>The declarations an announcement of <paramref name="jobs"/> carries.</summary>
    private List<Generated.JobDeclaration> Announced(AnnouncedJobs jobs) => jobs switch
    {
        AnnouncedJobs.All => declarations.ToList(),
        AnnouncedJobs.Scheduled => declarations.Where(declaration => !IsManual(declaration)).ToList(),
        _ => new List<Generated.JobDeclaration>(),
    };

    /// <summary>What to announce after Tron could not decode an announcement of <paramref name="sent"/>, or <c>null</c> when nothing smaller is left.</summary>
    private AnnouncedJobs? Fallback(AnnouncedJobs sent) => sent switch
    {
        AnnouncedJobs.All when declarations.Any(IsManual) => AnnouncedJobs.Scheduled,
        AnnouncedJobs.All or AnnouncedJobs.Scheduled when Announced(sent).Count > 0 => AnnouncedJobs.None,
        _ => null,
    };

    private string AnnouncementFrame(AnnouncedJobs jobs) =>
        new AnnounceFrame
        {
            Type = AnnounceFrameType.Announce,
            Announcement = new RunnerAnnouncement
            {
                ConcurrencyCapacity = options.ConcurrencyCapacity,
                DisplayName = options.DisplayName,
                HandlerKeys = handlers.Keys.Order(StringComparer.Ordinal).ToList(),
                Jobs = Announced(jobs) is { Count: > 0 } announced ? announced : null,
                Labels = labels?.ToList(),
                ProtocolVersion = SupportedProtocolVersion,
                RunnerVersion = options.RunnerVersion,
                SdkVersion = SdkVersion,
            },
        }.ToJson();

    private async Task OnWorkAsync(Session session, WorkFrame frame, CancellationToken token)
    {
        if (stopping)
        {
            return;
        }

        if (!handlers.TryGetValue(frame.HandlerKey, out var handler))
        {
            Fault(new UnknownHandlerException(frame.DeliveryId, frame.HandlerKey));
            return;
        }

        var delivery = new Delivery(
            frame.DeliveryId,
            frame.RunId,
            frame.JobId,
            frame.JobName,
            DateTimeOffset.Parse(frame.ScheduledFor, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(frame.AcceptDeadline, CultureInfo.InvariantCulture))
        {
            Attempt = (int)(frame.Attempt ?? 1),
            State = frame.State,
        };
        if (!Begin(delivery.DeliveryId))
        {
            return;
        }

        lock (gate)
        {
            awaitingAcceptance[delivery.DeliveryId] = (delivery, handler);
        }

        await session.SendAsync(new AcceptFrame { Type = AcceptFrameType.Accept, DeliveryId = delivery.DeliveryId }.ToJson(), token)
            .ConfigureAwait(false);
    }

    private async Task OnAcceptedAsync(AcceptedFrame frame, CancellationToken token)
    {
        (Delivery Delivery, RunnerHandler Handler) awaiting;
        bool pushed;
        lock (gate)
        {
            pushed = awaitingAcceptance.Remove(frame.DeliveryId, out awaiting);
        }

        if (!pushed)
        {
            Fault(new InvalidDataException($"Tron accepted delivery {frame.DeliveryId}, which was never pushed"));
            return;
        }

        try
        {
            await store.SaveAsync(frame.DeliveryId, frame.Secret, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fault(ex);
            End(frame.DeliveryId);
            return;
        }

        Raise(DeliveryAccepted, frame.DeliveryId);
        _ = Task.Run(() => RunDeliveryAsync(awaiting.Delivery, awaiting.Handler), CancellationToken.None);
    }

    private async Task RunDeliveryAsync(Delivery delivery, RunnerHandler handler)
    {
        var token = handlerCts.Token;
        try
        {
            Outcome outcome;
            try
            {
                outcome = await handler(delivery, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                outcome = Outcome.Err($"handler failed: {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                Raise(ReportRecorded, await ReportAsync(delivery.DeliveryId, outcome, token).ConfigureAwait(false));
            }
            catch (ReportRejectedException ex)
            {
                Raise(ReportRejected, ex);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Fault(ex);
            }
        }
        finally
        {
            End(delivery.DeliveryId);
        }
    }

    private async Task<ReportReceipt> ReportAsync(Guid deliveryId, Outcome outcome, CancellationToken token)
    {
        var secret = await store.LoadAsync(deliveryId, token).ConfigureAwait(false) ?? throw new MissingSecretException(deliveryId);
        string Frame(string? state) =>
            new ReportFrame { Type = ReportFrameType.Report, DeliveryId = deliveryId, Secret = secret, Outcome = outcome.ToWire(), State = state }.ToJson();
        var withoutState = Frame(null);
        var withState = outcome.State is { } state ? Frame(state) : null;
        var stateTooLong = withState is not null && !FitsInFrame(withState);
        if (stateTooLong)
        {
            withState = null;
        }

        var stateUnsupported = false;
        var waiter = new TaskCompletionSource<ReportReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (!reportWaiters.TryAdd(deliveryId, waiter))
            {
                throw new InvalidOperationException($"a report for delivery {deliveryId} is already in flight");
            }
        }

        try
        {
            using var cancellation = token.Register(() => waiter.TrySetCanceled(token));
            while (true)
            {
                var session = await WaitForSessionAsync(token).ConfigureAwait(false);
                stateUnsupported = withState is not null && session.RunStateUnsupported;
                var sentState = withState is null || stateUnsupported ? null : new StateFrame(deliveryId, IsReport: true);
                try
                {
                    await session.SendAsync(sentState is null ? withoutState : withState!, token, sentState).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsConnectionFailure(ex, token))
                {
                    await Task.WhenAny(session.Lost, Task.Delay(TimeSpan.FromMilliseconds(100), token)).ConfigureAwait(false);
                    continue;
                }

                // The answer can only come on the connection that carried the report; if it is lost first, send again on the next.
                // A Tron that could not read the report because of its state gets it again without.
                await Task.WhenAny(waiter.Task, session.Lost, sentState?.Answer.Task ?? session.Lost).ConfigureAwait(false);
                if (waiter.Task.IsCompleted)
                {
                    break;
                }
            }

            var receipt = await waiter.Task.ConfigureAwait(false);
            if (stateTooLong)
            {
                receipt = receipt with { StateRefused = CheckpointRefusalEnum.TooLarge };
            }

            receipt = receipt with { StateNotSupported = stateUnsupported };
            if (receipt.StateRefused is { } refusal)
            {
                logger.LogWarning("the final state of delivery {DeliveryId} was not recorded: {Reason}", deliveryId, refusal);
            }
            else if (receipt.StateNotSupported)
            {
                logger.LogWarning("the final state of delivery {DeliveryId} was not recorded: run state not supported by this server", deliveryId);
            }

            await store.RemoveAsync(deliveryId, token).ConfigureAwait(false);
            return receipt;
        }
        finally
        {
            lock (gate)
            {
                reportWaiters.Remove(deliveryId);
            }
        }
    }

    private static bool FitsInFrame(string json) => Encoding.UTF8.GetByteCount(json) <= MaxFrameBytes;

    /// <summary>Whether a send failed with its connection, rather than because the caller gave up. An aborted socket cancels its sends.</summary>
    private static bool IsConnectionFailure(Exception ex, CancellationToken token) =>
        ex is WebSocketException or ObjectDisposedException or InvalidOperationException or IOException
        || (ex is OperationCanceledException && !token.IsCancellationRequested);

    private void CompleteReport(Guid deliveryId, Action<TaskCompletionSource<ReportReceipt>> complete)
    {
        TaskCompletionSource<ReportReceipt>? waiter;
        lock (gate)
        {
            reportWaiters.TryGetValue(deliveryId, out waiter);
        }

        if (waiter is not null)
        {
            complete(waiter);
        }
    }

    private void Publish(Session session)
    {
        lock (gate)
        {
            currentSession.TrySetResult(session);
        }
    }

    private void Retire(Session session)
    {
        lock (gate)
        {
            if (currentSession.Task.IsCompletedSuccessfully && currentSession.Task.Result == session)
            {
                currentSession = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        session.MarkLost();
    }

    private async Task<Session> WaitForSessionAsync(CancellationToken token)
    {
        while (true)
        {
            Task<Session> current;
            lock (gate)
            {
                current = currentSession.Task;
            }

            var session = await current.WaitAsync(token).ConfigureAwait(false);
            if (!session.Lost.IsCompleted)
            {
                return session;
            }

            await Task.Yield();
        }
    }

    private bool Begin(Guid deliveryId)
    {
        lock (gate)
        {
            if (!unanswered.Add(deliveryId))
            {
                return false;
            }

            if (unanswered.Count == 1)
            {
                idle = NewSignal();
            }

            return true;
        }
    }

    private void End(Guid deliveryId)
    {
        TaskCompletionSource? drained = null;
        lock (gate)
        {
            if (unanswered.Remove(deliveryId) && unanswered.Count == 0)
            {
                drained = idle;
            }
        }

        drained?.TrySetResult();
    }

    private Task WaitIdle()
    {
        lock (gate)
        {
            return unanswered.Count == 0 ? Task.CompletedTask : idle.Task;
        }
    }

    private void Fault(Exception exception) => Raise(Faulted, exception);

    private static void Raise<T>(Action<T>? observers, T argument)
    {
        if (observers is null)
        {
            return;
        }

        foreach (var observer in observers.GetInvocationList().Cast<Action<T>>())
        {
            try
            {
                observer(argument);
            }
            catch
            {
                // An observer's failure must not take the connection down.
            }
        }
    }

    /// <summary>Which declarations an announcement carries.</summary>
    private enum AnnouncedJobs
    {
        /// <summary>Every declaration.</summary>
        All,

        /// <summary>The cron declarations, for a Tron that cannot read a manual one.</summary>
        Scheduled,

        /// <summary>None, for a Tron without declaration support.</summary>
        None,
    }

    /// <summary>A sent frame that carries run state: a checkpoint, or a report with a final state.</summary>
    private sealed record StateFrame(Guid DeliveryId, bool IsReport)
    {
        /// <summary>Tron's answer to a checkpoint; for a report, completed only when Tron did not understand it.</summary>
        public TaskCompletionSource<StateAnswer> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>What Tron said to a <see cref="StateFrame"/>: not understood, recorded, or refused with a reason.</summary>
    private readonly record struct StateAnswer(bool Understood, CheckpointRefusalEnum? Refusal);

    private sealed class Session
    {
        private readonly SemaphoreSlim sendLock = new(1, 1);

        // In the order they were sent. Tron answers a connection's frames in order, so an answer is always the oldest one's:
        // that tells two checkpoints of one delivery apart, and names the frame an older Tron's protocol_error is about.
        private readonly Queue<StateFrame> stateFrames = new();
        private volatile bool runStateUnsupported;
        private readonly TaskCompletionSource lost = NewSignal();

        public Session(ClientWebSocket socket) => Socket = socket;

        public ClientWebSocket Socket { get; }

        public Guid Id { get; set; }

        public bool Announced { get; set; }

        // Lowered when Tron cannot read the announcement's jobs and it is sent again with fewer.
        public AnnouncedJobs Jobs { get; set; } = AnnouncedJobs.All;

        /// <summary>This connection's Tron could not decode a frame carrying run state, so none is sent on it again.</summary>
        public bool RunStateUnsupported => runStateUnsupported;

        public Task Lost => lost.Task;

        public void MarkLost() => lost.TrySetResult();

        /// <summary>Completes the oldest unanswered checkpoint; false when that is not one for this delivery.</summary>
        public bool CheckpointAnswered(Guid deliveryId, CheckpointRefusalEnum? refusal)
        {
            var frame = TakeOldest(oldest => !oldest.IsReport && oldest.DeliveryId == deliveryId);
            return frame is not null && frame.Answer.TrySetResult(new StateAnswer(Understood: true, refusal));
        }

        /// <summary>Forgets a report that carried a final state; its receipt is delivered to the report's own waiter.</summary>
        public void ReportAnswered(Guid deliveryId) => TakeOldest(oldest => oldest.IsReport && oldest.DeliveryId == deliveryId);

        /// <summary>Tron could not decode a frame; false when none carrying run state is unanswered.</summary>
        public bool StateFrameNotUnderstood()
        {
            if (TakeOldest(_ => true) is not { } frame)
            {
                return false;
            }

            runStateUnsupported = true;
            return frame.Answer.TrySetResult(new StateAnswer(Understood: false, Refusal: null));
        }

        private StateFrame? TakeOldest(Func<StateFrame, bool> expected)
        {
            lock (stateFrames)
            {
                return stateFrames.TryPeek(out var oldest) && expected(oldest) ? stateFrames.Dequeue() : null;
            }
        }

        /// <summary>Sends one frame; <paramref name="stateFrame"/> describes it when it carries run state.</summary>
        public async Task SendAsync(string json, CancellationToken token, StateFrame? stateFrame = null)
        {
            await sendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (stateFrame is not null)
                {
                    lock (stateFrames)
                    {
                        stateFrames.Enqueue(stateFrame);
                    }
                }

                await Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, token).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
        }
    }
}

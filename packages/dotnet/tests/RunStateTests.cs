using Cruma.Tron.Runner.Generated;
using Cruma.Tron.Runner.Hosting.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cruma.Tron.Runner.Tests;

/// <summary>The run's attempt and state on a delivery, checkpoints, and a report's final state, against a scripted Tron.</summary>
public sealed class RunStateTests : IAsyncLifetime
{
    private const string Key = "import";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-sdk-state-" + Guid.NewGuid().ToString("N"));
    private readonly List<Exception> faults = new();
    private readonly TaskCompletionSource<ReportReceipt> receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
    public async Task AHandlerGetsTheAttemptAndStateOfItsDelivery()
    {
        var seen = new List<(int Attempt, string? State)>();
        await using var runner = NewRunner((_, delivery, _) =>
        {
            seen.Add((delivery.Attempt, delivery.State));
            return Task.FromResult(Outcome.Ok("done"));
        });
        var session = await ConnectAsync(runner);

        // A Tron that predates run state names neither.
        await session.StartRunAsync(Key);
        Assert.Null((await session.ReceiveReportAsync()).State);
        await session.StartRunAsync(Key, attempt: 2, state: "page 4 of 9");
        await session.ReceiveReportAsync();

        Assert.Equal(new[] { (1, null), (2, "page 4 of 9") }, seen);
    }

    [Fact]
    public async Task ACheckpointCarriesTheDeliverySecretAndCompletesOnlyWhenRecorded()
    {
        Task? checkpoint = null;
        await using var runner = NewRunner(async (client, delivery, token) =>
        {
            checkpoint = client.CheckpointAsync(delivery.DeliveryId, "page 4 of 9", token);
            await checkpoint;
            return Outcome.Ok("done");
        });
        var session = await ConnectAsync(runner);
        var deliveryId = await session.StartRunAsync(Key);

        var frame = await session.ReadCheckpointAsync();
        Assert.Equal(deliveryId, frame.DeliveryId);
        Assert.Equal(MockSession.SecretFor(deliveryId), frame.Secret);
        Assert.Equal("page 4 of 9", frame.State);
        await Task.Delay(100);
        Assert.False(checkpoint!.IsCompleted);

        await session.AnswerCheckpointAsync(deliveryId);
        Assert.Equal("done", (await session.ReceiveReportAsync()).Outcome.Ok);
        Assert.True(checkpoint.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(CheckpointRefusalEnum.TooLarge)]
    [InlineData(CheckpointRefusalEnum.Superseded)]
    [InlineData(CheckpointRefusalEnum.NotSingleRunner)]
    [InlineData(CheckpointRefusalEnum.WrongSecret)]
    [InlineData(CheckpointRefusalEnum.UnknownDelivery)]
    public async Task ARefusedCheckpointIsATypedExceptionAndTheDeliveryStillReports(CheckpointRefusalEnum reason)
    {
        await using var runner = NewRunner(async (client, delivery, token) =>
        {
            var refused = await Assert.ThrowsAsync<CheckpointRefusedException>(() => client.CheckpointAsync(delivery.DeliveryId, "state", token));
            Assert.Equal(delivery.DeliveryId, refused.DeliveryId);
            return Outcome.Ok(refused.Reason.ToString());
        });
        var session = await ConnectAsync(runner);
        var deliveryId = await session.StartRunAsync(Key);
        await session.ReadCheckpointAsync();
        await session.AnswerCheckpointAsync(deliveryId, reason);

        Assert.Equal(reason.ToString(), (await session.ReceiveReportAsync()).Outcome.Ok);
        AssertKeptOneConnection();
    }

    [Fact]
    public async Task ACheckpointUnansweredWhenTheConnectionDropsIsSentAgainOnTheNext()
    {
        await using var runner = NewRunner(async (client, delivery, token) =>
        {
            await client.CheckpointAsync(delivery.DeliveryId, "page 4 of 9", token);
            return Outcome.Ok("done");
        });
        var session = await ConnectAsync(runner);
        var deliveryId = await session.StartRunAsync(Key);
        await session.ReadCheckpointAsync();
        session.Drop();

        var next = await tron.NextSessionAsync();
        Assert.Equal("page 4 of 9", (await next.ReadCheckpointAsync()).State);
        await next.AnswerCheckpointAsync(deliveryId);
        Assert.Equal("done", (await next.ReceiveReportAsync()).Outcome.Ok);
    }

    // Answers name only the delivery, so without matching them in order the second checkpoint would take the first one's.
    [Fact]
    public async Task ACancelledCheckpointKeepsTheConnectionAndItsAnswerCompletesNoOtherCheckpoint()
    {
        using var giveUp = new CancellationTokenSource();
        Task? second = null;
        await using var runner = NewRunner(async (client, delivery, token) =>
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CheckpointAsync(delivery.DeliveryId, "first", giveUp.Token));
            second = client.CheckpointAsync(delivery.DeliveryId, "second", token);
            var refused = await Assert.ThrowsAsync<CheckpointRefusedException>(() => second);
            return Outcome.Ok(refused.Reason.ToString());
        });
        var session = await ConnectAsync(runner);
        var deliveryId = await session.StartRunAsync(Key);
        Assert.Equal("first", (await session.ReadCheckpointAsync()).State);
        giveUp.Cancel();
        Assert.Equal("second", (await session.ReadCheckpointAsync()).State);

        await session.AnswerCheckpointAsync(deliveryId);
        await Task.Delay(100);
        Assert.False(second!.IsCompleted);
        await session.AnswerCheckpointAsync(deliveryId, CheckpointRefusalEnum.Superseded);

        Assert.Equal(nameof(CheckpointRefusalEnum.Superseded), (await session.ReceiveReportAsync()).Outcome.Ok);
        AssertKeptOneConnection();
    }

    [Fact]
    public async Task ATronWithoutRunStateFailsACheckpointAsNotSupportedAndIsNotAskedAgain()
    {
        await using var runner = NewRunner(async (client, delivery, token) =>
        {
            await Assert.ThrowsAsync<RunStateNotSupportedException>(() => client.CheckpointAsync(delivery.DeliveryId, "first", token));
            await Assert.ThrowsAsync<RunStateNotSupportedException>(() => client.CheckpointAsync(delivery.DeliveryId, "second", token));
            return Outcome.Ok("done");
        });
        var session = await ConnectAsync(runner);
        await session.StartRunAsync(Key);
        Assert.Equal("first", (await session.ReadCheckpointAsync()).State);
        await session.AnswerMalformedAsync();

        // The runner's next frame is the report: the second checkpoint was not sent.
        Assert.Equal("done", (await session.ReceiveReportAsync()).Outcome.Ok);
        AssertKeptOneConnection();
    }

    [Fact]
    public async Task AStateTooLongForOneFrameIsRefusedAsTooLargeWithoutBeingSent()
    {
        var tooLong = new string('x', 16 * 1024 * 1024);
        await using var runner = NewRunner(async (client, delivery, token) =>
        {
            var refused = await Assert.ThrowsAsync<CheckpointRefusedException>(() => client.CheckpointAsync(delivery.DeliveryId, tooLong, token));
            return Outcome.Ok(refused.Reason.ToString()).WithState(tooLong);
        });
        var session = await ConnectAsync(runner);
        await session.StartRunAsync(Key);

        var report = await session.ReceiveReportAsync();
        Assert.Equal(nameof(CheckpointRefusalEnum.TooLarge), report.Outcome.Ok);
        Assert.Null(report.State);
        Assert.Equal(CheckpointRefusalEnum.TooLarge, (await receipt.Task.WaitAsync(Limit)).StateRefused);
        AssertKeptOneConnection();
    }

    [Fact]
    public async Task ACheckpointWithoutAStoredSecretIsAMissingSecret()
    {
        await using var runner = NewRunner((_, _, _) => Task.FromResult(Outcome.Ok("unused")));
        await ConnectAsync(runner);
        await Assert.ThrowsAsync<MissingSecretException>(() => runner.CheckpointAsync(Guid.NewGuid(), "state"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CheckpointRefusalEnum.TooLarge)]
    public async Task AReportCarriesTheFinalStateAndItsReceiptSaysWhyItWasRefused(CheckpointRefusalEnum? refusal)
    {
        await using var runner = NewRunner((_, _, _) => Task.FromResult(Outcome.Ok("done").WithState("all 9 pages")));
        var session = await ConnectAsync(runner);
        await session.StartRunAsync(Key);

        Assert.Equal("all 9 pages", (await session.ReceiveReportAsync(stateRefused: refusal)).State);
        var recorded = await receipt.Task.WaitAsync(Limit);
        Assert.Equal(refusal, recorded.StateRefused);
        Assert.False(recorded.StateNotSupported);
    }

    [Fact]
    public async Task ATronWithoutRunStateGetsTheReportAgainWithoutItsFinalState()
    {
        await using var runner = NewRunner((_, _, _) => Task.FromResult(Outcome.Ok("done").WithState("all 9 pages")));
        var session = await ConnectAsync(runner);
        await session.StartRunAsync(Key);
        Assert.Equal("all 9 pages", (await session.ReadReportAsync()).State);
        await session.AnswerMalformedAsync();

        var report = await session.ReceiveReportAsync();
        Assert.Null(report.State);
        Assert.Equal("done", report.Outcome.Ok);
        var recorded = await receipt.Task.WaitAsync(Limit);
        Assert.True(recorded.StateNotSupported);
        Assert.Null(recorded.StateRefused);
        AssertKeptOneConnection();
    }

    private RunnerClient NewRunner(Func<RunnerClient, Delivery, CancellationToken, Task<Outcome>> handler)
    {
        var runner = new RunnerClient(new RunnerClientOptions
        {
            TronUrl = tron.Url,
            Token = "state-key",
            SecretDirectory = directory,
            Logger = NullLogger.Instance,
        });
        runner.Handle(Key, (delivery, token) => handler(runner, delivery, token));
        runner.Faulted += faults.Add;
        runner.ReportRecorded += recorded => receipt.TrySetResult(recorded);
        return runner;
    }

    private async Task<MockSession> ConnectAsync(RunnerClient runner)
    {
        await runner.ConnectAsync().WaitAsync(Limit);
        return await tron.NextSessionAsync();
    }

    private void AssertKeptOneConnection()
    {
        Assert.Equal(1, tron.Connections);
        Assert.Empty(faults);
    }
}

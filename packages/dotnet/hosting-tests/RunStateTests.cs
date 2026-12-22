using System.Text.Json;
using System.Text.Json.Serialization;
using Cruma.Tron.Runner.Generated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

/// <summary>
/// <see cref="TronJobContext.Attempt"/> and <see cref="TronJobContext.State"/>, over a scripted Tron and through
/// <see cref="TronJobInvoker"/>. The README's run-state example is the marked region at the end of this file.
/// </summary>
public sealed class RunStateTests : IAsyncLifetime
{
    private const string Job = "stateful";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "tron-hosting-state-" + Guid.NewGuid().ToString("N"));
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
    public async Task ARetryReadsTheStateAndSetAsyncWaitsForTronToRecordTheNext()
    {
        Task? recording = null;
        using var host = Build();
        host.MapTronJob(Job, TronSchedule.Manual, async (TronJobContext context, CancellationToken token) =>
        {
            var before = await context.State.GetAsync<ImportProgress>();
            recording = context.State.SetAsync(new ImportProgress(before!.LastPage + 1), token);
            await recording;
            var after = await context.State.GetAsync<ImportProgress>();
            return Outcome.Ok($"attempt {context.Attempt}: {before.LastPage} then {after!.LastPage}");
        });
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        var deliveryId = await session.StartRunAsync(Job, attempt: 2, state: JsonSerializer.Serialize(new ImportProgress(4)));

        var checkpoint = await session.ReadCheckpointAsync();
        Assert.Equal(new ImportProgress(5), JsonSerializer.Deserialize<ImportProgress>(checkpoint.State));
        Assert.Equal(deliveryId, checkpoint.DeliveryId);
        await Task.Delay(100);
        Assert.False(recording!.IsCompleted);
        await session.AnswerCheckpointAsync(deliveryId);

        Assert.Equal("attempt 2: 4 then 5", (await session.ReceiveReportAsync()).Outcome.Ok);
        await host.StopAsync();
    }

    [Fact]
    public async Task AFirstAttemptHasNoStateAndARefusedSetKeepsTheLastRecordedOne()
    {
        using var host = Build();
        host.MapTronJob(Job, TronSchedule.Manual, async (TronJobContext context, CancellationToken token) =>
        {
            Assert.Equal(1, context.Attempt);
            Assert.Null(context.State.Raw);
            Assert.Null(await context.State.GetAsync(StateJson.Default.ImportProgress));
            await context.State.SetAsync(new ImportProgress(1), StateJson.Default.ImportProgress, token);
            var refused = await Assert.ThrowsAsync<CheckpointRefusedException>(
                () => context.State.SetAsync(new ImportProgress(2), StateJson.Default.ImportProgress, token));
            var kept = await context.State.GetAsync(StateJson.Default.ImportProgress);
            return Outcome.Ok($"{refused.Reason}, kept {kept!.LastPage}");
        });
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        var deliveryId = await session.StartRunAsync(Job);
        await session.ReadCheckpointAsync();
        await session.AnswerCheckpointAsync(deliveryId);
        await session.ReadCheckpointAsync();
        await session.AnswerCheckpointAsync(deliveryId, CheckpointRefusalEnum.TooLarge);

        Assert.Equal("TooLarge, kept 1", (await session.ReceiveReportAsync()).Outcome.Ok);
        await host.StopAsync();
    }

    // The deployed Tron can be older than the package: work names no attempt or state, and a checkpoint is malformed to it.
    [Fact]
    public async Task ATronWithoutRunStateGivesAttempt1NoStateAndANotSupportedSet()
    {
        using var host = Build();
        host.MapTronJob(Job, TronSchedule.Manual, async (TronJobContext context, CancellationToken token) =>
        {
            Assert.Equal(1, context.Attempt);
            Assert.Null(context.State.Raw);
            await context.State.SetAsync(new ImportProgress(1), token);
        });
        await host.StartAsync();
        var session = await tron.NextSessionAsync();
        await session.StartRunAsync(Job);
        await session.ReadCheckpointAsync();
        await session.AnswerMalformedAsync();

        Assert.StartsWith("run state not supported by this server", (await session.ReceiveReportAsync()).Outcome.Err, StringComparison.Ordinal);
        Assert.Equal(1, tron.Connections);
        await host.StopAsync();
    }

    [Fact]
    public async Task AStateOfAnotherShapeFailsTheRunInsteadOfReadingAsNone()
    {
        using var host = Build();
        host.MapTronJob(Job, TronSchedule.Manual, async (TronJobContext context) => { await context.State.GetAsync<ImportProgress>(); });

        var outcome = await new TronJobInvoker(host).InvokeAsync(Job, new TronJobContext { State = new TronRunState("page 4 of 9") });

        Assert.False(outcome.IsOk);
    }

    [Fact]
    public async Task TheDocumentedResumeCanBeTestedWithTheInvoker()
    {
        var orders = new FakeOrderSource(pages: 3) { FailOnPage = 3 };
        using var host = TestHost.Build(
            TestHost.Config(tron.Url, directory),
            jobs => jobs.AddJob<ImportOrdersJob>(),
            services => services.AddSingleton<IOrderSource>(orders));

        // run-state-test-example:start
        var invoker = new TronJobInvoker(host);
        var state = new TronRunState();

        // The first attempt imports pages 1 and 2, then fails.
        var first = await invoker.InvokeAsync("import-orders", new TronJobContext { State = state });
        Assert.False(first.IsOk);
        Assert.Equal(new ImportProgress(2), await state.GetAsync<ImportProgress>());

        // The retry starts at page 3.
        orders.FailOnPage = null;
        var second = await invoker.InvokeAsync("import-orders", new TronJobContext { Attempt = 2, State = state });
        Assert.Equal("imported up to page 3 on attempt 2", second.Message);
        // run-state-test-example:end

        Assert.Equal(new[] { 1, 2, 3, 3 }, orders.Requested);
    }

    [Theory]
    [InlineData("run-state-example")]
    [InlineData("run-state-test-example")]
    public void TheReadmeRunStateExamplesAreTheTestedOnes(string name)
    {
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "hosting-tests")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("packages/dotnet not found above the test binary");
        }

        var readme = File.ReadAllText(Path.Combine(root, "hosting", "README.md"));
        var open = $"<!-- {name}:start -->\n```csharp\n";
        var start = readme.IndexOf(open, StringComparison.Ordinal);
        var end = readme.IndexOf($"```\n<!-- {name}:end -->", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"README.md has no {name} block");

        var source = File.ReadAllLines(Path.Combine(root, "hosting-tests", "RunStateTests.cs"));
        var from = Array.FindIndex(source, line => line.Trim() == $"// {name}:start") + 1;
        var region = source[from..Array.FindIndex(source, line => line.Trim() == $"// {name}:end")];
        var indent = region.Where(line => line.Length > 0).Min(line => line.Length - line.TrimStart().Length);
        Assert.Equal(string.Concat(region.Select(line => (line.Length == 0 ? line : line[indent..]) + "\n")), readme[(start + open.Length)..end]);
    }

    private IHost Build() => TestHost.Build(TestHost.Config(tron.Url, directory), _ => { });
}

public interface IOrderSource
{
    /// <summary>Imports one page; false when it was the last.</summary>
    Task<bool> ImportPageAsync(int page, CancellationToken cancellationToken);
}

public sealed class FakeOrderSource(int pages) : IOrderSource
{
    public int? FailOnPage { get; set; }

    public List<int> Requested { get; } = new();

    public Task<bool> ImportPageAsync(int page, CancellationToken cancellationToken)
    {
        Requested.Add(page);
        return page == FailOnPage ? throw new IOException("the order source went away") : Task.FromResult(page < pages);
    }
}

[JsonSerializable(typeof(ImportProgress))]
internal sealed partial class StateJson : JsonSerializerContext;

// run-state-example:start
public sealed record ImportProgress(int LastPage);

[TronJob("import-orders", Cron = "0 0 2 * * *", Retries = 3)]
public sealed class ImportOrdersJob(IOrderSource orders) : ITronJob
{
    public async Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken)
    {
        var progress = await context.State.GetAsync<ImportProgress>() ?? new ImportProgress(0);
        var more = true;
        while (more)
        {
            var page = progress.LastPage + 1;
            more = await orders.ImportPageAsync(page, cancellationToken);
            progress = new ImportProgress(page);
            await context.State.SetAsync(progress, cancellationToken); // returns once Tron has stored it
        }

        return Outcome.Ok($"imported up to page {progress.LastPage} on attempt {context.Attempt}");
    }
}
// run-state-example:end

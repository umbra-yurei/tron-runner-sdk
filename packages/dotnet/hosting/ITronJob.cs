namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// A job class that decides its own outcome. Mark it with <see cref="TronJobAttribute"/> and register it with
/// <see cref="TronRunnerBuilder.AddJob{TJob}"/>. A new instance is resolved from a fresh DI scope for every run, so it
/// may take scoped services (a <c>DbContext</c>) in its constructor. There is no <c>HttpContext</c> in a job.
/// An exception thrown from <see cref="RunAsync"/> reports <see cref="Outcome.Err"/> with its message.
/// </summary>
public interface ITronJob
{
    /// <summary>Runs one delivery and returns <see cref="Outcome.Ok"/> or <see cref="Outcome.Err"/>.</summary>
    /// <param name="context">The run being performed and its DI scope.</param>
    /// <param name="cancellationToken">Cancelled when the host gives up waiting for the run during shutdown.</param>
    Task<Outcome> RunAsync(TronJobContext context, CancellationToken cancellationToken);
}

/// <summary>
/// A job class whose outcome is whether it threw: finishing reports <see cref="Outcome.Ok"/>, an exception reports
/// <see cref="Outcome.Err"/> with its message. Otherwise the same as <see cref="ITronJob"/>.
/// </summary>
public interface IPlainTronJob
{
    /// <summary>Runs one delivery.</summary>
    /// <param name="context">The run being performed and its DI scope.</param>
    /// <param name="cancellationToken">Cancelled when the host gives up waiting for the run during shutdown.</param>
    Task RunAsync(TronJobContext context, CancellationToken cancellationToken);
}

/// <summary>
/// The run a job is performing. It is created by the hosting layer for each delivery; later versions may add members,
/// so construct it with an object initializer when a test needs one.
/// </summary>
public sealed class TronJobContext
{
    /// <summary>Names this delivery; its report is made against it.</summary>
    public Guid DeliveryId { get; init; }

    /// <summary>The run this delivery belongs to.</summary>
    public Guid RunId { get; init; }

    /// <summary>The job that was triggered.</summary>
    public Guid JobId { get; init; }

    /// <summary>The job's name.</summary>
    public string JobName { get; internal set; } = string.Empty;

    /// <summary>When the run was due.</summary>
    public DateTimeOffset ScheduledFor { get; init; }

    /// <summary>Which attempt of the run this is: 1 for the first, 2 for the first retry.</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>
    /// The run's typed state, shared by every attempt of the run: a retry, on this or any other runner, reads what an
    /// earlier attempt recorded. A test can seed it with <see cref="TronRunState(string?)"/> and read it after the run.
    /// </summary>
    public TronRunState State { get; init; } = new();

    /// <summary>The DI scope created for this run; it is disposed when the run ends.</summary>
    public IServiceProvider Services { get; internal set; } = EmptyServices.Instance;

    private sealed class EmptyServices : IServiceProvider
    {
        public static EmptyServices Instance { get; } = new();

        public object? GetService(Type serviceType) => null;
    }
}

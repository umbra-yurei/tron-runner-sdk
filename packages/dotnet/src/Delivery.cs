using Cruma.Tron.Runner.Generated;

namespace Cruma.Tron.Runner;

/// <summary>One run Tron pushed to this runner. It carries ids, the job's name and times, never a payload.</summary>
/// <param name="DeliveryId">Names this delivery; reports are made against it.</param>
/// <param name="RunId">The run this delivery belongs to.</param>
/// <param name="JobId">The job that was triggered.</param>
/// <param name="JobName">The job's name, as its owner set it.</param>
/// <param name="ScheduledFor">When the run was due.</param>
/// <param name="AcceptDeadline">The time by which Tron must receive the acceptance.</param>
public sealed record Delivery(
    Guid DeliveryId,
    Guid RunId,
    Guid JobId,
    string JobName,
    DateTimeOffset ScheduledFor,
    DateTimeOffset AcceptDeadline)
{
    /// <summary>Which attempt of the run this delivery is: 1 for the first, 2 for the first retry. 1 when Tron names none.</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>
    /// The run's state when this delivery was pushed, exactly as an attempt last recorded it with
    /// <see cref="RunnerClient.CheckpointAsync"/> or <see cref="Outcome.WithState"/>; <see langword="null"/> when the run has none.
    /// </summary>
    public string? State { get; init; }
}

/// <summary>Tron's acknowledgement that a report was recorded.</summary>
/// <param name="DeliveryId">The reported delivery.</param>
/// <param name="Late">True when the report arrived after the job's lateness threshold; it is still recorded.</param>
public sealed record ReportReceipt(Guid DeliveryId, bool Late)
{
    /// <summary>
    /// Why Tron did not record the report's final state (<see cref="Outcome.WithState"/>); <see langword="null"/> when it did
    /// or the report carried none. The result is recorded either way.
    /// </summary>
    public CheckpointRefusalEnum? StateRefused { get; init; }

    /// <summary>True when the report carried a final state and this Tron predates run state: the result was recorded without it.</summary>
    public bool StateNotSupported { get; init; }
}

/// <summary>A handler: runs one delivery and returns its <see cref="Outcome"/>.</summary>
/// <param name="delivery">The delivery to run. It has already been accepted and its secret persisted.</param>
/// <param name="cancellationToken">Cancelled when a graceful stop is abandoned or the client is disposed.</param>
public delegate Task<Outcome> RunnerHandler(Delivery delivery, CancellationToken cancellationToken);

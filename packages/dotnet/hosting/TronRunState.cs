using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// The state of a run, kept by Tron as JSON and shared by every attempt of the run. Use it to resume after a retry (the
/// last page imported) or to correlate with work started elsewhere (an export's id).
/// <para>
/// Only jobs that deliver to one runner have run state. Tron limits its size (32 KiB by default) and shows it to the
/// job's owner: never put secrets in it.
/// </para>
/// </summary>
public sealed class TronRunState
{
    private const string NeedsReflection = "JSON serialization of an arbitrary type uses reflection. Use the overload that takes a JsonTypeInfo<T> when trimming or compiling ahead of time.";

    private readonly Func<string, CancellationToken, Task>? record;
    private volatile string? raw;

    /// <summary>
    /// A state held in memory, starting as <paramref name="raw"/>, for running a job without Tron (see
    /// <see cref="TronJobInvoker"/>). It has none of Tron's limits.
    /// </summary>
    /// <param name="raw">The JSON recorded by an earlier attempt, or <see langword="null"/> for a run without state.</param>
    public TronRunState(string? raw = null) => this.raw = raw;

    /// <summary>The state of a delivery: <paramref name="record"/> stores each new value and completes when Tron has it.</summary>
    internal TronRunState(string? raw, Func<string, CancellationToken, Task> record)
        : this(raw) => this.record = record;

    /// <summary>The state exactly as last recorded, or <see langword="null"/> when the run has none.</summary>
    public string? Raw => raw;

    /// <summary>
    /// The last recorded state: what this attempt last set, else what an earlier attempt left. The default of
    /// <typeparamref name="T"/> when the run has none (<see cref="Raw"/> tells that from a recorded default).
    /// </summary>
    /// <exception cref="JsonException">The recorded state is not a <typeparamref name="T"/>.</exception>
    [RequiresUnreferencedCode(NeedsReflection)]
    [RequiresDynamicCode(NeedsReflection)]
    public ValueTask<T?> GetAsync<T>() => ValueTask.FromResult(raw is { } json ? JsonSerializer.Deserialize<T>(json) : default);

    /// <summary>As <see cref="GetAsync{T}()"/>, with source-generated JSON metadata: safe for trimming and native AOT.</summary>
    /// <exception cref="JsonException">The recorded state is not a <typeparamref name="T"/>.</exception>
    public ValueTask<T?> GetAsync<T>(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return ValueTask.FromResult(raw is { } json ? JsonSerializer.Deserialize(json, typeInfo) : default);
    }

    /// <summary>
    /// Replaces the run's state. Completes once Tron has stored it, so work done before it is not repeated by a retry.
    /// </summary>
    /// <param name="value">The new state.</param>
    /// <param name="cancellationToken">Stops waiting. A state already sent may still be recorded.</param>
    /// <exception cref="CheckpointRefusedException">
    /// Tron refused it, for the typed reason: too large, a job that delivers to more than one runner, or a run that has moved on to
    /// another attempt. The previous state stands and the run can still report.
    /// </exception>
    /// <exception cref="RunStateNotSupportedException">The connected Tron predates run state.</exception>
    [RequiresUnreferencedCode(NeedsReflection)]
    [RequiresDynamicCode(NeedsReflection)]
    public Task SetAsync<T>(T value, CancellationToken cancellationToken = default) =>
        RecordAsync(JsonSerializer.Serialize(value), cancellationToken);

    /// <summary>As <see cref="SetAsync{T}(T, CancellationToken)"/>, with source-generated JSON metadata: safe for trimming and native AOT.</summary>
    /// <param name="value">The new state.</param>
    /// <param name="typeInfo">The metadata of <typeparamref name="T"/> from a <c>JsonSerializerContext</c>.</param>
    /// <param name="cancellationToken">Stops waiting. A state already sent may still be recorded.</param>
    /// <exception cref="CheckpointRefusedException">Tron refused it, for the typed reason.</exception>
    /// <exception cref="RunStateNotSupportedException">The connected Tron predates run state.</exception>
    public Task SetAsync<T>(T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return RecordAsync(JsonSerializer.Serialize(value, typeInfo), cancellationToken);
    }

    private async Task RecordAsync(string json, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (record is not null)
        {
            await record(json, cancellationToken).ConfigureAwait(false);
        }

        raw = json;
    }
}

using Cruma.Tron.Runner.Generated;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// What the hosted runner last knew about its connection and its job declarations, written by
/// <see cref="TronRunnerService"/> from the <see cref="RunnerClient"/> events and read by
/// <see cref="TronRunnerHealthCheck"/>. Registered by <c>AddTronRunner</c> whether or not the runner is enabled.
/// </summary>
internal sealed class TronRunnerHealth
{
    internal const string ConnectingReason = "connecting to Tron";
    internal const string ReconnectingReason = "the connection to Tron was lost; reconnecting";
    internal const string StoppedReason = "the runner stopped";
    internal const string NoJobsReason = "no job is registered, so the runner does not connect";

    private readonly object gate = new();
    private readonly Dictionary<string, Declared> declarations = new(StringComparer.Ordinal);
    private bool connected;
    private string notConnectedReason = ConnectingReason;

    public TronRunnerHealth(bool enabled, string enabledKey, TimeProvider time)
    {
        Enabled = enabled;
        EnabledKey = enabledKey;
        Time = time;
    }

    /// <summary>Whether <c>AddTronRunner</c> registered a runner that connects (<c>Tron:Enabled</c>).</summary>
    internal bool Enabled { get; }

    /// <summary>The configuration key that disabled the runner, for the health description.</summary>
    internal string EnabledKey { get; }

    /// <summary>The clock a declaration conflict's age is measured with (the host's <see cref="TimeProvider"/>).</summary>
    internal TimeProvider Time { get; }

    internal void Connected()
    {
        lock (gate)
        {
            connected = true;
        }
    }

    /// <summary>The runner is not connected, for <paramref name="reason"/>; the reason is shown until it connects.</summary>
    internal void NotConnected(string reason)
    {
        lock (gate)
        {
            connected = false;
            notConnectedReason = reason;
        }
    }

    /// <summary>Records Tron's answer to a declaration. A conflict keeps the time it was first seen until it clears.</summary>
    internal void Record(JobDeclarationResult result)
    {
        var outcome = result.Outcome;
        lock (gate)
        {
            var since = declarations.TryGetValue(result.Name, out var previous) && previous.Status == outcome.Status
                ? previous.Since
                : Time.GetUtcNow();
            declarations[result.Name] = new Declared(result.Name, outcome.Status, outcome.Reason, since);
        }
    }

    internal Snapshot Read()
    {
        lock (gate)
        {
            return new Snapshot(connected, notConnectedReason, declarations.Values.OrderBy(d => d.Name, StringComparer.Ordinal).ToList());
        }
    }

    /// <summary>The last answer for one declared job; <see cref="Since"/> is when Tron first gave this status.</summary>
    internal sealed record Declared(string Name, Status Status, JobDeclarationRefusalEnum? Reason, DateTimeOffset Since);

    internal sealed record Snapshot(bool Connected, string NotConnectedReason, IReadOnlyList<Declared> Declarations);
}

namespace Cruma.Tron.Runner.Hosting;

/// <summary>The remainder of a Tron job's per-run filter pipeline.</summary>
/// <param name="context">The run being performed.</param>
/// <param name="cancellationToken">Cancelled when the run is abandoned.</param>
/// <returns>The job outcome.</returns>
public delegate Task<Outcome> TronJobDelegate(TronJobContext context, CancellationToken cancellationToken);

/// <summary>Wraps every run of every job registered with a Tron runner.</summary>
public interface ITronJobFilter
{
    /// <summary>
    /// Runs this filter. Call <paramref name="next"/> to continue the pipeline, or return an outcome to short-circuit it.
    /// </summary>
    Task<Outcome> InvokeAsync(TronJobContext context, TronJobDelegate next, CancellationToken cancellationToken);
}

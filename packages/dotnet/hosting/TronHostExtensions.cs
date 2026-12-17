using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>Maps delegate-based jobs onto a built Generic Host.</summary>
public static class TronHostExtensions
{
    /// <summary>Declares a delegate job with its name and cron expression.</summary>
    public static IHost MapTronJob(this IHost host, string name, string cron, Delegate handler) =>
        host.MapTronJob(new TronJobAttribute(name) { Cron = cron }, handler);

    /// <summary>
    /// Declares a delegate job with its name and schedule: <see cref="TronSchedule.Cron(string)"/>, or
    /// <see cref="TronSchedule.Manual"/> for a job that runs only when triggered.
    /// </summary>
    public static IHost MapTronJob(this IHost host, string name, TronSchedule schedule, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return host.MapTronJob(new TronJobAttribute(name) { Cron = schedule.CronExpression, Manual = schedule.IsManual }, handler);
    }

    /// <summary>Declares a delegate job using the same settings available to a <see cref="TronJobAttribute"/> class.</summary>
    public static IHost MapTronJob(this IHost host, TronJobAttribute declaration, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(handler);
        if (host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested)
        {
            throw new InvalidOperationException("Tron jobs must be mapped before the host is started");
        }

        if (string.IsNullOrWhiteSpace(declaration.Name))
        {
            throw new ArgumentException("the job name must not be empty", nameof(declaration));
        }

        var registry = host.Services.GetService<TronJobRegistry>()
            ?? throw new InvalidOperationException("MapTronJob needs services.AddTronRunner(...) to be called before the host is built");
        registry.Add(new TronJobRegistration(declaration, DelegateBinding.Create(handler)));
        return host;
    }
}

/// <summary>
/// Every job of the runner: the classes registered on <see cref="TronRunnerBuilder"/> plus the delegates mapped with
/// <see cref="TronHostExtensions.MapTronJob(IHost, TronJobAttribute, Delegate)"/>. The runner service freezes it when it
/// starts, so a job mapped later is refused instead of silently left out.
/// </summary>
internal sealed class TronJobRegistry
{
    private readonly object gate = new();
    private readonly List<TronJobRegistration> jobs;
    private bool frozen;

    public TronJobRegistry(IEnumerable<TronJobRegistration> jobs) => this.jobs = jobs.ToList();

    internal void Add(TronJobRegistration job)
    {
        lock (gate)
        {
            if (frozen)
            {
                throw new InvalidOperationException("Tron jobs must be mapped before the host is started");
            }

            jobs.Add(job);
        }
    }

    /// <summary>The jobs registered so far.</summary>
    internal IReadOnlyList<TronJobRegistration> Snapshot()
    {
        lock (gate)
        {
            return jobs.ToList();
        }
    }

    /// <summary>The final set of jobs; any later <see cref="Add"/> throws.</summary>
    internal IReadOnlyList<TronJobRegistration> Freeze()
    {
        lock (gate)
        {
            frozen = true;
            return jobs.ToList();
        }
    }
}

internal sealed class DelegateBinding
{
    private readonly Func<IServiceProvider, TronJobContext, CancellationToken, object?> invoke;
    private readonly Type returnType;
    private readonly ParameterInfo[] parameters;

    private DelegateBinding(
        Func<IServiceProvider, TronJobContext, CancellationToken, object?> invoke,
        Type returnType,
        ParameterInfo[] parameters) => (this.invoke, this.returnType, this.parameters) = (invoke, returnType, parameters);

    internal static DelegateBinding Create(Delegate handler)
    {
        var method = handler.Method;
        var parameters = method.GetParameters();
        var result = method.ReturnType;
        var services = Expression.Parameter(typeof(IServiceProvider), "services");
        var context = Expression.Parameter(typeof(TronJobContext), "context");
        var token = Expression.Parameter(typeof(CancellationToken), "token");
        var getService = typeof(IServiceProvider).GetMethod(nameof(IServiceProvider.GetService))!;
        var arguments = parameters.Select(parameter => parameter.ParameterType switch
        {
            var type when type == typeof(TronJobContext) => (Expression)context,
            var type when type == typeof(CancellationToken) => token,
            var type => Expression.Convert(Expression.Call(services, getService, Expression.Constant(type)), type),
        });
        var target = method.IsStatic ? null : Expression.Constant(handler.Target, method.DeclaringType!);
        var call = Expression.Call(target, method, arguments);
        Expression body = result == typeof(void)
            ? Expression.Block(call, Expression.Constant(null, typeof(object)))
            : Expression.Convert(call, typeof(object));
        var compiled = Expression.Lambda<Func<IServiceProvider, TronJobContext, CancellationToken, object?>>(body, services, context, token).Compile();
        return new DelegateBinding(compiled, result, parameters);
    }

    internal IEnumerable<string> Problems(IServiceProviderIsService services)
    {
        foreach (var parameter in parameters)
        {
            var type = parameter.ParameterType;
            if (type != typeof(TronJobContext) && type != typeof(CancellationToken) && !services.IsService(type))
                yield return $"parameter '{parameter.Name}' of type {type} cannot be resolved from dependency injection";
        }
        if (!SupportedReturnType(returnType))
            yield return $"delegate return type {returnType} is not supported by MapTronJob";
    }

    internal async ValueTask<Outcome> RunAsync(IServiceProvider services, TronJobContext context, CancellationToken token)
    {
        var returned = invoke(services, context, token);
        if (returnType == typeof(void)) return Outcome.Ok(TronJobRegistration.PlainJobCompletedMessage);
        if (returnType == typeof(Outcome)) return (Outcome)returned!;
        if (returnType == typeof(Task)) { await ((Task)returned!).ConfigureAwait(false); return Outcome.Ok(TronJobRegistration.PlainJobCompletedMessage); }
        if (returnType == typeof(Task<Outcome>)) return await ((Task<Outcome>)returned!).ConfigureAwait(false);
        if (returnType == typeof(ValueTask)) { await ((ValueTask)returned!).ConfigureAwait(false); return Outcome.Ok(TronJobRegistration.PlainJobCompletedMessage); }
        if (returnType == typeof(ValueTask<Outcome>)) return await ((ValueTask<Outcome>)returned!).ConfigureAwait(false);
        throw new InvalidOperationException($"delegate return type {returnType} is not supported by MapTronJob");
    }

    private static bool SupportedReturnType(Type result) =>
        result == typeof(void) || result == typeof(Outcome) || result == typeof(Task) || result == typeof(Task<Outcome>)
        || result == typeof(ValueTask) || result == typeof(ValueTask<Outcome>);
}

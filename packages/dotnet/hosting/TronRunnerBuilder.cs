using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>Registers job classes with the runner added by <see cref="TronRunnerServiceCollectionExtensions.AddTronRunner"/>.</summary>
public sealed class TronRunnerBuilder
{
    internal TronRunnerBuilder(IServiceCollection services) => Services = services;

    /// <summary>The service collection the runner is registered in.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Adds a filter around every job run. Filters are resolved from the run's DI scope and wrap jobs in registration
    /// order, so the first registered filter is the outermost.
    /// </summary>
    public TronRunnerBuilder UseJobFilter<TFilter>()
        where TFilter : class, ITronJobFilter
    {
        Services.TryAddScoped<TFilter>();
        Services.AddScoped<ITronJobFilter>(provider => provider.GetRequiredService<TFilter>());
        return this;
    }

    /// <summary>
    /// Registers <typeparamref name="TJob"/>, a class marked with <see cref="TronJobAttribute"/> that implements
    /// <see cref="ITronJob"/> or <see cref="IPlainTronJob"/>. It is registered as a scoped service and resolved once per
    /// run. Registering the same class again is ignored.
    /// </summary>
    /// <exception cref="ArgumentException">The class has no attribute or implements neither interface.</exception>
    public TronRunnerBuilder AddJob<TJob>()
        where TJob : class => AddJob(typeof(TJob));

    /// <summary>The non-generic form of <see cref="AddJob{TJob}"/>.</summary>
    /// <exception cref="ArgumentException">The type is not a concrete class with the attribute and one of the job interfaces.</exception>
    public TronRunnerBuilder AddJob(Type jobType)
    {
        Add(TronJobRegistration.For(jobType));
        return this;
    }

    /// <summary>Registers every concrete class in <typeparamref name="T"/>'s assembly that is marked with <see cref="TronJobAttribute"/>.</summary>
    public TronRunnerBuilder AddJobsFromAssemblyContaining<T>() => AddJobsFromAssembly(typeof(T).Assembly);

    /// <summary>
    /// Registers every concrete class in <paramref name="assembly"/> that is marked with <see cref="TronJobAttribute"/>.
    /// A marked class that implements neither job interface is a mistake and throws.
    /// </summary>
    /// <exception cref="ArgumentException">A marked class is not a valid job.</exception>
    public TronRunnerBuilder AddJobsFromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var marked = assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && type.IsDefined(typeof(TronJobAttribute), inherit: false))
            .OrderBy(type => type.FullName, StringComparer.Ordinal);
        foreach (var type in marked)
        {
            AddJob(type);
        }

        return this;
    }

    /// <summary>Adds a registration unless its class is already registered.</summary>
    internal void Add(TronJobRegistration registration)
    {
        var known = Services.Any(descriptor =>
            descriptor.ServiceType == typeof(TronJobRegistration)
            && descriptor.ImplementationInstance is TronJobRegistration existing
            && existing.JobType == registration.JobType);
        if (known)
        {
            return;
        }

        Services.AddSingleton(registration);
        Services.TryAddScoped(registration.JobType!);
    }
}

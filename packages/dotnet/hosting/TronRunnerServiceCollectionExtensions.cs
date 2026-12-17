using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Cruma.Tron.Runner.Hosting;

/// <summary>Adds a Tron runner to a Generic Host or ASP.NET Core app.</summary>
public static class TronRunnerServiceCollectionExtensions
{
    /// <summary>
    /// Adds a Tron runner configured from <paramref name="configuration"/> (usually
    /// <c>builder.Configuration.GetSection("Tron")</c>, see <see cref="TronRunnerOptions"/>). The options are validated
    /// when the host starts. While enabled, a hosted service connects in the background once the host has started, so it
    /// never delays the app; on shutdown it finishes and reports in-flight runs within the host's shutdown timeout.
    /// With <c>Enabled</c> set to <c>false</c> nothing that connects is registered.
    /// </summary>
    /// <returns>A builder to register job classes with.</returns>
    public static TronRunnerBuilder AddTronRunner(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<TronRunnerOptions>().Bind(configuration).ValidateOnStart();
        services.TryAddSingleton<TronJobRegistry>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TronRunnerOptions>, TronRunnerOptionsValidator>());
        var path = new TronRunnerConfigurationPath(configuration is IConfigurationSection section ? section.Path : string.Empty);
        services.TryAddSingleton(path);

        var enabled = configuration.GetValue<bool?>(nameof(TronRunnerOptions.Enabled)) ?? true;
        services.TryAddSingleton(provider => new TronRunnerHealth(
            enabled,
            path.Key(nameof(TronRunnerOptions.Enabled)),
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        if (enabled)
        {
            services.TryAddSingleton<ISecretStore>(provider =>
                new FileSecretStore(provider.GetRequiredService<IOptions<TronRunnerOptions>>().Value.SecretDirectory
                    ?? throw new InvalidOperationException("a secret directory is required without a custom secret store")));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TronRunnerService>());
        }

        return new TronRunnerBuilder(services);
    }

    /// <summary>
    /// Keeps delivery secrets in <typeparamref name="TStore"/> (a singleton; an instance registered beforehand is used
    /// as it is) instead of the default
    /// <see cref="FileSecretStore"/>; <c>SecretDirectory</c> is then not required. Use a store that survives a restart
    /// of the process, such as the app's database, when the file system does not.
    /// </summary>
    public static IServiceCollection AddTronSecretStore<TStore>(this IServiceCollection services)
        where TStore : class, ISecretStore
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<TStore>();
        services.Replace(ServiceDescriptor.Singleton<ISecretStore>(provider => provider.GetRequiredService<TStore>()));
        services.TryAddSingleton<TronCustomSecretStore>();
        return services;
    }
}

/// <summary>The configuration path the options were bound from, so validation messages name the real keys.</summary>
internal sealed record TronRunnerConfigurationPath(string Path)
{
    internal string Key(string name) => Path.Length == 0 ? name : $"{Path}:{name}";
}

/// <summary>Registered by <see cref="TronRunnerServiceCollectionExtensions.AddTronSecretStore{TStore}"/>: a store other than the file store is in use.</summary>
internal sealed class TronCustomSecretStore;

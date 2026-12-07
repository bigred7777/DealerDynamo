using DealerPlatform.Data.Integration;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// The provider adapters a host has (Plan 4 Task 6): the unkeyed <see cref="ISmsProvider"/> / <see cref="IEmailProvider"/> are the Logging
/// providers (<see cref="ProviderKind.Logging"/>, used with <see cref="ProviderConnectionContext.None"/>), and each real provider's adapter is
/// registered keyed by its <see cref="ProviderKind"/> (<see cref="MessagingProviderAdapterRegistration.AddSmsAdapter{T}"/>, <see cref="MessagingProviderAdapterRegistration.AddEmailAdapter{T}"/>; Tasks 9 and 11). The
/// resolver picks the adapter for a send, the reaper the adapter for a lookup, from the same place. Singleton.
/// </summary>
public sealed class MessagingProviderAdapters(ISmsProvider loggingSms, IEmailProvider loggingEmail, IServiceProvider services)
{
    /// <summary>The SMS adapter for <paramref name="provider"/>; the Logging provider for <see cref="ProviderKind.Logging"/>; null when none is registered.</summary>
    public ISmsProvider? Sms(ProviderKind provider) =>
        provider == ProviderKind.Logging ? loggingSms : services.GetKeyedService<ISmsProvider>(provider);

    /// <summary>The email adapter for <paramref name="provider"/>; the Logging provider for <see cref="ProviderKind.Logging"/>; null when none is registered.</summary>
    public IEmailProvider? Email(ProviderKind provider) =>
        provider == ProviderKind.Logging ? loggingEmail : services.GetKeyedService<IEmailProvider>(provider);
}

/// <summary>
/// A host misconfiguration found while resolving a send's provider (Plan 4 Task 6): an active connection's provider has no adapter on this
/// host, or a platform setting it needs is missing. Carries names only (<see cref="Provider"/>, <see cref="Setting"/>), never values. The
/// claim rolls back and the message stays Queued for a retry.
/// </summary>
public sealed class MessagingProviderConfigurationException(ProviderKind provider, string? setting, string message) : InvalidOperationException(message)
{
    public ProviderKind Provider { get; } = provider;

    /// <summary>The missing setting's name, when that is the problem; null for a missing adapter.</summary>
    public string? Setting { get; } = setting;
}

/// <summary>How a host registers a real provider's adapters (Plan 4 Tasks 9 and 11), keyed by <see cref="ProviderKind"/>.</summary>
public static class MessagingProviderAdapterRegistration
{
    /// <summary>Registers <typeparamref name="T"/> as the singleton SMS adapter of <paramref name="provider"/> (not <see cref="ProviderKind.Logging"/>).</summary>
    public static IServiceCollection AddSmsAdapter<T>(this IServiceCollection services, ProviderKind provider) where T : class, ISmsProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        if (provider == ProviderKind.Logging)
            throw new ArgumentException("The Logging provider is the unkeyed ISmsProvider.", nameof(provider));
        return services.AddKeyedSingleton<ISmsProvider, T>(provider);
    }

    /// <summary>Registers <typeparamref name="T"/> as the singleton email adapter of <paramref name="provider"/> (not <see cref="ProviderKind.Logging"/>).</summary>
    public static IServiceCollection AddEmailAdapter<T>(this IServiceCollection services, ProviderKind provider) where T : class, IEmailProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        if (provider == ProviderKind.Logging)
            throw new ArgumentException("The Logging provider is the unkeyed IEmailProvider.", nameof(provider));
        return services.AddKeyedSingleton<IEmailProvider, T>(provider);
    }
}

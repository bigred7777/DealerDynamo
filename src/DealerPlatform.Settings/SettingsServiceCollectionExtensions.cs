using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Settings;

public static class SettingsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="SettingsService"/> (singleton; needs <c>ITenantSettingsCache</c> and logging from the host) and builds
    /// <see cref="SettingsCatalog"/> now, so a secret-like or duplicate key fails the host at startup rather than at first use.
    /// </summary>
    public static IServiceCollection AddSettings(this IServiceCollection services)
    {
        _ = SettingsCatalog.All.Count;
        services.TryAddSingleton<SettingsService>();
        return services;
    }
}

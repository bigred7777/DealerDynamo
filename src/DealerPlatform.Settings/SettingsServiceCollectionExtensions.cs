using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Settings;

public static class SettingsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="SettingsService"/>, <see cref="EntitlementService"/> and <see cref="EffectiveSettings"/> (singletons; they need
    /// <c>ITenantSettingsCache</c>, a <c>Func&lt;Guid, PlatformDbContext&gt;</c> of new dp_app contexts and logging from the host; the
    /// system <see cref="TimeProvider"/> unless the host registered one) and builds <see cref="SettingsCatalog"/> now, so a secret-like or duplicate key fails the host at startup rather than at first use.
    /// </summary>
    public static IServiceCollection AddSettings(this IServiceCollection services)
    {
        _ = SettingsCatalog.All.Count;
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<EntitlementService>();
        services.TryAddSingleton<SettingsService>();
        services.TryAddSingleton<EffectiveSettings>();
        return services;
    }
}

using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Crm;

/// <summary>
/// The CRM module's registrations (ruling R7): created in Plan 3 Task 3 and extended by each later task as it builds services,
/// providers and handlers. The API host calls <see cref="AddCrm"/>, the Workers host <see cref="AddCrmWorkers"/>; the API maps the
/// endpoints with <c>MapCrmEndpoints()</c> (DealerPlatform.Api, Endpoints/Crm).
/// </summary>
public static class CrmServiceCollectionExtensions
{
    /// <summary>
    /// API side. Needs what the API host already registers: the scoped <c>PlatformDbContext</c> and <c>ITenantContext</c>,
    /// <c>ITenantSettingsCache</c> (for <see cref="RooftopClock"/>), <see cref="TimeProvider"/>, and <c>IFieldEncryptor</c> with
    /// <c>SensitiveFieldReader</c> (for <see cref="SensitiveDataService"/>).
    /// </summary>
    public static IServiceCollection AddCrm(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddCrmCore();
        services.TryAddScoped<RooftopClock>();
        // Needs IFieldEncryptor and SensitiveFieldReader (the API host's PlatformServices registers both).
        services.TryAddScoped<SensitiveDataService>();
        return services;
    }

    /// <summary>
    /// Workers side. Needs the per-message scoped <c>PlatformDbContext</c> (AddConsumerHost) and <see cref="TimeProvider"/>.
    /// <see cref="RooftopClock"/> is not registered here yet: the Workers host has no <c>ITenantSettingsCache</c> until a task that
    /// needs local time in a handler (quiet hours, reminders) adds both.
    /// </summary>
    public static IServiceCollection AddCrmWorkers(this IServiceCollection services)
    {
        services.AddCrmCore();
        return services;
    }

    private static void AddCrmCore(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<CustomerService>();
        services.TryAddScoped<CrmReadQueries>();
        // Stateless: works on the caller's PlatformDbContext inside the caller's transaction (lead processing, Task 7).
        services.TryAddSingleton<LeadRouter>();
    }
}

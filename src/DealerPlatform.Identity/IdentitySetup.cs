using DealerPlatform.Identity.PersonalData;
using DealerPlatform.Security.Encryption;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Identity;

public static class IdentitySetup
{
    /// <summary>Connection string name for the dp_identity login (<c>ConnectionStrings:Identity</c>).</summary>
    public const string ConnectionStringName = "Identity";

    /// <summary>Data Protection application name. Every API instance and the migrator use it, so they share one key ring.</summary>
    public const string ApplicationName = "DealerPlatform";

    /// <summary>
    /// Registers the account store: <see cref="AccountsDbContext"/> on <paramref name="connectionString"/> (the dp_identity login),
    /// ASP.NET Core Identity core services with <see cref="PasswordPolicy"/> and the default token providers (data-protection tokens
    /// and the authenticator/TOTP provider), personal-data protection, <see cref="InviteService"/>, and Data Protection with its key
    /// ring in <c>identity.DataProtectionKey</c>, encrypted at rest with the <see cref="IKeyEncryptionKeyProvider"/> (which the host
    /// must register). The same key ring protects sign-in cookies, so every instance shares it. The API adds
    /// <c>.AddSignInManager()</c> and its cookie schemes on the returned builder. Registers <see cref="LoggingAccountEmailSender"/>
    /// unless an <see cref="IAccountEmailSender"/> is already registered. A host that resolves <see cref="InviteService"/> must also register
    /// the people core (<c>PeopleSetup.AddPeopleDirectory</c>) and a <c>Func&lt;Guid, PlatformDbContext&gt;</c> of dealership contexts on the app
    /// login: acceptance reads the invited person through them.
    /// </summary>
    public static IdentityBuilder AddAccountStore(this IServiceCollection services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        services.AddDbContext<AccountsDbContext>(o => o.UseSqlServer(connectionString));

        services.AddDataProtection()
            .SetApplicationName(ApplicationName)
            .PersistKeysToDbContext<AccountsDbContext>();
        services.AddOptions<KeyManagementOptions>()
            .Configure<IKeyEncryptionKeyProvider>((o, kek) => o.XmlEncryptor = new KekXmlEncryptor(kek));

        // Singletons: the account context's model captures the protector (AccountsModelCacheKeyFactory keys on it).
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PersonalDataKeyRing>();
        services.AddSingleton<ILookupProtectorKeyRing>(sp => sp.GetRequiredService<PersonalDataKeyRing>());
        services.AddSingleton<ILookupProtector, PersonalDataLookupProtector>();
        services.AddSingleton<IPersonalDataProtector, DefaultPersonalDataProtector>();

        // A disabled user, suspended tenant or reset password stops a live cookie within a minute (Review Focus 3).
        services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromSeconds(60));

        services.AddScoped<InviteService>();
        services.TryAddSingleton<IAccountEmailSender, LoggingAccountEmailSender>();

        return services.AddIdentityCore<IdentityAccount>(PasswordPolicy.Configure)
            .AddUserValidator<AccountValidator>()
            .AddEntityFrameworkStores<AccountsDbContext>()
            .AddDefaultTokenProviders();
    }
}

using DealerPlatform.Data.Common;
using DealerPlatform.Identity.PersonalData;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Identity;

/// <summary>
/// The account store: ASP.NET Core Identity's user tables (no role tables: authorization lives in <c>platform</c>), the Data
/// Protection key ring, invites and personal-data keys, all in schema <c>identity</c>. Global (no RLS), reachable only by the
/// dp_identity login (<c>ConnectionStrings:Identity</c>). Its own migrations history: <c>identity.__AccountsMigrationsHistory</c>.
/// The migrator applies its migrations after <c>PlatformDbContext</c>'s (they use the <c>security</c> manifests).
/// </summary>
public class AccountsDbContext(DbContextOptions<AccountsDbContext> options)
    : IdentityUserContext<IdentityAccount, Guid>(options), IDataProtectionKeyContext
{
    public const string Schema = "identity";
    public const string MigrationsHistoryTable = "__AccountsMigrationsHistory";

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public DbSet<IdentityInvite> Invites => Set<IdentityInvite>();

    public DbSet<PersonalDataKey> PersonalDataKeys => Set<PersonalDataKey>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // Applied whoever built the options (DI, the migrator, design time), so every path uses the same history table.
        optionsBuilder.UseSqlServer(o => o.MigrationsHistoryTable(MigrationsHistoryTable, Schema));
        // The model depends on whether personal data is protected (and on the protector instance its converters capture).
        optionsBuilder.ReplaceService<IModelCacheKeyFactory, AccountsModelCacheKeyFactory>();
        // A unique violation quotes the duplicate user name or email: never let EF log it.
        EfFailureLogging.SuppressFailureEvents(optionsBuilder);
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        // Schema versions 2+ change lengths and add passkey tables. The migrations are built for version 1 (what design time
        // sees), so a different runtime version would silently diverge from the database.
        var version = StoreOptions()?.SchemaVersion;
        if (version is not null && version >= IdentitySchemaVersions.Version2)
            throw new InvalidOperationException("AccountsDbContext supports Identity schema version 1 only (IdentityOptions.Stores.SchemaVersion).");

        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);

        builder.Entity<IdentityAccount>(b =>
        {
            b.ToTable("Account");
            // Protected values ("keyId:" + ciphertext) are longer than the addresses themselves; AccountValidator caps those.
            b.Property(u => u.UserName).HasMaxLength(IdentityAccount.ProtectedColumnLength);
            b.Property(u => u.NormalizedUserName).HasMaxLength(IdentityAccount.ProtectedColumnLength);
            b.Property(u => u.Email).HasMaxLength(IdentityAccount.ProtectedColumnLength);
            b.Property(u => u.NormalizedEmail).HasMaxLength(IdentityAccount.ProtectedColumnLength);
            b.Property(u => u.PhoneNumber).HasMaxLength(IdentityAccount.ProtectedColumnLength);
            b.Property(u => u.SecurityStamp).HasMaxLength(100);
            b.Property(u => u.ConcurrencyStamp).HasMaxLength(100);
            b.Property(u => u.PasswordHash).HasMaxLength(500);
            // One account per email address, platform-wide.
            b.HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
            b.Property(u => u.CreatedAt).HasColumnType("datetime2(3)").HasConversion<UtcDateTimeConverter>();
        });
        builder.Entity<IdentityUserClaim<Guid>>(b =>
        {
            b.ToTable("AccountClaim");
            b.Property(c => c.ClaimType).HasMaxLength(256);
            b.Property(c => c.ClaimValue).HasMaxLength(1024);
        });
        builder.Entity<IdentityUserLogin<Guid>>(b =>
        {
            b.ToTable("AccountLogin");
            b.Property(l => l.LoginProvider).HasMaxLength(128);
            b.Property(l => l.ProviderKey).HasMaxLength(128);
            b.Property(l => l.ProviderDisplayName).HasMaxLength(256);
        });
        builder.Entity<IdentityUserToken<Guid>>(b =>
        {
            b.ToTable("AccountToken");
            b.Property(t => t.LoginProvider).HasMaxLength(128);
            b.Property(t => t.Name).HasMaxLength(128);
        });
        builder.Entity<DataProtectionKey>(b =>
        {
            b.ToTable("DataProtectionKey");
            b.Property(k => k.FriendlyName).HasMaxLength(256);
        });
        builder.ApplyConfiguration(new IdentityInviteConfiguration());
        builder.ApplyConfiguration(new PersonalDataKeyConfiguration());
    }

    /// <summary>The Identity store options of the application service provider, or null (design time, the migrator).</summary>
    internal StoreOptions? StoreOptions() => this.GetService<IDbContextOptions>()
        .Extensions.OfType<CoreOptionsExtension>().FirstOrDefault()?.ApplicationServiceProvider
        ?.GetService<IOptions<IdentityOptions>>()?.Value?.Stores;

    /// <summary>
    /// The protector Identity's value converters capture when personal data is protected, else null. Part of the model cache key,
    /// so a model built without protection (migrator) is never reused by a host that protects, nor one host's protector by another.
    /// </summary>
    internal IPersonalDataProtector? ModelProtector() => StoreOptions()?.ProtectPersonalData == true
        ? this.GetService<IDbContextOptions>().Extensions.OfType<CoreOptionsExtension>().First().ApplicationServiceProvider!
            .GetRequiredService<IPersonalDataProtector>()
        : null;
}

internal sealed class AccountsModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        context is AccountsDbContext accounts
            ? (context.GetType(), designTime, accounts.ModelProtector())
            : (context.GetType(), designTime, (object?)null);
}

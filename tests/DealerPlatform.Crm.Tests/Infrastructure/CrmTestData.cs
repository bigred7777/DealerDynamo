using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Data.Integration;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Settings;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Infrastructure;

public static class CrmTestData
{
    /// <summary>Unsubscribe tokens keyed like the test API host (<see cref="ApiFactory.UnsubscribeSigningKey"/>).</summary>
    public static UnsubscribeTokens Tokens() =>
        new(new UnsubscribeOptions { SigningKey = ApiFactory.UnsubscribeSigningKey, PublicBaseUrl = ApiFactory.UnsubscribePublicBaseUrl });

    /// <summary>
    /// The two-phase sender (Plan 4 Task 1) built by hand, with default <see cref="SendOptions"/> and a real <see cref="RevocationService"/>
    /// (no-op enrollment stopper unless one is given) for provider opt-outs.
    /// </summary>
    public static MessageSender Sender(
        ITenantSettingsCache settings, TimeProvider time, ISmsProvider sms, IEmailProvider email, ILoggerFactory? logs = null,
        IEnrollmentStopper? stopper = null, SendOptions? options = null)
    {
        var factory = logs ?? NullLoggerFactory.Instance;
        var revocations = new RevocationService(new CustomerService(time), settings, stopper ?? new NoOpEnrollmentStopper(), time,
            factory.CreateLogger<RevocationService>());
        return new MessageSender(settings, Resolver(settings, time, sms, email), revocations, Usage(settings), Allowance(settings),
            options ?? new SendOptions(), time, factory.CreateLogger<MessageSender>());
    }

    /// <summary>The usage meter (Plan 4 Task 7) over <paramref name="settings"/> (the rooftop zones of the periods).</summary>
    public static UsageMeter Usage(ITenantSettingsCache settings) => new(settings, NullLogger<UsageMeter>.Instance);

    /// <summary>The allowance check (Plan 4 Task 7) over <paramref name="settings"/>.</summary>
    public static AllowanceGate Allowance(ITenantSettingsCache settings) => new(Usage(settings));

    /// <summary>The two-phase system-text sender (Plan 4 Task 2) built by hand, with default <see cref="SendOptions"/>.</summary>
    public static SystemSmsSender SystemTexts(ITenantSettingsCache settings, TimeProvider time, ISmsProvider sms, SendOptions? options = null) =>
        new(Resolver(settings, time, sms, new UnusedEmail()),
            new RevocationService(new CustomerService(time), settings, new NoOpEnrollmentStopper(), time, NullLogger<RevocationService>.Instance),
            Usage(settings), options ?? new SendOptions(), time, NullLogger<SystemSmsSender>.Instance);

    /// <summary>The <see cref="EffectiveSettings"/> the gate reads, over <paramref name="settings"/> and <paramref name="time"/> (entitlements are read on the caller's context).</summary>
    public static EffectiveSettings Effective(ITenantSettingsCache settings, TimeProvider time) =>
        new(new SettingsService(settings,
            new EntitlementService(_ => throw new InvalidOperationException("The sending gate reads entitlements on the caller's context."), time),
            NullLogger<SettingsService>.Instance));

    /// <summary>
    /// The real sending gate (Plan 4 Task 6) as a Test host has it: <paramref name="sms"/> and <paramref name="email"/> are the Logging
    /// providers (used while the tenant has no connection rows), real adapters come from <paramref name="services"/> (keyed by
    /// <see cref="ProviderKind"/>). Tenants that send need <see cref="EnableMessagingAsync"/>.
    /// </summary>
    public static MessagingProviderResolver Resolver(
        ITenantSettingsCache settings, TimeProvider time, ISmsProvider sms, IEmailProvider email, MessagingProviderOptions? options = null,
        IServiceProvider? services = null, IConfiguration? configuration = null) =>
        new(Effective(settings, time), new ChannelLiveStatus(), options ?? new MessagingProviderOptions { LoggingWithoutConnection = true },
            new MessagingProviderAdapters(sms, email, services ?? new ServiceCollection().BuildServiceProvider()), configuration ?? HostConfiguration,
            NullLogger<MessagingProviderResolver>.Instance);

    /// <summary>
    /// The platform settings a test host has (as <see cref="ApiFactory"/>): Plan 4 Task 9's <c>Webhooks:PublicBaseUrl</c>, which a Twilio
    /// connection needs, and Task 11's <c>SendGrid:ParentApiKey</c> (a SendGrid connection) (<see cref="MessagingProviders.PlatformSettings"/>).
    /// </summary>
    public static IConfiguration HostConfiguration => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [MessagingProviders.WebhooksPublicBaseUrlKey] = ApiFactory.WebhooksPublicBaseUrl,
            [MessagingProviders.SendGridParentApiKeyKey] = ApiFactory.SendGridParentApiKey,
        })
        .Build();

    /// <summary>A service provider with no keyed provider adapters (only the Logging providers exist).</summary>
    public static IServiceProvider NoAdapters => new ServiceCollection().BuildServiceProvider();

    /// <summary>Since when <see cref="EnableMessagingAsync"/> grants the channels: before any test clock.</summary>
    public static readonly DateTime EntitledSince = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Opens the sending gate (Plan 4 Task 6) for <paramref name="channels"/> (default both) at <paramref name="rooftops"/>: grants the
    /// tenant-level <c>sms.included</c> / <c>email.included</c> entitlement from <see cref="EntitledSince"/>, open-ended (as an operator, on
    /// the platform login), and marks every onboarding step Done (the group's SmsBrand and EmailGroup tracks, each rooftop's SmsRooftop
    /// track), as dp_app. Idempotent. The dealer switches default to on.
    /// </summary>
    public static async Task EnableMessagingAsync(SqlServerFixture sql, Guid tenantId, Guid[] rooftops, params ContactChannel[] channels)
    {
        if (channels.Length == 0)
            channels = [ContactChannel.Sms, ContactChannel.Email];
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using (var ops = TenantScope.Create(sql, tenantId, connectionString: sql.PlatformConnectionString))
        {
            foreach (var channel in channels.Distinct())
            {
                var key = channel == ContactChannel.Sms ? EntitlementKeys.SmsIncluded : EntitlementKeys.EmailIncluded;
                var result = await entitlements.GrantAsync(ops, tenantId, null, key, "true", EntitledSince, null, "TEST-CONTRACT", "test fixture", default);
                if (result is not (EntitlementWriteResult.Ok or EntitlementWriteResult.Overlap))
                    throw new InvalidOperationException($"Granting {key} failed: {result}.");
            }
        }

        var units = new List<(OnboardingTrack Track, Guid? RooftopId)>();
        foreach (var channel in channels.Distinct())
        {
            if (channel == ContactChannel.Sms)
            {
                units.Add((OnboardingTrack.SmsBrand, null));
                units.AddRange(rooftops.Select(r => (OnboardingTrack.SmsRooftop, (Guid?)r)));
            }
            else
                units.Add((OnboardingTrack.EmailGroup, null));
        }

        await using var db = TenantScope.Create(sql, tenantId);
        var existing = await db.Set<MessagingOnboarding>().ToListAsync();
        foreach (var (track, rooftopId) in units)
        {
            foreach (var step in OnboardingSteps.For(track))
            {
                var row = existing.FirstOrDefault(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step);
                if (row is null)
                    db.Add(new MessagingOnboarding
                    {
                        TenantId = tenantId, Track = track, RooftopId = rooftopId, Step = step, Status = OnboardingStepStatus.Done, UpdatedByName = "test-fixture",
                    });
                else if (row.Status != OnboardingStepStatus.Done)
                    row.Status = OnboardingStepStatus.Done;
            }
        }

        await db.SaveChangesAsync();
    }

    /// <summary>An email provider for senders that never send email (system texts).</summary>
    private sealed class UnusedEmail : IEmailProvider
    {
        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct) =>
            throw new InvalidOperationException("System texts never send email.");
    }

    /// <summary>A <see cref="MessageService"/> over <see cref="Sender"/>; <paramref name="people"/> defaults to <see cref="NoPeople"/>.</summary>
    public static MessageService Messages(
        ITenantSettingsCache settings, TimeProvider time, ISmsProvider sms, IEmailProvider email, UnsubscribeTokens? tokens = null,
        ILoggerFactory? logs = null, PeopleDirectory? people = null) =>
        new(settings, Sender(settings, time, sms, email, logs), tokens ?? Tokens(), people ?? NoPeople, time,
            (logs ?? NullLoggerFactory.Instance).CreateLogger<MessageService>());

    /// <summary>
    /// A people directory for services built without a host whose tests have no sending user (workers): any key it would need fails the
    /// test loudly instead of being made up. Tests with a converted sender pass <c>TestPeople.Directory(sql)</c>.
    /// </summary>
    public static PeopleDirectory NoPeople { get; } = new(
        new AesGcmFieldEncryptor(new DataKeyStore(_ => throw new InvalidOperationException("This test has no people directory."), TestPeople.KekProvider())),
        new PeopleFingerprints(_ => throw new InvalidOperationException("This test has no people directory."), TestPeople.KekProvider()),
        NullLogger<PeopleDirectory>.Instance);

    /// <summary>A tenant with two rooftops (A from <see cref="TestData.SeedTenantAsync"/>, plus B).</summary>
    /// <summary>
    /// Sets <paramref name="tenantId"/>'s status through the operator procedure <c>platform.usp_SetTenantStatus</c> on the platform login, as
    /// the admin console does (Plan 5 Task 3). Closed is final: the procedure refuses any change after it.
    /// </summary>
    /// <summary>
    /// The <c>crm-leads</c> consumer over <paramref name="processor"/>, with the inbound message service it hands released held messages
    /// to (Plan 5 Task 5), built as the Workers do (no enrollment stops recorded).
    /// </summary>
    public static LeadReceivedHandler LeadReceivedHandler(LeadProcessor processor, ITenantSettingsCache settings, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var customers = new CustomerService(time);
        var stopper = new NoOpEnrollmentStopper();
        var revocations = new RevocationService(customers, settings, stopper, time, NullLogger<RevocationService>.Instance);
        var inbound = new InboundMessageService(customers, new LeadIntake(time), processor, revocations, stopper, time, NullLogger<InboundMessageService>.Instance);
        return new LeadReceivedHandler(processor, inbound, NullLogger<LeadReceivedHandler>.Instance, time);
    }

    public static async Task SetTenantStatusAsync(SqlServerFixture sql, Guid tenantId, TenantStatus status)
    {
        await using var conn = await Db.OpenAsync(sql.PlatformConnectionString, tenantId);
        await Db.ExecAsync(conn, "EXEC platform.usp_SetTenantStatus @Status = @s, @Reason = N'Test'", ("@s", status.ToString()));
    }

    public static async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync(SqlServerFixture sql, string prefix = "Crm")
    {
        var (tenantId, a) = await TestData.SeedTenantAsync(sql, prefix + " " + Guid.NewGuid().ToString("N")[..10]);
        var b = Guid.NewGuid();
        await using var db = TenantScope.Create(sql, tenantId);
        db.Add(new Rooftop { Id = b, TenantId = tenantId, Name = "Second", DealerCode = "D-" + b.ToString("N")[..8] });
        await db.SaveChangesAsync();
        return (tenantId, a, b);
    }

    /// <summary>A customer with the given (already normalised) contact points, inserted as dp_app.</summary>
    public static async Task<Guid> CustomerAsync(
        SqlServerFixture sql, Guid tenantId, string? firstName, string? lastName, string[]? emails = null, string[]? phones = null)
    {
        await using var db = TenantScope.Create(sql, tenantId);
        var customer = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = firstName, LastName = lastName };
        db.Add(customer);
        foreach (var (address, i) in (emails ?? []).Select((e, i) => (e, i)))
            db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customer.Id, Address = address, Label = ContactLabel.Home, IsPrimary = i == 0 });
        foreach (var (number, i) in (phones ?? []).Select((p, i) => (p, i)))
            db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = customer.Id, Number = number, Label = ContactLabel.Mobile, IsPrimary = i == 0 });
        await db.SaveChangesAsync();
        return customer.Id;
    }

    /// <summary>A tenant role holding <paramref name="permissions"/>, assigned to the user at each rooftop.</summary>
    public static async Task<Guid> GrantAsync(SqlServerFixture sql, Guid tenantId, Guid userId, string[] permissions, params Guid[] rooftops)
    {
        await using var db = TenantScope.Create(sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = "R " + Guid.NewGuid().ToString("N")[..10] };
        db.Add(role);
        foreach (var permissionId in await db.Set<Permission>().Where(p => permissions.Contains(p.Code)).Select(p => p.Id).ToListAsync())
            db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permissionId });
        foreach (var rooftop in rooftops)
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftop, RoleId = role.Id });
        await db.SaveChangesAsync();
        return role.Id;
    }
}

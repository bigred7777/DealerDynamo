using System.Globalization;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Settings;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Tests.Messaging.Providers;

/// <summary>
/// Plan 4 Task 6 (spec 7.2/7.7): every send resolves the dealer's provider connection, and is blocked unless the contract includes the
/// channel, the dealer's switch is on and onboarding is live (checked in that order, then the connection, the first failure reported).
/// </summary>
[Collection("platform")]
public sealed class ResolverGateTests(PlatformFixture platform)
{
    private const string Eastern = "Eastern Standard Time";
    private const string PostalAddress = "1 Main St, Springfield, IL 62701";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Tuesday 7 Jan 2031, 10:00 in New York (EST): inside the 08:00-21:00 window.</summary>
    private static readonly DateTime Daytime = new(2031, 1, 7, 15, 0, 0, DateTimeKind.Utc);

    private SqlServerFixture Sql => platform.Sql;

    // ---------------------------------------------------------------- doubles

    /// <summary>Settings: zone Eastern, the campaign footer's postal address, plus per-rooftop overrides.</summary>
    private sealed class FakeSettings(Dictionary<Guid, IReadOnlyDictionary<string, string>>? rooftops = null) : ITenantSettingsCache
    {
        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active,
                new Dictionary<string, string> { [RooftopClock.SettingKey] = Eastern, [EmailFooter.PostalAddressKey] = PostalAddress }, [],
                rooftops ?? new Dictionary<Guid, IReadOnlyDictionary<string, string>>()));

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private sealed record SmsCall(ProviderConnectionContext Connection, OutboundSms Sms);

    private sealed class RecordingSms : ISmsProvider
    {
        public List<SmsCall> Calls { get; } = [];

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add(new SmsCall(connection, sms));
            return Task.FromResult(new ProviderSendResult("sms-" + Guid.NewGuid().ToString("N")));
        }

        /// <summary>What the lookup answers (default Unknown); every lookup's connection is recorded.</summary>
        public Func<SendLookup, SendLookupResult> Lookup { get; set; } = _ => new SendLookupResult.Unknown();

        public List<ProviderConnectionContext> Lookups { get; } = [];

        public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct)
        {
            lock (Lookups)
                Lookups.Add(connection);
            return Task.FromResult(Lookup(lookup));
        }
    }

    private sealed class RecordingEmail : IEmailProvider
    {
        public int Calls;

        public Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ProviderSendResult("em-" + Guid.NewGuid().ToString("N")));
        }
    }

    // ---------------------------------------------------------------- helpers

    private static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    private sealed record Seeded(Guid TenantId, Guid A, Guid B, Guid CustomerId, Guid MessageId, string Sender);

    /// <summary>
    /// A tenant (rooftops A and B) whose rooftop A has a crm SMS number (the Plan 3 sender), a customer with a written SMS opt-in and one
    /// Queued conversational SMS to them from A. The gate is left closed: callers open what they need.
    /// </summary>
    private async Task<Seeded> SeedAsync()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Gate");
        var sender = FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", sender, "crm");
        var phone = FictionalPhone();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon", [], [phone]);
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new ContactConsent
        {
            TenantId = tenantId, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptIn,
            Source = "test", CapturedAt = Daytime.AddDays(-1), Basis = ConsentBasis.Written, EvidenceRef = "form:1",
        });
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, ContactChannel.Sms, a, null, Daytime.AddMinutes(-1), Ct);
        var message = new Message
        {
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = sender, ToAddress = phone,
            Body = "On my way", DeliveryStatus = DeliveryStatus.Queued, SentAt = Daytime.AddMinutes(-1), Purpose = MessagePurpose.Conversational,
        };
        db.Add(message);
        await db.SaveChangesAsync();
        return new Seeded(tenantId, a, b, customerId, message.Id, sender);
    }

    private async Task GrantAsync(Guid tenantId, string key, Guid? rooftopId = null, string value = "true")
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        Assert.IsType<EntitlementWriteResult.Ok>(
            await entitlements.GrantAsync(ops, tenantId, rooftopId, key, value, CrmTestData.EntitledSince, null, "TEST-CONTRACT", "test", Ct));
    }

    /// <summary>Ends every current entitlement row of <paramref name="key"/> at <paramref name="at"/> (operator kill switch).</summary>
    private async Task EndAsync(Guid tenantId, string key, DateTime at)
    {
        var entitlements = new EntitlementService(_ => throw new InvalidOperationException("unused"), TimeProvider.System);
        await using var ops = TenantScope.Create(Sql, tenantId, connectionString: Sql.PlatformConnectionString);
        var ids = await ops.Set<TenantEntitlement>().AsNoTracking().Where(e => e.Key == key && e.EffectiveTo == null).Select(e => e.Id).ToListAsync();
        Assert.NotEmpty(ids);
        foreach (var id in ids)
            Assert.IsType<EntitlementWriteResult.Ok>(await entitlements.EndAsync(ops, id, at, "contract ended", Ct));
    }

    /// <summary>A connection on <paramref name="provider"/> (tenant default, or <paramref name="rooftopId"/>'s), with an Active sender (default unless <paramref name="isDefault"/> is false) at each of <paramref name="senderRooftops"/>.</summary>
    private async Task<(Guid ConnectionId, Dictionary<Guid, string> Senders)> ConnectionAsync(
        Guid tenantId, Guid? rooftopId, ProviderKind provider, ProviderConnectionStatus status = ProviderConnectionStatus.Active, bool isDefault = true,
        params Guid[] senderRooftops)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var connection = new ProviderConnection
        {
            TenantId = tenantId, RooftopId = rooftopId, Provider = provider,
            Channel = provider == ProviderKind.SendGrid ? ProviderChannel.Email : ProviderChannel.Sms, Ownership = ConnectionOwnership.Platform,
            ConfigJson = $$"""{"label":"{{(rooftopId is null ? "tenant" : "rooftop")}}"}""", Status = status, SecretVersion = 3, SecretHint = "****",
        };
        db.Add(connection);
        var senders = new Dictionary<Guid, string>();
        foreach (var r in senderRooftops)
        {
            var address = FictionalPhone();
            senders[r] = address;
            db.Add(new ProviderSender
            {
                TenantId = tenantId, RooftopId = r, ConnectionId = connection.Id, Channel = connection.Channel, Address = address, IsDefault = isDefault,
                Status = ProviderSenderStatus.Active,
            });
        }

        await db.SaveChangesAsync();
        return (connection.Id, senders);
    }

    private MessagingProviderResolver Resolver(
        ITenantSettingsCache settings, ISmsProvider sms, IEmailProvider? email = null, MessagingProviderOptions? options = null, IServiceProvider? services = null,
        TimeProvider? time = null) =>
        CrmTestData.Resolver(settings, time ?? new FixedTime(Daytime), sms, email ?? new RecordingEmail(), options, services);

    private async Task<ProviderResolution> ResolveAsync(MessagingProviderResolver resolver, Guid tenantId, Guid rooftopId, ContactChannel channel = ContactChannel.Sms)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await resolver.ResolveAsync(db, tenantId, rooftopId, channel, Ct);
    }

    private static string Blocked(ProviderResolution resolution) => Assert.IsType<ProviderResolution.Blocked>(resolution).Reason;

    private static MessageSender Sender(MessagingProviderResolver resolver, ITenantSettingsCache settings)
    {
        var time = new FixedTime(Daytime);
        var revocations = new RevocationService(new DealerPlatform.Crm.Contacts.CustomerService(time), settings, new NoOpEnrollmentStopper(), time,
            NullLogger<RevocationService>.Instance);
        return new MessageSender(settings, resolver, revocations, CrmTestData.Usage(settings), CrmTestData.Allowance(settings), new SendOptions(), time, NullLogger<MessageSender>.Instance);
    }

    private async Task<SendOutcome> SendAsync(Seeded s, MessagingProviderResolver resolver, ITenantSettingsCache settings)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        return await Sender(resolver, settings).SendAsync(db, s.MessageId, Ct);
    }

    private async Task<(Message Message, List<string> Notes)> MessageAsync(Seeded s)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var message = await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == s.MessageId);
        var notes = await db.Set<Activity>().AsNoTracking()
            .Where(a => a.CustomerId == s.CustomerId && a.Outcome == MessageService.FailedOutcome).Select(a => a.Body!).ToListAsync();
        return (message, notes);
    }

    private async Task AssertFailedAsync(Seeded s, string reason)
    {
        var (message, notes) = await MessageAsync(s);
        Assert.Equal(DeliveryStatus.Failed, message.DeliveryStatus);
        Assert.Equal(0, message.SendAttempt);
        Assert.Equal($"Sms message {s.MessageId} was not sent: {reason}.", Assert.Single(notes));
    }

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Not_entitled_blocks_send()
    {
        var s = await SeedAsync();
        // Live and switched on, but the contract does not include SMS (email alone is granted).
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A], ContactChannel.Email);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            foreach (var step in OnboardingSteps.For(OnboardingTrack.SmsBrand))
                db.Add(new MessagingOnboarding { TenantId = s.TenantId, Track = OnboardingTrack.SmsBrand, Step = step, Status = OnboardingStepStatus.Done, UpdatedByName = "t" });
            foreach (var step in OnboardingSteps.For(OnboardingTrack.SmsRooftop))
                db.Add(new MessagingOnboarding { TenantId = s.TenantId, Track = OnboardingTrack.SmsRooftop, RooftopId = s.A, Step = step, Status = OnboardingStepStatus.Done, UpdatedByName = "t" });
            await db.SaveChangesAsync();
        }

        var settings = new FakeSettings();
        var sms = new RecordingSms();
        var resolver = Resolver(settings, sms);
        Assert.Equal(SendGateReasons.ChannelNotEntitled, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        // Email is in the contract: its gate passes the entitlement and the switch (and stops at the missing crm email sender).
        Assert.Equal(SendGateReasons.NoConnection, Blocked(await ResolveAsync(resolver, s.TenantId, s.A, ContactChannel.Email)));

        Assert.Equal(SendOutcome.Failed, await SendAsync(s, resolver, settings));
        Assert.Empty(sms.Calls);
        await AssertFailedAsync(s, SendGateReasons.ChannelNotEntitled);

        // A rooftop-level "false" overrides a tenant grant (entitlement resolution), and the gate follows it.
        var t = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, t.TenantId, [t.A, t.B]);
        await GrantAsync(t.TenantId, EntitlementKeys.SmsIncluded, t.A, "false");
        Assert.Equal(SendGateReasons.ChannelNotEntitled, Blocked(await ResolveAsync(resolver, t.TenantId, t.A)));
    }

    [Fact]
    public async Task Dealer_switch_off_blocks_send()
    {
        var s = await SeedAsync();
        var off = new FakeSettings(new() { [s.A] = new Dictionary<string, string> { [SettingKeys.SmsEnabled] = "false" } });
        var sms = new RecordingSms();
        var resolver = Resolver(off, sms);

        // Not entitled and switched off: the entitlement is checked first.
        Assert.Equal(SendGateReasons.ChannelNotEntitled, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));

        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A, s.B]);
        Assert.Equal(SendGateReasons.ChannelDisabled, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        Assert.Equal(SendOutcome.Failed, await SendAsync(s, resolver, off));
        Assert.Empty(sms.Calls);
        await AssertFailedAsync(s, SendGateReasons.ChannelDisabled);

        // The switch is per rooftop: B (no override, default on) is open as far as the switch goes (it has no crm number: no-connection).
        Assert.Equal(SendGateReasons.NoConnection, Blocked(await ResolveAsync(resolver, s.TenantId, s.B)));
    }

    [Fact]
    public async Task Not_live_blocks_send()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        // One step of the group's brand track is no longer Done (ruling R8: every step of every relevant track).
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var step = await db.Set<MessagingOnboarding>().SingleAsync(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == null
                && o.Step == OnboardingSteps.For(OnboardingTrack.SmsBrand)[1]);
            step.Status = OnboardingStepStatus.ActionRequired;
            await db.SaveChangesAsync();
        }

        var settings = new FakeSettings();
        var sms = new RecordingSms();
        var resolver = Resolver(settings, sms);
        Assert.Equal(SendGateReasons.ChannelNotLive, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        // A rooftop with no number track at all is not live either, but its missing sender is reported first (connection before liveness).
        Assert.Equal(SendGateReasons.NoConnection, Blocked(await ResolveAsync(resolver, s.TenantId, s.B)));

        Assert.Equal(SendOutcome.Failed, await SendAsync(s, resolver, settings));
        Assert.Empty(sms.Calls);
        await AssertFailedAsync(s, SendGateReasons.ChannelNotLive);

        // Live again: the gate opens and the Plan 3 sender is used on the Logging provider.
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        var ready = Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.A));
        Assert.Same(sms, ready.Sms);
        Assert.Null(ready.Email);
        Assert.Equal(ProviderConnectionContext.None, ready.Connection);
        Assert.Equal(s.Sender, ready.FromAddress);
    }

    [Fact]
    public async Task Rooftop_connection_overrides_tenant()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A, s.B]);
        var (tenantConnection, tenantSenders) = await ConnectionAsync(s.TenantId, null, ProviderKind.Twilio, senderRooftops: [s.A, s.B]);
        // At most one default sender per rooftop and channel: the rooftop connection's sender at A is not the default, yet it is used at A.
        var (rooftopConnection, rooftopSenders) = await ConnectionAsync(s.TenantId, s.A, ProviderKind.Twilio, isDefault: false, senderRooftops: [s.A]);
        // A Draft rooftop connection at B does not override the tenant's.
        await ConnectionAsync(s.TenantId, s.B, ProviderKind.Twilio, ProviderConnectionStatus.Draft, false, s.B);

        var logging = new RecordingSms();
        var twilio = new RecordingSms();
        var services = new ServiceCollection().AddKeyedSingleton<ISmsProvider>(ProviderKind.Twilio, twilio).BuildServiceProvider();
        var settings = new FakeSettings();
        var production = new MessagingProviderOptions { ForceLogging = false, LoggingWithoutConnection = false };
        var resolver = Resolver(settings, logging, options: production, services: services);

        var atA = Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.A));
        Assert.Same(twilio, atA.Sms);
        Assert.Equal(rooftopConnection, atA.Connection.ConnectionId);
        Assert.Equal(s.TenantId, atA.Connection.TenantId);
        Assert.Equal(ProviderKind.Twilio, atA.Connection.Provider);
        Assert.Equal(3, atA.Connection.SecretVersion);
        Assert.Equal("rooftop", atA.Connection.Config.GetProperty("label").GetString());
        // The sender on the resolved connection, not the tenant connection's sender at the same rooftop.
        Assert.Equal(rooftopSenders[s.A], atA.FromAddress);

        var atB = Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.B));
        Assert.Equal(tenantConnection, atB.Connection.ConnectionId);
        Assert.Equal("tenant", atB.Connection.Config.GetProperty("label").GetString());
        Assert.Equal(tenantSenders[s.B], atB.FromAddress);

        // The send goes to the rooftop connection's adapter, on that connection, from its sender; FromAddress is updated for the reaper.
        Assert.Equal(SendOutcome.Sent, await SendAsync(s, resolver, settings));
        Assert.Empty(logging.Calls);
        var call = Assert.Single(twilio.Calls);
        Assert.Equal(rooftopConnection, call.Connection.ConnectionId);
        Assert.Equal(rooftopSenders[s.A], call.Sms.From);
        Assert.Equal(rooftopSenders[s.A], (await MessageAsync(s)).Message.FromAddress);

        // No Active sender on a real connection → no-connection; no Active connection while rows exist → no-connection (even in Test).
        var u = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, u.TenantId, [u.A]);
        await ConnectionAsync(u.TenantId, null, ProviderKind.Twilio);
        Assert.Equal(SendGateReasons.NoConnection, Blocked(await ResolveAsync(resolver, u.TenantId, u.A)));
        var v = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, v.TenantId, [v.A]);
        await ConnectionAsync(v.TenantId, null, ProviderKind.Twilio, ProviderConnectionStatus.Disabled, true, v.A);
        Assert.Equal(SendGateReasons.NoConnection, Blocked(await ResolveAsync(Resolver(settings, logging, services: services), v.TenantId, v.A)));

        // Final fix wave (T7): rooftop A's own connection goes AuthFailed: A is blocked with connection-auth-failed, never sent under the
        // group's connection; B (no connection of its own in use) keeps the tenant's.
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.TenantId))
            await Db.ExecAsync(admin, "UPDATE integration.ProviderConnection SET Status = N'AuthFailed' WHERE Id = @c", ("@c", rooftopConnection));
        Assert.Equal(SendGateReasons.ConnectionAuthFailed, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        Assert.Equal(tenantConnection, Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.B)).Connection.ConnectionId);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, s.TenantId))
            await Db.ExecAsync(admin, "UPDATE integration.ProviderConnection SET Status = N'Disabled' WHERE Id = @c", ("@c", rooftopConnection));
        // Disabled: back on the group's connection (it has a sender at A).
        Assert.Equal(tenantConnection, Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.A)).Connection.ConnectionId);

        // Production with no connection rows at all: no-connection (never the Logging fallback); Development/Test: the Logging provider.
        var w = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, w.TenantId, [w.A]);
        Assert.Equal(SendGateReasons.NoConnection, Blocked(await ResolveAsync(resolver, w.TenantId, w.A)));
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(Resolver(settings, logging), w.TenantId, w.A));

        // An active connection whose provider has no adapter on this host is a misconfiguration: it throws (the claim rolls back).
        var noAdapter = Resolver(settings, logging, options: production);
        Assert.Equal(ProviderKind.Twilio, (await Assert.ThrowsAsync<MessagingProviderConfigurationException>(() => ResolveAsync(noAdapter, s.TenantId, s.A))).Provider);
    }

    [Fact]
    public async Task Force_logging_routes_to_stub()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        var (_, senders) = await ConnectionAsync(s.TenantId, null, ProviderKind.Twilio, senderRooftops: [s.A]);
        var logging = new RecordingSms();
        var twilio = new RecordingSms();
        var services = new ServiceCollection().AddKeyedSingleton<ISmsProvider>(ProviderKind.Twilio, twilio).BuildServiceProvider();
        var settings = new FakeSettings();
        var resolver = Resolver(settings, logging, options: new MessagingProviderOptions { ForceLogging = true }, services: services);

        var ready = Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.A));
        Assert.Same(logging, ready.Sms);
        Assert.Equal(ProviderConnectionContext.None, ready.Connection);
        Assert.Equal(senders[s.A], ready.FromAddress);

        Assert.Equal(SendOutcome.Sent, await SendAsync(s, resolver, settings));
        Assert.Empty(twilio.Calls);
        Assert.Equal(ProviderConnectionContext.None, Assert.Single(logging.Calls).Connection);

        // The kill switch does not open the gate.
        var t = await SeedAsync();
        Assert.Equal(SendGateReasons.ChannelNotEntitled, Blocked(await ResolveAsync(resolver, t.TenantId, t.A)));

        // Configuration: Development defaults it on, every other environment off; an explicit value wins; a non-boolean stops the host.
        static IConfiguration Config(string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : [new KeyValuePair<string, string?>(MessagingProviderOptions.ForceLoggingKey, value)]).Build();
        Assert.True(MessagingProviderOptions.From(Config(null), new Env("Development")).ForceLogging);
        Assert.False(MessagingProviderOptions.From(Config(null), new Env("Production")).ForceLogging);
        Assert.False(MessagingProviderOptions.From(Config(null), new Env("Test")).ForceLogging);
        Assert.False(MessagingProviderOptions.From(Config(null), null).ForceLogging);
        Assert.False(MessagingProviderOptions.From(Config("false"), new Env("Development")).ForceLogging);
        Assert.True(MessagingProviderOptions.From(Config("true"), new Env("Production")).ForceLogging);
        Assert.True(MessagingProviderOptions.From(Config(null), new Env("Test")).LoggingWithoutConnection);
        Assert.False(MessagingProviderOptions.From(Config(null), new Env("Production")).LoggingWithoutConnection);
        Assert.False(MessagingProviderOptions.From(Config(null), null).LoggingWithoutConnection);
        var bad = Assert.Throws<InvalidOperationException>(() => MessagingProviders.Validate(Config("yes-please")));
        Assert.Contains(MessagingProviderOptions.ForceLoggingKey, bad.Message);
        Assert.DoesNotContain("yes-please", bad.Message);

        // Startup validation no longer refuses the real providers; an unknown name is still refused without echoing it.
        MessagingProviders.Validate(new ConfigurationBuilder().AddInMemoryCollection(
            [new(MessagingProviders.SmsProviderKey, "Twilio"), new(MessagingProviders.EmailProviderKey, "sendgrid")]).Build());
        var unknown = Assert.Throws<InvalidOperationException>(() => MessagingProviders.Validate(new ConfigurationBuilder().AddInMemoryCollection(
            [new(MessagingProviders.SmsProviderKey, "AC-not-a-provider")]).Build()));
        Assert.DoesNotContain("AC-not-a-provider", unknown.Message);
    }

    private sealed class Env(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    [Fact]
    public async Task Gate_closes_mid_campaign()
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "GateCamp");
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a], ContactChannel.Email);
        Guid campaignId;
        var customers = new List<Guid>();
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var template = new MessageTemplate
            {
                TenantId = tenantId, Name = "Spring email", Channel = ContactChannel.Email, Subject = "Spring deals", Body = "<p>Hi {{customer.firstName}}</p>",
            };
            db.Add(template);
            var campaign = new Campaign
            {
                TenantId = tenantId, RooftopId = a, Name = "Spring", Type = CampaignType.EquityMining, Status = CampaignStatus.Sending,
                MessageTemplateId = template.Id, AudienceAllRooftops = true, SegmentDefinitionJson = "{}",
            };
            db.Add(campaign);
            for (var i = 0; i < 4; i++)
            {
                var customer = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = "F" + i, LastName = "L" + i };
                db.Add(customer);
                db.Add(new CustomerEmail
                {
                    TenantId = tenantId, CustomerId = customer.Id, Address = $"c{i}-{Guid.NewGuid():N}@customer.example", Label = ContactLabel.Home, IsPrimary = true,
                });
                db.Add(new CampaignAudience { TenantId = tenantId, CampaignId = campaign.Id, CustomerId = customer.Id });
                customers.Add(customer.Id);
            }

            await db.SaveChangesAsync();
            campaignId = campaign.Id;
        }

        var settings = new FakeSettings();
        var email = new RecordingEmail();
        // A one-tick budget: each run handles exactly one recipient, so the campaign takes several batches.
        var options = new CampaignSendOptions { BatchTimeBudget = TimeSpan.FromTicks(1) };

        async Task RunAsync()
        {
            var time = new FixedTime(Daytime);
            var resolver = Resolver(settings, new RecordingSms(), email, time: time);
            var messages = new MessageService(settings, Sender(resolver, settings), CrmTestData.Tokens(), time, NullLogger<MessageService>.Instance);
            var handler = new CampaignSendJobHandler(messages, resolver, CrmTestData.Allowance(settings), CrmTestData.Tokens(), settings, time, options, NullLogger<CampaignSendJobHandler>.Instance);
            await using var db = TenantScope.Create(Sql, tenantId);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, handler.Kind, campaignId, 1, Guid.NewGuid()), db, Ct);
            await db.SaveChangesAsync(Ct);
            await tx.CommitAsync(Ct);
        }

        async Task<List<CampaignSend>> SendsAsync()
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            return await db.Set<CampaignSend>().AsNoTracking().Where(x => x.CampaignId == campaignId).ToListAsync();
        }

        await RunAsync();
        var first = Assert.Single(await SendsAsync());
        Assert.Equal(CampaignSendStatus.Sent, first.Status);

        // The contract ends between two batches (as of the app clock). User decision Q1: the campaign pauses. Nobody is skipped, it stays
        // Sending and the job comes back in GateRecheckDelay; the remaining recipients are sent when the gate reopens (CampaignGatePauseTests).
        await EndAsync(tenantId, EntitlementKeys.EmailIncluded, Daytime.AddHours(-1));
        await RunAsync();

        Assert.Equal(first.Id, Assert.Single(await SendsAsync()).Id);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.Equal(1, await db.Set<Message>().CountAsync(m => m.Direction == Direction.Outbound));
            var campaign = await db.Set<Campaign>().AsNoTracking().SingleAsync(c => c.Id == campaignId);
            Assert.Equal(CampaignStatus.Sending, campaign.Status);
            Assert.Equal(Daytime, campaign.GateBlockedSince);
        }

        var due = (await Db.QueryAsync(Sql.AdminConnectionString,
                "SELECT DueAt FROM platform.ScheduledJob WHERE TenantId = @t AND Kind = @k AND RefId = @r AND CompletedAt IS NULL",
                ("@t", tenantId), ("@k", CrmEvents.CampaignSendJob), ("@r", campaignId)))
            .Select(r => (DateTime)r[0]!).ToList();
        Assert.Equal([Daytime + options.GateRecheckDelay], due);
    }

    // ---------------------------------------------------------------- fix round 1

    private sealed record SystemSeeded(Guid TenantId, Guid A, string OurNumber, string Phone, Guid ConsentId);

    /// <summary>A tenant whose rooftop A has a crm SMS number (gate open for SMS) and a phone that just opted out.</summary>
    private async Task<SystemSeeded> SeedOptOutAsync(bool enable = true)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "GateSys");
        if (enable)
            await CrmTestData.EnableMessagingAsync(Sql, tenantId, [a], ContactChannel.Sms);
        var ours = FictionalPhone();
        await Routing.AssignInboundAddressAsync(Sql, tenantId, a, "Sms", ours, "crm");
        var phone = FictionalPhone();
        await using var db = TenantScope.Create(Sql, tenantId);
        var optOut = new ContactConsent
        {
            TenantId = tenantId, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptOut, Source = "sms-keyword",
            CapturedAt = Daytime.AddMinutes(-1), Basis = ConsentBasis.InboundInitiated, EvidenceRef = "sms:SMstop1",
        };
        db.Add(optOut);
        await db.SaveChangesAsync();
        return new SystemSeeded(tenantId, a, ours, phone, optOut.Id);
    }

    private async Task<Guid> HelpRowAsync(SystemSeeded s)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        var help = new SystemSmsRequest
        {
            TenantId = s.TenantId, RooftopId = s.A, To = s.Phone, Kind = SystemSmsKinds.Help, ProviderMessageId = "SMhelp" + Guid.NewGuid().ToString("N"),
        };
        db.Add(help);
        await db.SaveChangesAsync();
        return help.Id;
    }

    private static SystemSmsSender SystemTexts(MessagingProviderResolver resolver, ITenantSettingsCache settings, ILoggerFactory? logs = null)
    {
        var time = new FixedTime(Daytime);
        return new SystemSmsSender(resolver,
            new RevocationService(new DealerPlatform.Crm.Contacts.CustomerService(time), settings, new NoOpEnrollmentStopper(), time, NullLogger<RevocationService>.Instance),
            CrmTestData.Usage(settings), new SendOptions(), time, (logs ?? NullLoggerFactory.Instance).CreateLogger<SystemSmsSender>());
    }

    private async Task<SendOutcome> SystemSendAsync(SystemSeeded s, SystemSmsSender sender, SystemSmsRequestedEvent request)
    {
        await using var db = TenantScope.Create(Sql, s.TenantId);
        return await sender.SendAsync(db, request, Ct);
    }

    private async Task<List<SystemSmsRequest>> SystemRowsAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<SystemSmsRequest>().AsNoTracking().ToListAsync();
    }

    /// <summary>I1 (spec 7.9: a compliance floor): STOP confirmations and HELP replies ignore the dealer's switch, but not the contract, the connection or liveness.</summary>
    [Fact]
    public async Task System_texts_bypass_dealer_switch_but_not_entitlement()
    {
        var s = await SeedOptOutAsync();
        var off = new FakeSettings(new() { [s.A] = new Dictionary<string, string> { [SettingKeys.SmsEnabled] = "false" } });
        var sms = new RecordingSms();
        var resolver = Resolver(off, sms);
        Assert.Equal(SendGateReasons.ChannelDisabled, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.IsType<ProviderResolution.Ready>(await resolver.ResolveAsync(db, s.TenantId, s.A, ContactChannel.Sms, systemText: true, Ct));

        var sender = SystemTexts(resolver, off);
        Assert.Equal(SendOutcome.Sent, await SystemSendAsync(s, sender,
            new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, s.A, ConsentId: s.ConsentId)));
        var helpId = await HelpRowAsync(s);
        Assert.Equal(SendOutcome.Sent, await SystemSendAsync(s, sender,
            new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.Help, s.A, SystemSmsRequestId: helpId)));
        Assert.Equal(2, sms.Calls.Count);
        Assert.All(sms.Calls, c => Assert.Equal(s.OurNumber, c.Sms.From));
        var rows = await SystemRowsAsync(s.TenantId);
        Assert.All(rows, r => Assert.Equal((true, (DateTime?)null, (Guid?)null), (r.SentAt is not null, r.FailedAt, r.ConnectionId)));

        // The contract ends: the system text is blocked, the provider never called, and only the request id is logged.
        var t = await SeedOptOutAsync();
        await EndAsync(t.TenantId, EntitlementKeys.SmsIncluded, Daytime.AddHours(-1));
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var blockedSms = new RecordingSms();
        var requestId = Guid.NewGuid();
        Assert.Equal(SendOutcome.Skipped, await SystemSendAsync(t, SystemTexts(Resolver(off, blockedSms), off, factory),
            new SystemSmsRequestedEvent(requestId, SystemSmsKinds.OptOutConfirmation, t.A, ConsentId: t.ConsentId)));
        Assert.Empty(blockedSms.Calls);
        var row = Assert.Single(await SystemRowsAsync(t.TenantId));
        Assert.Equal((false, SendGateReasons.ChannelNotEntitled, 0), (row.FailedAt is null, row.FailureReason, row.SendAttempt));
        var entry = Assert.Single(logs.Entries, e => e.Message.Contains(SendGateReasons.ChannelNotEntitled, StringComparison.Ordinal));
        Assert.Equal(requestId, entry.Values.Single(v => v.Key == "RequestId").Value);
        Assert.DoesNotContain(logs.Entries, e => e.AllText.Contains(t.Phone, StringComparison.Ordinal) || e.AllText.Contains(t.OurNumber, StringComparison.Ordinal));

        // No sender number (no crm InboundAddress, no ProviderSender): the request fails with no-connection, nothing is sent.
        var (u, ua, _) = await CrmTestData.TenantAsync(Sql, "GateSysNo");
        await CrmTestData.EnableMessagingAsync(Sql, u, [ua], ContactChannel.Sms);
        var phone = FictionalPhone();
        Guid consentId;
        await using (var db = TenantScope.Create(Sql, u))
        {
            var optOut = new ContactConsent
            {
                TenantId = u, Channel = ContactChannel.Sms, ContactPoint = phone, Status = ConsentStatus.OptOut, Source = "sms-keyword",
                CapturedAt = Daytime.AddMinutes(-1), Basis = ConsentBasis.InboundInitiated, EvidenceRef = "sms:SMstop2",
            };
            db.Add(optOut);
            await db.SaveChangesAsync();
            consentId = optOut.Id;
        }

        var noSenderSms = new RecordingSms();
        var noSender = new SystemSeeded(u, ua, "", phone, consentId);
        Assert.Equal(SendOutcome.Skipped, await SystemSendAsync(noSender, SystemTexts(Resolver(off, noSenderSms), off),
            new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, ua, ConsentId: consentId)));
        Assert.Empty(noSenderSms.Calls);
        Assert.Equal(SendGateReasons.NoConnection, Assert.Single(await SystemRowsAsync(u)).FailureReason);
    }

    private SendReaperJobHandler Reaper(MessagingProviderResolver resolver, ITenantSettingsCache settings, ISmsProvider loggingSms, IServiceProvider services, DateTime now)
    {
        var time = new FixedTime(now);
        var revocations = new RevocationService(new DealerPlatform.Crm.Contacts.CustomerService(time), settings, new NoOpEnrollmentStopper(), time,
            NullLogger<RevocationService>.Instance);
        var messages = new MessageSender(settings, resolver, revocations, CrmTestData.Usage(settings), CrmTestData.Allowance(settings), new SendOptions(), time, NullLogger<MessageSender>.Instance);
        return new SendReaperJobHandler(messages, SystemTexts(resolver, settings), new MessagingProviderAdapters(loggingSms, new RecordingEmail(), services),
            new SendOptions(), time, NullLogger<SendReaperJobHandler>.Instance);
    }

    private async Task ReapAsync(Guid tenantId, Guid refId, SendReaperJobHandler handler)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        await handler.HandleAsync(new ScheduledJobContext(Guid.NewGuid(), tenantId, CrmEvents.MessageReapJob, refId, 1, Guid.NewGuid()), db, Ct);
        await db.SaveChangesAsync(Ct);
        await tx.CommitAsync(Ct);
    }

    /// <summary>I2: the claim records its connection; the reaper looks the send up on that connection, through that provider's adapter.</summary>
    [Fact]
    public async Task Reaper_looks_up_on_the_claims_connection()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        var (connectionId, _) = await ConnectionAsync(s.TenantId, null, ProviderKind.Twilio, senderRooftops: [s.A]);
        var logging = new RecordingSms();
        var twilio = new RecordingSms { Lookup = _ => new SendLookupResult.Found("SMfound1") };
        var services = new ServiceCollection().AddKeyedSingleton<ISmsProvider>(ProviderKind.Twilio, twilio).BuildServiceProvider();
        // The registration Tasks 9 and 11 use: keyed by the provider (never Logging, which is the unkeyed provider).
        var registered = Assert.Single(new ServiceCollection().AddSmsAdapter<LoggingSmsProvider>(ProviderKind.Twilio));
        Assert.Equal((typeof(ISmsProvider), (object)ProviderKind.Twilio), (registered.ServiceType, registered.ServiceKey!));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddEmailAdapter<LoggingEmailProvider>(ProviderKind.Logging));
        var settings = new FakeSettings();
        var production = new MessagingProviderOptions { LoggingWithoutConnection = false };
        var resolver = Resolver(settings, logging, options: production, services: services);

        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.NotNull(await Sender(resolver, settings).ClaimAsync(db, s.MessageId, Ct));
        Assert.Equal(connectionId, (await MessageAsync(s)).Message.ConnectionId);

        // After the lease, within the grace: Found through the Twilio adapter, on the claim's connection; the Logging stub is never asked.
        await ReapAsync(s.TenantId, s.MessageId, Reaper(resolver, settings, logging, services, Daytime.AddMinutes(6)));
        var message = (await MessageAsync(s)).Message;
        Assert.Equal((DeliveryStatus.Sent, "SMfound1"), (message.DeliveryStatus, message.ProviderMessageId));
        var asked = Assert.Single(twilio.Lookups);
        Assert.Equal((connectionId, ProviderKind.Twilio, 3), (asked.ConnectionId, asked.Provider, asked.SecretVersion));
        Assert.Equal("tenant", asked.Config.GetProperty("label").GetString());
        Assert.Empty(logging.Lookups);

        // The Logging path stores no connection.
        var w = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, w.TenantId, [w.A]);
        await using (var db = TenantScope.Create(Sql, w.TenantId))
            Assert.NotNull(await Sender(Resolver(settings, logging), settings).ClaimAsync(db, w.MessageId, Ct));
        Assert.Null((await MessageAsync(w)).Message.ConnectionId);
    }

    /// <summary>I2: a claim's connection whose provider has no adapter on the reaper's host is never NotFound (no requeue): Failed after the grace.</summary>
    [Fact]
    public async Task Reaper_without_adapter_fails_unknown_after_grace()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        var (connectionId, _) = await ConnectionAsync(s.TenantId, null, ProviderKind.Twilio, senderRooftops: [s.A]);
        var logging = new RecordingSms { Lookup = _ => new SendLookupResult.NotFound() };
        var twilio = new RecordingSms();
        var withTwilio = new ServiceCollection().AddKeyedSingleton<ISmsProvider>(ProviderKind.Twilio, twilio).BuildServiceProvider();
        var settings = new FakeSettings();
        var resolver = Resolver(settings, logging, options: new MessagingProviderOptions(), services: withTwilio);
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.NotNull(await Sender(resolver, settings).ClaimAsync(db, s.MessageId, Ct));
        // The connection is disabled since: a lookup still uses it.
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await db.Set<ProviderConnection>().Where(c => c.Id == connectionId)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, ProviderConnectionStatus.Disabled));

        var none = new ServiceCollection().BuildServiceProvider();
        // Within the grace: waiting, nothing settled.
        await ReapAsync(s.TenantId, s.MessageId, Reaper(resolver, settings, logging, none, Daytime.AddMinutes(6)));
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s)).Message.DeliveryStatus);
        // After the grace: send-outcome-unknown, one note, never requeued (the Logging stub's NotFound is never consulted).
        await ReapAsync(s.TenantId, s.MessageId, Reaper(resolver, settings, logging, none, Daytime.AddMinutes(16)));
        var (message, notes) = await MessageAsync(s);
        Assert.Equal((DeliveryStatus.Failed, 1), (message.DeliveryStatus, message.SendAttempt));
        Assert.Contains(MessageSender.UnknownOutcomeReason, Assert.Single(notes), StringComparison.Ordinal);
        Assert.Empty(logging.Lookups);
        Assert.Empty(twilio.Lookups);
        Assert.Empty(twilio.Calls);

        // A connection row that is gone (or another tenant's) is Unknown too.
        var t = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, t.TenantId, [t.A]);
        await using (var db = TenantScope.Create(Sql, t.TenantId))
        {
            Assert.NotNull(await Sender(Resolver(settings, logging), settings).ClaimAsync(db, t.MessageId, Ct));
            await db.Set<Message>().Where(m => m.Id == t.MessageId).ExecuteUpdateAsync(u => u.SetProperty(m => m.ConnectionId, Guid.NewGuid()));
        }

        await ReapAsync(t.TenantId, t.MessageId, Reaper(resolver, settings, logging, withTwilio, Daytime.AddMinutes(16)));
        Assert.Equal(DeliveryStatus.Failed, (await MessageAsync(t)).Message.DeliveryStatus);
        Assert.Empty(logging.Lookups);
    }

    /// <summary>M3: a misconfiguration found while resolving is logged at Error with the message id and the provider name, and the message stays Queued.</summary>
    [Fact]
    public async Task Resolver_misconfiguration_is_logged_at_error()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        await ConnectionAsync(s.TenantId, null, ProviderKind.Twilio, senderRooftops: [s.A]);
        var settings = new FakeSettings();
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var resolver = Resolver(settings, new RecordingSms(), options: new MessagingProviderOptions());
        var time = new FixedTime(Daytime);
        var revocations = new RevocationService(new DealerPlatform.Crm.Contacts.CustomerService(time), settings, new NoOpEnrollmentStopper(), time,
            NullLogger<RevocationService>.Instance);
        var sender = new MessageSender(settings, resolver, revocations, CrmTestData.Usage(settings), CrmTestData.Allowance(settings), new SendOptions(), time, factory.CreateLogger<MessageSender>());

        await using (var db = TenantScope.Create(Sql, s.TenantId))
            await Assert.ThrowsAsync<MessagingProviderConfigurationException>(() => sender.SendAsync(db, s.MessageId, Ct));
        var (message, notes) = await MessageAsync(s);
        Assert.Equal((DeliveryStatus.Queued, 0), (message.DeliveryStatus, message.SendAttempt));
        Assert.Empty(notes);
        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(s.MessageId, error.Values.Single(v => v.Key == "MessageId").Value);
        Assert.Contains("Twilio", error.Message, StringComparison.Ordinal);
    }

    /// <summary>M6: under the kill switch, a ProviderSender counts only while its connection is Active; otherwise the Logging fallback sender.</summary>
    [Fact]
    public async Task Force_logging_sender_requires_active_connection()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        var (_, senders) = await ConnectionAsync(s.TenantId, null, ProviderKind.Twilio, ProviderConnectionStatus.Disabled, true, s.A);
        var resolver = Resolver(new FakeSettings(), new RecordingSms(), options: new MessagingProviderOptions { ForceLogging = true });
        var ready = Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.A));
        Assert.Equal(s.Sender, ready.FromAddress);
        Assert.NotEqual(senders[s.A], ready.FromAddress);
    }

    /// <summary>M8: the kill switch on outside Development is announced once, at startup, as a Warning.</summary>
    [Fact]
    public async Task Force_logging_warns_once_at_startup_outside_development()
    {
        async Task<List<CapturedLog>> StartAsync(MessagingProviderOptions options)
        {
            var logs = new CapturingLoggerProvider();
            using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            var check = new MessagingProviderStartupWarning(options, factory.CreateLogger<MessagingProviderStartupWarning>());
            await check.StartAsync(Ct);
            await check.StopAsync(Ct);
            return logs.Entries.Where(e => e.Level >= LogLevel.Warning).ToList();
        }

        var warning = Assert.Single(await StartAsync(new MessagingProviderOptions { ForceLogging = true, Development = false }));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(MessagingProviderOptions.ForceLoggingKey, warning.Message, StringComparison.Ordinal);
        Assert.Empty(await StartAsync(new MessagingProviderOptions { ForceLogging = true, Development = true }));
        Assert.Empty(await StartAsync(new MessagingProviderOptions { ForceLogging = false, Development = false }));
    }

    // ---------------------------------------------------------------- Plan 5 Task 3: tenant status

    /// <summary>Sets the tenant's status through the operator procedure (platform login), as the admin console does.</summary>
    private async Task SetStatusAsync(Guid tenantId, TenantStatus status)
    {
        await using var conn = await Db.OpenAsync(Sql.PlatformConnectionString, tenantId);
        await Db.ExecAsync(conn, "EXEC platform.usp_SetTenantStatus @Status = @s, @Reason = N'Gate test'", ("@s", status.ToString()));
    }

    /// <summary>Plan 5 Task 3: a Suspended tenant is blocked with tenant-inactive, before every other check.</summary>
    [Fact]
    public async Task Suspended_tenant_blocks_with_tenant_inactive_first()
    {
        // Not entitled and no connection rows (production options: no Logging fallback), so every other check would also fail.
        var s = await SeedAsync();
        var settings = new FakeSettings();
        var sms = new RecordingSms();
        var resolver = Resolver(settings, sms, options: new MessagingProviderOptions { LoggingWithoutConnection = false });
        Assert.Equal(SendGateReasons.ChannelNotEntitled, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));

        await SetStatusAsync(s.TenantId, TenantStatus.Suspended);
        Assert.Equal(SendGateReasons.TenantInactive, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        Assert.Equal(SendGateReasons.TenantInactive, Blocked(await ResolveAsync(resolver, s.TenantId, s.A, ContactChannel.Email)));
        Assert.Equal(SendOutcome.Failed, await SendAsync(s, resolver, settings));
        Assert.Empty(sms.Calls);
        await AssertFailedAsync(s, SendGateReasons.TenantInactive);

        // Reactivated (an open gate otherwise): the status is read uncached, so the next resolve is Ready.
        var t = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, t.TenantId, [t.A]);
        var open = Resolver(settings, sms);
        await SetStatusAsync(t.TenantId, TenantStatus.Suspended);
        Assert.Equal(SendGateReasons.TenantInactive, Blocked(await ResolveAsync(open, t.TenantId, t.A)));
        await SetStatusAsync(t.TenantId, TenantStatus.Active);
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(open, t.TenantId, t.A));
        await SetStatusAsync(t.TenantId, TenantStatus.Trial);
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(open, t.TenantId, t.A));
    }

    [Fact]
    public async Task Closed_tenant_blocks()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        var settings = new FakeSettings();
        var sms = new RecordingSms();
        var resolver = Resolver(settings, sms);
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(resolver, s.TenantId, s.A));

        await SetStatusAsync(s.TenantId, TenantStatus.Closed);
        Assert.Equal(SendGateReasons.TenantInactive, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        Assert.Equal(SendOutcome.Failed, await SendAsync(s, resolver, settings));
        Assert.Empty(sms.Calls);
        await AssertFailedAsync(s, SendGateReasons.TenantInactive);
    }

    /// <summary>Plan 5 Task 3: STOP confirmations and HELP replies (a compliance floor) are not blocked by the tenant's status.</summary>
    [Fact]
    public async Task System_text_is_not_blocked_by_status()
    {
        var s = await SeedOptOutAsync();
        await SetStatusAsync(s.TenantId, TenantStatus.Suspended);
        var settings = new FakeSettings();
        var sms = new RecordingSms();
        var resolver = Resolver(settings, sms);
        Assert.Equal(SendGateReasons.TenantInactive, Blocked(await ResolveAsync(resolver, s.TenantId, s.A)));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var ready = Assert.IsType<ProviderResolution.Ready>(await resolver.ResolveAsync(db, s.TenantId, s.A, ContactChannel.Sms, systemText: true, Ct));
            Assert.Equal(s.OurNumber, ready.FromAddress);
        }

        var sender = SystemTexts(resolver, settings);
        Assert.Equal(SendOutcome.Sent, await SystemSendAsync(s, sender,
            new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, s.A, ConsentId: s.ConsentId)));
        var helpId = await HelpRowAsync(s);
        Assert.Equal(SendOutcome.Sent, await SystemSendAsync(s, sender,
            new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.Help, s.A, SystemSmsRequestId: helpId)));
        Assert.Equal(2, sms.Calls.Count);

        // The other checks still apply to system texts: a Suspended tenant whose contract ends is blocked on the entitlement.
        await EndAsync(s.TenantId, EntitlementKeys.SmsIncluded, Daytime.AddHours(-1));
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            Assert.Equal(SendGateReasons.ChannelNotEntitled,
                Blocked(await resolver.ResolveAsync(db, s.TenantId, s.A, ContactChannel.Sms, systemText: true, Ct)));
    }

    /// <summary>
    /// Plan 5 Task 3 (at-most-once unchanged): a message already claimed into Sending when the tenant is suspended finishes normally; the
    /// next claim is failed on tenant-inactive.
    /// </summary>
    [Fact]
    public async Task Claimed_send_completes_next_claim_blocked()
    {
        var s = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, s.TenantId, [s.A]);
        Guid secondId;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var first = await db.Set<Message>().AsNoTracking().SingleAsync(m => m.Id == s.MessageId);
            var second = new Message
            {
                TenantId = s.TenantId, ConversationId = first.ConversationId, Direction = Direction.Outbound, FromAddress = first.FromAddress,
                ToAddress = first.ToAddress, Body = "Running late", DeliveryStatus = DeliveryStatus.Queued, SentAt = Daytime.AddMinutes(-1),
                Purpose = MessagePurpose.Conversational,
            };
            db.Add(second);
            await db.SaveChangesAsync();
            secondId = second.Id;
        }

        var settings = new FakeSettings();
        var sms = new RecordingSms();
        var resolver = Resolver(settings, sms);
        var sender = Sender(resolver, settings);
        SendClaim claim;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
            claim = Assert.IsType<SendClaim>(await sender.ClaimAsync(db, s.MessageId, Ct));
        Assert.Equal(DeliveryStatus.Sending, (await MessageAsync(s)).Message.DeliveryStatus);

        await SetStatusAsync(s.TenantId, TenantStatus.Suspended);
        Assert.Equal(SendOutcome.Sent, await sender.SendClaimedAsync(claim, Ct));
        Assert.Equal(s.MessageId, Assert.Single(sms.Calls).Sms.MessageId);
        Assert.Equal(DeliveryStatus.Sent, (await MessageAsync(s)).Message.DeliveryStatus);

        var next = s with { MessageId = secondId };
        Assert.Equal(SendOutcome.Failed, await SendAsync(next, resolver, settings));
        Assert.Single(sms.Calls);
        await AssertFailedAsync(next, SendGateReasons.TenantInactive);
    }
}

using System.Globalization;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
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
using Microsoft.Extensions.Logging.Abstractions;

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
        return new MessageSender(settings, resolver, revocations, new SendOptions(), time, NullLogger<MessageSender>.Instance);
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

        // Production with no connection rows at all: no-connection (never the Logging fallback); Development/Test: the Logging provider.
        var w = await SeedAsync();
        await CrmTestData.EnableMessagingAsync(Sql, w.TenantId, [w.A]);
        Assert.Equal(SendGateReasons.NoConnection, Blocked(await ResolveAsync(resolver, w.TenantId, w.A)));
        Assert.IsType<ProviderResolution.Ready>(await ResolveAsync(Resolver(settings, logging), w.TenantId, w.A));

        // An active connection whose provider has no adapter on this host is a misconfiguration: it throws (the claim rolls back).
        var noAdapter = Resolver(settings, logging, options: production);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(noAdapter, s.TenantId, s.A));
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
            var handler = new CampaignSendJobHandler(messages, resolver, CrmTestData.Tokens(), settings, time, options, NullLogger<CampaignSendJobHandler>.Instance);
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

        // The contract ends between two batches (as of the app clock).
        await EndAsync(tenantId, EntitlementKeys.EmailIncluded, Daytime.AddHours(-1));
        await RunAsync();

        var sends = await SendsAsync();
        Assert.Equal(4, sends.Count);
        var skipped = sends.Where(x => x.Id != first.Id).ToList();
        Assert.All(skipped, x =>
        {
            Assert.Equal(CampaignSendStatus.Skipped, x.Status);
            Assert.Equal(SendGateReasons.ChannelNotEntitled, x.Error);
            Assert.Null(x.MessageId);
        });
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.Equal(1, await db.Set<Message>().CountAsync(m => m.Direction == Direction.Outbound));
            Assert.Equal(CampaignStatus.Sent, (await db.Set<Campaign>().AsNoTracking().SingleAsync(c => c.Id == campaignId)).Status);
        }
    }
}

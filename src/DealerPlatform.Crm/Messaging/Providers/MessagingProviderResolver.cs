using System.Collections.Concurrent;
using System.Text.Json;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// The sending gate and per-connection provider resolution (Plan 4 Task 6, spec 7.2/7.7). Stateless apart from the lazy platform check
/// (a singleton). Reads through the caller's context; writes nothing. Logs ids, providers and reason slugs only.
/// <list type="number">
/// <item><b>Tenant status</b> (Plan 5 Task 3): the tenant must be Trial or Active (<see cref="TenantAvailability.StatusAsync"/>, read uncached
/// on the caller's context), else <c>tenant-inactive</c>. Not checked for system texts (STOP confirmations, HELP replies). A message already
/// claimed into Sending is not affected: it finishes normally.</item>
/// <item><b>Entitlement</b>, then <b>dealer switch</b> (<see cref="EffectiveSettings.ChannelGateAsync"/>): <c>channel-not-entitled</c>,
/// <c>channel-disabled</c>.</item>
/// <item><b>Connection.</b> With <see cref="MessagingProviderOptions.ForceLogging"/> (the kill switch), the host's Logging providers with
/// <see cref="ProviderConnectionContext.None"/>. Otherwise the Active <c>integration.ProviderConnection</c> of the rooftop, else of the tenant
/// (a rooftop row overrides). A tenant with no connection rows at all for the channel (any status, any rooftop) gets the Logging providers
/// only where <see cref="MessagingProviderOptions.LoggingWithoutConnection"/> (Development/Test); anywhere else, and whenever rows exist but
/// none is Active for the rooftop or tenant, <c>no-connection</c>. A real connection's adapter is the keyed <see cref="ISmsProvider"/> or
/// <see cref="IEmailProvider"/> registered under its <see cref="ProviderKind"/>; the first resolve of each provider also checks the platform
/// settings it needs (<see cref="MessagingProviders.ValidatePlatform"/>). A missing adapter or setting is a host misconfiguration: it throws,
/// so the claim rolls back and the message stays Queued for a retry rather than being failed.</item>
/// <item><b>Sender.</b> The rooftop's Active <c>integration.ProviderSender</c> for the channel (on the resolved connection when there is
/// one), the default first. None on a real connection → <c>no-connection</c>. None on the Logging provider → the Plan 3 sender (the
/// rooftop's oldest crm <c>InboundAddress</c> of the channel's kind); none of those either → <c>no-connection</c>.</item>
/// <item><b>Liveness</b> (<see cref="IChannelLiveStatus"/>): every step of the channel's onboarding tracks Done, else <c>channel-not-live</c>.
/// Plan 4 Task 12: the one exception is the rooftop's onboarding test text (<see cref="IChannelLiveStatus.IsOnboardingTestSendAsync"/>);
/// Task 13: and the group's onboarding test email (<see cref="IChannelLiveStatus.IsOnboardingEmailTestSendAsync"/>).</item>
/// </list>
/// </summary>
public sealed partial class MessagingProviderResolver(
    EffectiveSettings settings, IChannelLiveStatus live, MessagingProviderOptions options, MessagingProviderAdapters adapters,
    IConfiguration configuration, ILogger<MessagingProviderResolver> logger) : IMessagingProviderResolver
{
    private readonly ConcurrentDictionary<ProviderKind, bool> _platformChecked = new();

    /// <inheritdoc />
    public Task<ProviderResolution> ResolveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, CancellationToken ct) =>
        ResolveAsync(db, tenantId, rooftopId, channel, systemText: false, ct);

    /// <inheritdoc />
    public Task<ProviderResolution> ResolveAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, bool systemText, CancellationToken ct) =>
        ResolveAsync(db, tenantId, rooftopId, channel, systemText, null, ct);

    /// <inheritdoc />
    public async Task<ProviderResolution> ResolveAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, bool systemText, Guid? onboardingTestMessageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (channel is not (ContactChannel.Sms or ContactChannel.Email))
            throw new ArgumentOutOfRangeException(nameof(channel), channel, "Only Sms and Email have providers.");
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context is not bound to the tenant asked for.");

        // Plan 5 Task 3: a Suspended or Closed dealer sends nothing (read uncached, inside the caller's transaction). System texts are a
        // compliance floor and are not held back by the account's status.
        if (!systemText && !TenantAvailability.IsActive(await TenantAvailability.StatusAsync(db, ct)))
            return Block(tenantId, rooftopId, channel, SendGateReasons.TenantInactive);

        var switchKey = channel == ContactChannel.Sms ? SettingKeys.SmsEnabled : SettingKeys.EmailEnabled;
        switch (await settings.ChannelGateAsync(db, tenantId, rooftopId, switchKey, ct))
        {
            case ChannelGate.NotEntitled:
                return Block(tenantId, rooftopId, channel, SendGateReasons.ChannelNotEntitled);
            case ChannelGate.SwitchedOff when !systemText:
                return Block(tenantId, rooftopId, channel, SendGateReasons.ChannelDisabled);
        }

        var providerChannel = channel == ContactChannel.Sms ? ProviderChannel.Sms : ProviderChannel.Email;
        ProviderConnectionContext connection;
        if (options.ForceLogging)
            connection = ProviderConnectionContext.None;
        else
        {
            var rows = await db.Set<ProviderConnection>().AsNoTracking()
                .Where(c => c.TenantId == tenantId && c.Channel == providerChannel)
                .Select(c => new { c.Id, c.RooftopId, c.Provider, c.Status, c.SecretVersion, c.ConfigJson, c.Ownership })
                .ToListAsync(ct);
            if (rows.Count == 0)
            {
                if (!options.LoggingWithoutConnection)
                    return Block(tenantId, rooftopId, channel, SendGateReasons.NoConnection);
                connection = ProviderConnectionContext.None;
            }
            else
            {
                // Final fix wave (T7): a rooftop with a connection of its own in use (Active or AuthFailed) sends only through its own: never
                // under the group's brand. An own connection that is AuthFailed (none Active) blocks with connection-auth-failed. A Draft one
                // (being set up, never used yet) does not take the rooftop off the group's connection.
                var own = rows.Where(c => c.RooftopId == rooftopId
                                          && c.Status is ProviderConnectionStatus.Active or ProviderConnectionStatus.AuthFailed).ToList();
                var chosen = own.Count > 0
                    ? own.FirstOrDefault(c => c.Status == ProviderConnectionStatus.Active)
                    : rows.FirstOrDefault(c => c.RooftopId == null && c.Status == ProviderConnectionStatus.Active);
                if (chosen is null)
                    return Block(tenantId, rooftopId, channel, own.Any(c => c.Status == ProviderConnectionStatus.AuthFailed)
                        ? SendGateReasons.ConnectionAuthFailed : SendGateReasons.NoConnection);
                connection = new ProviderConnectionContext(tenantId, chosen.Id, chosen.Provider, chosen.SecretVersion, ParseConfig(chosen.ConfigJson))
                {
                    Ownership = chosen.Ownership,
                };
            }
        }

        var (sms, email) = Providers(connection.Provider, channel);

        var senders = db.Set<ProviderSender>().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.RooftopId == rooftopId && s.Channel == providerChannel && s.Status == ProviderSenderStatus.Active);
        if (connection.ConnectionId != Guid.Empty)
            senders = senders.Where(s => s.ConnectionId == connection.ConnectionId);
        else
        {
            // Fix round 1 (M6): on the Logging provider (kill switch) a sender counts only while its connection is Active.
            var connections = db.Set<ProviderConnection>();
            senders = senders.Where(s => connections.Any(c => c.Id == s.ConnectionId && c.Status == ProviderConnectionStatus.Active));
        }
        var from = await senders.OrderByDescending(s => s.IsDefault).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .Select(s => s.Address).FirstOrDefaultAsync(ct);
        if (from is null && connection.Provider == ProviderKind.Logging)
            from = await MessageService.SenderAddressAsync(db, rooftopId, channel, ct);
        if (string.IsNullOrEmpty(from))
        {
            // Plan 4 Task 13 fix round 1 (M7): a live email channel whose rooftop simply has no sender yet says so.
            if (channel == ContactChannel.Email && connection.Provider != ProviderKind.Logging && await live.IsLiveAsync(db, tenantId, rooftopId, channel, ct))
                return Block(tenantId, rooftopId, channel, SendGateReasons.EmailSenderNotProvisioned);
            // Plan 5 Task 9 fix round 1: a dealer-owned email account has a sender only once the rooftop's own domain (or the group's) is live,
            // so a rooftop without one is not live: the gate says so rather than no-connection. Managed mode is unchanged.
            if (channel == ContactChannel.Email && connection.Ownership == ConnectionOwnership.Dealer)
                return Block(tenantId, rooftopId, channel, SendGateReasons.ChannelNotLive);
            return Block(tenantId, rooftopId, channel, SendGateReasons.NoConnection);
        }

        if (!await live.IsLiveAsync(db, tenantId, rooftopId, channel, ct)
            && !(channel == ContactChannel.Sms && onboardingTestMessageId is { } testId
                 && await live.IsOnboardingTestSendAsync(db, tenantId, rooftopId, testId, ct))
            // Plan 4 Task 13: the group's onboarding test email, likewise exactly that one message.
            && !(channel == ContactChannel.Email && onboardingTestMessageId is { } emailTestId
                 && await live.IsOnboardingEmailTestSendAsync(db, tenantId, emailTestId, ct)))
            return Block(tenantId, rooftopId, channel, SendGateReasons.ChannelNotLive);

        LogResolved(logger, tenantId, rooftopId, channel, connection.Provider, connection.ConnectionId);
        return new ProviderResolution.Ready(sms, email, connection, from);
    }

    /// <summary>
    /// The adapter for <paramref name="provider"/> on <paramref name="channel"/>: the host's (unkeyed) providers for
    /// <see cref="ProviderKind.Logging"/>, otherwise the keyed registration, after the provider's platform settings were checked once.
    /// </summary>
    /// <exception cref="MessagingProviderConfigurationException">No adapter is registered for the provider and channel, or a platform setting it needs is missing.</exception>
    private (ISmsProvider? Sms, IEmailProvider? Email) Providers(ProviderKind provider, ContactChannel channel)
    {
        if (provider == ProviderKind.Logging)
            return channel == ContactChannel.Sms ? (adapters.Sms(provider), null) : (null, adapters.Email(provider));

        var sms = channel == ContactChannel.Sms ? adapters.Sms(provider) : null;
        var email = channel == ContactChannel.Email ? adapters.Email(provider) : null;
        if (sms is null && email is null)
            throw new MessagingProviderConfigurationException(provider, null,
                $"An active {channel} connection uses provider '{provider}', but this host has no {channel} adapter registered for it.");
        if (!_platformChecked.ContainsKey(provider))
        {
            // Lazy (spec 7.2): only a host that actually has a connection on this provider needs its platform settings.
            MessagingProviders.ValidatePlatform(configuration, provider);
            _platformChecked.TryAdd(provider, true);
        }

        return (sms, email);
    }

    private static JsonElement ParseConfig(string? json)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return document.RootElement.Clone();
    }

    private ProviderResolution.Blocked Block(Guid tenantId, Guid rooftopId, ContactChannel channel, string reason)
    {
        LogBlocked(logger, tenantId, rooftopId, channel, reason);
        return new ProviderResolution.Blocked(reason);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Tenant {TenantId} rooftop {RooftopId}: {Channel} resolves to {Provider} (connection {ConnectionId}).")]
    private static partial void LogResolved(ILogger logger, Guid tenantId, Guid rooftopId, ContactChannel channel, ProviderKind provider, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} rooftop {RooftopId}: {Channel} sending is blocked ({Reason}).")]
    private static partial void LogBlocked(ILogger logger, Guid tenantId, Guid rooftopId, ContactChannel channel, string reason);
}

using System.Globalization;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Messaging.Twilio;

/// <summary>
/// A tenant with an Active Twilio connection (Plan 4 Task 9), set up through the real services of an <see cref="ApiFactory"/>: the connection
/// (with its webhook route key), its secret, the rooftop's sender number (a ProviderSender and the crm InboundAddress, so inbound texts route)
/// and the sending gate opened. Every credential is obviously fake.
/// </summary>
public sealed record TwilioTenant(
    Guid TenantId, Guid RooftopId, Guid ConnectionId, string RouteKey, string AuthToken, string Number, int SecretVersion, JsonElement Config)
{
    public const string Token = "fake-twilio-token-0000";
    public const string RotatedToken = "fake-twilio-token-rotated-1111";
    public const string ApiKeySid = "fake-api-key-sid-2222";
    public const string ApiKeySecret = "fake-api-key-secret-3333";

    public ProviderConnectionContext Context => new(TenantId, ConnectionId, ProviderKind.Twilio, SecretVersion, Config);

    public static string FictionalPhone() => "+1555" + Random.Shared.Next(2_000_000, 9_999_999).ToString(CultureInfo.InvariantCulture);

    public static async Task<TwilioTenant> CreateAsync(
        ApiFactory api, SqlServerFixture sql, bool providerHandlesStopReply = false, bool apiKey = false, bool activate = true)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(sql, "Twl");
        await CrmTestData.EnableMessagingAsync(sql, tenantId, [a]);
        var connections = api.Services.GetRequiredService<ProviderConnectionService>();
        var config = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            subaccountSid = FakeTwilio.AccountSid,
            messagingServiceSid = FakeTwilio.MessagingServiceSid,
            region = "Us1",
            providerHandlesStopReply,
        })).RootElement.Clone();
        var number = FictionalPhone();
        Guid connectionId;
        string routeKey;
        int version;
        await using (var db = TenantScope.Create(sql, tenantId))
        {
            var created = Assert.IsType<ConnectionWriteResult.Ok>(
                await connections.CreateAsync(db, tenantId, a, ProviderKind.Twilio, ProviderChannel.Sms, config, default));
            connectionId = created.ConnectionId;
            routeKey = Assert.IsType<string>(created.WebhookRouteKey);
            var secret = Assert.IsType<ConnectionWriteResult.Ok>(await connections.PutSecretAsync(db, tenantId, connectionId,
                new ProviderCredentials(Token, apiKey ? ApiKeySid : null, apiKey ? ApiKeySecret : null, null), "test-setup", default));
            version = secret.SecretVersion;
            if (activate)
                Assert.IsType<ConnectionWriteResult.Ok>(await connections.SetStatusAsync(db, connectionId, ProviderConnectionStatus.Active, null, default));
            db.Add(new ProviderSender
            {
                TenantId = tenantId, RooftopId = a, ConnectionId = connectionId, Channel = ProviderChannel.Sms, Address = number, IsDefault = true,
                Status = ProviderSenderStatus.Active,
            });
            await db.SaveChangesAsync();
        }

        await Routing.AssignInboundAddressAsync(sql, tenantId, a, "Sms", number, "crm");
        return new TwilioTenant(tenantId, a, connectionId, routeKey, Token, number, version, config);
    }

    /// <summary>Stores a new secret version (the previous one is retired and stays valid for webhook verification for 24 h).</summary>
    public async Task<int> RotateAsync(ApiFactory api, SqlServerFixture sql, string token)
    {
        await using var db = TenantScope.Create(sql, TenantId);
        var result = await api.Services.GetRequiredService<ProviderConnectionService>()
            .PutSecretAsync(db, TenantId, ConnectionId, new ProviderCredentials(token, null, null, null), "test-rotate", default);
        return Assert.IsType<ConnectionWriteResult.Ok>(result).SecretVersion;
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Testing.Api.FakeProviders;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Messaging.SendGrid;

/// <summary>
/// A tenant with an Active SendGrid email connection (Plan 4 Task 11), set up through the real services of an <see cref="ApiFactory"/>: the
/// connection (its webhook route key, the subuser and the event webhook's public key in ConfigJson), its secret (the subuser API key), the
/// rooftop's From address (a ProviderSender) and its crm inbound email address (the Reply-To), and the sending gate opened. The event key
/// pair is generated here, per tenant; every credential is obviously fake.
/// </summary>
public sealed record SendGridTenant(
    Guid TenantId, Guid RooftopId, Guid ConnectionId, string RouteKey, string From, string ReplyTo, int SecretVersion, JsonElement Config, ECDsa EventKey)
{
    public const string ApiKey = "fake-sendgrid-subuser-key-0000";

    public ProviderConnectionContext Context => new(TenantId, ConnectionId, ProviderKind.SendGrid, SecretVersion, Config);

    public static string FictionalEmail(string who = "pat") => $"{who}-{Guid.NewGuid():N}@example.com";

    public static JsonElement ConfigFor(string publicKey, string? previousKey = null, DateTime? previousRetiredAt = null)
    {
        var config = new Dictionary<string, object?>
        {
            ["subuser"] = FakeSendGrid.Subuser, ["region"] = "Global", ["eventWebhookPublicKey"] = publicKey,
        };
        if (previousKey is not null)
        {
            config["previousEventWebhookPublicKey"] = previousKey;
            config["previousEventWebhookPublicKeyRetiredAt"] = previousRetiredAt?.ToString("O");
        }

        return JsonDocument.Parse(JsonSerializer.Serialize(config)).RootElement.Clone();
    }

    public static async Task<SendGridTenant> CreateAsync(ApiFactory api, SqlServerFixture sql, bool activate = true)
    {
        var (tenantId, a, _) = await CrmTestData.TenantAsync(sql, "Sgd");
        await CrmTestData.EnableMessagingAsync(sql, tenantId, [a], ContactChannel.Email);
        var connections = api.Services.GetRequiredService<ProviderConnectionService>();
        var (key, publicKey) = FakeSendGrid.NewEventKey();
        var config = ConfigFor(publicKey);
        var from = $"store-{Guid.NewGuid():N}@group.dealer.example";
        var replyTo = $"crm-{Guid.NewGuid():N}@dealer.example";
        Guid connectionId;
        string routeKey;
        int version;
        await using (var db = TenantScope.Create(sql, tenantId))
        {
            var created = Assert.IsType<ConnectionWriteResult.Ok>(
                await connections.CreateAsync(db, tenantId, a, ProviderKind.SendGrid, ProviderChannel.Email, config, default));
            connectionId = created.ConnectionId;
            routeKey = Assert.IsType<string>(created.WebhookRouteKey);
            var secret = Assert.IsType<ConnectionWriteResult.Ok>(await connections.PutSecretAsync(db, tenantId, connectionId,
                new ProviderCredentials(null, null, null, ApiKey), "test-setup", default));
            version = secret.SecretVersion;
            if (activate)
                Assert.IsType<ConnectionWriteResult.Ok>(await connections.SetStatusAsync(db, connectionId, ProviderConnectionStatus.Active, null, default));
            db.Add(new ProviderSender
            {
                TenantId = tenantId, RooftopId = a, ConnectionId = connectionId, Channel = ProviderChannel.Email, Address = from, IsDefault = true,
                Status = ProviderSenderStatus.Active,
            });
            await db.SaveChangesAsync();
        }

        await Routing.AssignInboundAddressAsync(sql, tenantId, a, "Email", replyTo, "crm");
        return new SendGridTenant(tenantId, a, connectionId, routeKey, from, replyTo, version, config, key);
    }

    /// <summary>Replaces the connection's ConfigJson (as the provisioning flow would when the event webhook key rotates).</summary>
    public async Task SetConfigAsync(SqlServerFixture sql, JsonElement config)
    {
        await using var admin = await Db.OpenAsync(sql.AdminConnectionString, TenantId);
        await Db.ExecAsync(admin, "UPDATE integration.ProviderConnection SET ConfigJson = @j WHERE Id = @c",
            ("@j", JsonSerializer.Serialize(config)), ("@c", ConnectionId));
    }
}

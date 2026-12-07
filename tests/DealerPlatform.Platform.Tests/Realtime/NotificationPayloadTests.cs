using System.Text.Json;
using DealerPlatform.Workers.Handlers;

namespace DealerPlatform.Platform.Tests.Realtime;

/// <summary>Task 15 minor: only GUID-valued identifier properties reach the tenant's browsers.</summary>
public sealed class NotificationPayloadTests
{
    [Fact]
    public void Only_guid_valued_identifier_properties_are_broadcast()
    {
        var leadId = Guid.NewGuid();
        var assignedUserId = Guid.NewGuid();
        using var doc = JsonDocument.Parse($$"""
            {
              "id": "{{leadId}}",
              "leadId": "{{leadId}}",
              "assignedUserId": "{{assignedUserId}}",
              "taxId": "123-45-6789",
              "externalId": 12345,
              "vendorId": null,
              "stockId": "STK-001",
              "email": "pat@example.test",
              "valid": "{{Guid.NewGuid()}}",
              "nested": { "customerId": "{{Guid.NewGuid()}}" }
            }
            """);

        var ids = RealtimeNotificationHandler.Identifiers(doc.RootElement);

        Assert.Equal(["assignedUserId", "id", "leadId"], ids.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(leadId, ids["leadId"].GetGuid());
        Assert.DoesNotContain("taxId", ids.Keys);
        Assert.DoesNotContain("123-45-6789", JsonSerializer.Serialize(ids));
    }

    [Fact]
    public void Usage_threshold_broadcasts_rooftop_channel_and_threshold_only()
    {
        // Plan 4 Task 7: crm.usage.threshold also carries its channel and threshold (allow-listed values); other events never do.
        var rooftopId = Guid.NewGuid();
        using var doc = JsonDocument.Parse($$"""{ "rooftopId": "{{rooftopId}}", "channel": "Sms", "threshold": 80, "note": "x" }""");
        var usage = RealtimeNotificationHandler.Payload("crm.usage.threshold", doc.RootElement);
        Assert.Equal(["channel", "rooftopId", "threshold"], usage.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal((rooftopId, "Sms", 80), (usage["rooftopId"].GetGuid(), usage["channel"].GetString(), usage["threshold"].GetInt32()));

        Assert.Equal(["rooftopId"], RealtimeNotificationHandler.Payload("crm.lead.created", doc.RootElement).Keys.ToArray());
        using var odd = JsonDocument.Parse("""{ "channel": "+15550001111", "threshold": 55 }""");
        Assert.Empty(RealtimeNotificationHandler.Payload("crm.usage.threshold", odd.RootElement));
    }
}

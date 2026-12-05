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
}

using System.Text.Json;

namespace DealerPlatform.Messaging;

/// <summary>Message envelope (spec 5.5). Serialized as camelCase JSON in the AMQP body.</summary>
public sealed record IntegrationEvent(
    Guid MessageId,
    string Type,
    string RoutingKey,
    Guid TenantId,
    Guid? RooftopId,
    Guid CorrelationId,
    DateTime OccurredAt,
    JsonElement Payload)
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

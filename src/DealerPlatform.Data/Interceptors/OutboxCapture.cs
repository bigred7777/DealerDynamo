using System.Text.Json;
using System.Text.RegularExpressions;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;

namespace DealerPlatform.Data.Interceptors;

/// <summary>Adds integration events to the unit of work: they commit or roll back with the business change (spec 5.5).</summary>
public interface IOutbox
{
    void Enqueue<T>(string routingKey, T payload, Guid? rooftopId = null);
}

/// <summary>The routing-key format shared by the outbox and the publisher: {domain}.{entity}.{event}.</summary>
public static partial class RoutingKeys
{
    [GeneratedRegex(@"^(crm|inventory|sales|service|parts|accounting|web|integration|platform)\.[a-z_]+\.[a-z_]+\z")]
    private static partial Regex Pattern();

    public static bool IsValid(string? routingKey) => routingKey is not null && Pattern().IsMatch(routingKey);
}

internal sealed class OutboxCapture(PlatformDbContext db) : IOutbox
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Used when the context has no ICorrelationContext: one id per context instance.
    private readonly Guid _fallbackCorrelationId = Guid.NewGuid();

    public void Enqueue<T>(string routingKey, T payload, Guid? rooftopId = null)
    {
        if (!RoutingKeys.IsValid(routingKey))
            throw new ArgumentException(
                $"Routing key '{routingKey}' must be '{{domain}}.{{entity}}.{{event}}' with a known domain and lower-case/underscore parts.", nameof(routingKey));
        var tenantId = db.Tenant.TenantId
            ?? throw new InvalidOperationException("Cannot enqueue an outbox message without a tenant context.");

        db.Add(new OutboxMessage
        {
            TenantId = tenantId,
            Type = routingKey,
            RoutingKey = routingKey,
            RooftopId = rooftopId,
            CorrelationId = db.Correlation?.CorrelationId ?? _fallbackCorrelationId,
            PayloadJson = JsonSerializer.Serialize(payload, Json),
            OccurredAt = DateTime.UtcNow,
        });
    }
}

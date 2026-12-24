using System.Text.Json;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Workers.Handlers;

/// <summary>
/// Pushes CRM and sales events to the browsers of the event's tenant: <c>notify(type, payload)</c> to group <c>t:{TenantId}</c>, and
/// the personal copy <c>assigned(type, payload)</c> (a distinct client method, so that person sees one notify plus one "assigned to
/// you" signal, never two notifies; ruling R15) to <c>u:{userId}</c> of the person the event is for (<see cref="PersonalUserId"/>: the
/// payload's <c>assignedUserId</c>, or a started showroom visit's <c>salespersonId</c>) when that user belongs to the event's tenant (checked
/// as the tenant, under RLS: an id from another tenant is never notified). Someone who caused the event themselves gets it too; the payload's
/// <c>actorUserId</c> lets the client tell. Writes no rows (the host's inbox row only).
/// <para>
/// The payload sent is the event payload's identifiers only (top-level <c>id</c>/<c>…Id</c> properties holding a GUID): every user of the tenant
/// is in <c>t:</c> whatever their permissions, so names, addresses and amounts stay behind the permission-checked API, which the
/// client calls with these ids. Delivery is best effort: with Redis unreachable the notification is dropped with a warning (a
/// retried notification would arrive stale; clients refresh on reconnect), never retried or parked.
/// </para>
/// </summary>
public sealed partial class RealtimeNotificationHandler(IHubContext<NotificationsHub> hub, ILogger<RealtimeNotificationHandler> logger)
    : IIntegrationEventHandler
{
    public string Name => "realtime";

    // Lead events by name, never crm.lead.*: crm.lead.received carries the whole lead (personal data) and is not a UI event (R25).
    // Task 12: message and revocation events by name too, never crm.message.* or crm.sms.* (crm.sms.system_reply carries a number).
    public IReadOnlyList<string> Bindings { get; } =
    [
        "crm:crm.lead.created", "crm:crm.lead.assigned", "crm:crm.lead.unassigned", "crm:crm.lead.sla_breached",
        "crm:crm.opportunity.*", "sales:sales.deal.*",
        "crm:crm.message.received", "crm:crm.revocation.flagged", "crm:crm.revocation.escalated",
        // Task 14: showroom and up-queue events carry ids only (visit, rooftop, salesperson), so the wildcards are safe.
        "crm:crm.showroom.*", "crm:crm.upqueue.*",
        // Task 15: appointment events carry ids only (appointment, rooftop, user).
        "crm:crm.appointment.*",
        // Plan 4 Task 7: an allowance threshold reached (rooftop id, channel, threshold; see SafeValues).
        "crm:crm.usage.threshold",
        // Plan 4 Task 8: the third-party consent kill switch ended the override (the entitlement id only).
        "crm:crm.consent.third_party_disabled",
    ];

    /// <summary>
    /// Non-identifier fields an event type may broadcast besides its ids, each with the only values it may take (anything else is dropped).
    /// Plan 4 Task 7: <c>crm.usage.threshold</c> carries the channel and the threshold, which are neither ids nor personal data.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, Func<JsonElement, bool>>> SafeValues = new(StringComparer.Ordinal)
    {
        ["crm.usage.threshold"] = new(StringComparer.Ordinal)
        {
            ["channel"] = v => v.ValueKind == JsonValueKind.String && v.GetString() is "Sms" or "Email",
            ["threshold"] = v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var t) && t is 80 or 100,
        },
    };

    public async Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct)
    {
        var payload = Payload(e.Type, e.Payload);

        // Before any send: a failing lookup retries the message without having notified anyone yet.
        Guid? person = null;
        if (PersonalUserId(e.Type, e.Payload) is { } candidate
            && await db.Set<User>().AsNoTracking().AnyAsync(u => u.TenantId == e.TenantId && u.Id == candidate, ct))
            person = candidate;

        try
        {
            await hub.Clients.Group(NotificationsHub.TenantGroup(e.TenantId)).SendAsync(NotificationsHub.NotifyMethod, e.Type, payload, ct);
            if (person is { } userId)
                await hub.Clients.Group(NotificationsHub.UserGroup(userId)).SendAsync(NotificationsHub.AssignedMethod, e.Type, payload, ct);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogDropped(logger, ex.GetType().Name, e.Type);
        }
    }

    /// <summary>
    /// The payload's top-level identifier properties (<c>id</c>, or a camelCase name ending in <c>Id</c>) whose value is a GUID string.
    /// The name alone is not enough: <c>taxId</c>, <c>driverLicenseId</c> or an external id can hold personal data, and every browser
    /// of the tenant receives this payload.
    /// </summary>
    internal static Dictionary<string, JsonElement> Identifiers(JsonElement payload)
    {
        var ids = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (payload.ValueKind != JsonValueKind.Object)
            return ids;
        foreach (var p in payload.EnumerateObject())
        {
            var isIdName = p.Name == "id" || (p.Name.Length > 2 && p.Name.EndsWith("Id", StringComparison.Ordinal));
            if (isIdName && p.Value.ValueKind == JsonValueKind.String && p.Value.TryGetGuid(out _))
                ids[p.Name] = p.Value.Clone();
        }
        return ids;
    }

    /// <summary>What is broadcast for an event of <paramref name="type"/>: its <see cref="Identifiers"/>, plus the allow-listed values of <see cref="SafeValues"/>.</summary>
    internal static Dictionary<string, JsonElement> Payload(string type, JsonElement payload)
    {
        var result = Identifiers(payload);
        if (payload.ValueKind != JsonValueKind.Object || !SafeValues.TryGetValue(type, out var allowed))
            return result;
        foreach (var p in payload.EnumerateObject())
        {
            if (allowed.TryGetValue(p.Name, out var valid) && valid(p.Value))
                result[p.Name] = p.Value.Clone();
        }
        return result;
    }

    /// <summary>
    /// The person the event is for. By type, not by any <c>salespersonId</c>: a visit's end or an opportunity's stage change carries one too and
    /// is no news addressed to them.
    /// </summary>
    private static Guid? PersonalUserId(string type, JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object
        && payload.TryGetProperty(type == ShowroomEvents.VisitStarted ? "salespersonId" : "assignedUserId", out var value)
        && value.ValueKind == JsonValueKind.String
        && value.TryGetGuid(out var id)
            ? id
            : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Real-time notification {EventType} dropped: the backplane is unavailable ({ErrorType})")]
    private static partial void LogDropped(ILogger logger, string errorType, string eventType);
}

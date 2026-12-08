using System.Text.Json;
using DealerPlatform.Data.Integration;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>
/// The callback half of the SendGrid adapter (Plan 4 Task 11, spec 7.2/7.4): turns one verified event of a SendGrid event webhook batch into
/// the common <see cref="EmailEvent"/>. No CRM logic: the events go to <see cref="Sending.DeliveryCallbackService.ApplyEmailAsync"/>. Pure
/// and stateless. Never keeps the event's address, reason text or response text: codes are fixed slugs.
/// <list type="bullet">
/// <item><c>processed</c> → <see cref="EmailEventKind.Processed"/>; <c>deferred</c> → <see cref="EmailEventKind.Deferred"/> (no change,
/// still Sent); <c>delivered</c> → <see cref="EmailEventKind.Delivered"/>.</item>
/// <item><c>bounce</c> → <see cref="EmailEventKind.Bounce"/> (code <c>bounce</c>), or <see cref="EmailEventKind.Blocked"/> (code
/// <c>blocked</c>) when its <c>type</c> is <c>blocked</c>. User decision 5: only type <c>bounce</c> is a hard bounce
/// (<see cref="EmailEvent.HardBounce"/>, which marks the address undeliverable); a bounce without a type stays a plain Failed
/// (<c>bounce</c>).</item>
/// <item>Every event carries its <c>timestamp</c> (Unix seconds) as <see cref="EmailEvent.OccurredAt"/> when it is a usable number.</item>
/// <item><c>dropped</c> → <see cref="EmailEventKind.Dropped"/>, code <c>dropped-{reason}</c> for SendGrid's documented reasons
/// (<see cref="DroppedReasons"/>), plain <c>dropped</c> for anything else (a free-text reason could carry an address).</item>
/// <item><c>spamreport</c> → <see cref="EmailEventKind.SpamReport"/> (code <c>spamreport</c>); <c>unsubscribe</c> /
/// <c>group_unsubscribe</c> → <see cref="EmailEventKind.Unsubscribe"/> / <see cref="EmailEventKind.GroupUnsubscribe"/>.</item>
/// <item><c>open</c>, <c>click</c>, <c>group_resubscribe</c> and anything unknown → null (ignored, no receipt: a provider-side
/// resubscribe is never a CRM opt-in).</item>
/// </list>
/// An event also needs a usable <c>sg_event_id</c> (the dedupe key) and <c>sg_message_id</c> (the provider id: the send's
/// <c>X-Message-Id</c> is its part before the first dot); <c>dp_message_id</c> (our id, from the send's <c>custom_args</c>) is optional.
/// </summary>
public static class SendGridEventTranslator
{
    public const int MaxIdLength = 100;

    /// <summary>The custom arg the send sets to our <c>crm.Message</c> id (32 hex digits); SendGrid flattens it into each event.</summary>
    public const string MessageIdArg = "dp_message_id";

    /// <summary>SendGrid's documented <c>dropped</c> reasons and their slugs.</summary>
    public static readonly IReadOnlyDictionary<string, string> DroppedReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Bounced Address"] = "dropped-bounced-address",
        ["Unsubscribed Address"] = "dropped-unsubscribed-address",
        ["Spam Reporting Address"] = "dropped-spam-reporting-address",
        ["Invalid"] = "dropped-invalid",
        ["Invalid SMTPAPI header"] = "dropped-invalid-smtpapi-header",
        ["Spam Content (if spam checker app enabled)"] = "dropped-spam-content",
        ["Spam Content"] = "dropped-spam-content",
        ["Recipient List over Package Quota"] = "dropped-over-quota",
    };

    /// <summary>The events of a batch (the body's top-level array), or null when the body is not a JSON array.</summary>
    public static IReadOnlyList<JsonElement>? Events(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            return document.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The common event, or null when the element is not a usable event or its kind is one we ignore.</summary>
    public static EmailEvent? Translate(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return null;
        var raw = Text(e, "event")?.Trim().ToLowerInvariant();
        var bounceType = raw == "bounce" ? Text(e, "type")?.Trim() : null;
        EmailEventKind? kind = raw switch
        {
            "processed" => EmailEventKind.Processed,
            "deferred" => EmailEventKind.Deferred,
            "delivered" => EmailEventKind.Delivered,
            "bounce" => string.Equals(bounceType, "blocked", StringComparison.OrdinalIgnoreCase) ? EmailEventKind.Blocked : EmailEventKind.Bounce,
            "dropped" => EmailEventKind.Dropped,
            "spamreport" => EmailEventKind.SpamReport,
            "unsubscribe" => EmailEventKind.Unsubscribe,
            "group_unsubscribe" => EmailEventKind.GroupUnsubscribe,
            _ => null,
        };
        if (kind is not { } k || Id(Text(e, "sg_event_id")) is not { } eventId || ProviderMessageId(Text(e, "sg_message_id")) is not { } providerId)
            return null;
        Guid? ours = Guid.TryParse(Text(e, MessageIdArg)?.Trim() ?? "", out var parsed) && parsed != Guid.Empty ? parsed : null;
        var code = k switch
        {
            EmailEventKind.Bounce => "bounce",
            EmailEventKind.Blocked => "blocked",
            EmailEventKind.Dropped => Text(e, "reason")?.Trim() is { } reason && DroppedReasons.TryGetValue(reason, out var slug) ? slug : "dropped",
            EmailEventKind.SpamReport => "spamreport",
            _ => null,
        };
        return new EmailEvent(ProviderKind.SendGrid, eventId, providerId, ours, k, code)
        {
            HardBounce = k == EmailEventKind.Bounce && string.Equals(bounceType, "bounce", StringComparison.OrdinalIgnoreCase),
            OccurredAt = Timestamp(e),
        };
    }

    /// <summary>The event's <c>timestamp</c> (Unix seconds, a JSON number) as UTC, or null when absent or out of range.</summary>
    private static DateTime? Timestamp(JsonElement e) =>
        e.TryGetProperty("timestamp", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var seconds)
        && seconds is > 0 and < 253_402_300_800 // before year 10000
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;

    /// <summary>The send's <c>X-Message-Id</c> from an event's <c>sg_message_id</c> (its part before the first dot), or null.</summary>
    public static string? ProviderMessageId(string? sgMessageId)
    {
        if (sgMessageId is null)
            return null;
        var dot = sgMessageId.IndexOf('.', StringComparison.Ordinal);
        return Id(dot < 0 ? sgMessageId : sgMessageId[..dot]);
    }

    private static string? Id(string? value) =>
        value?.Trim() is { Length: > 0 and <= MaxIdLength } s && s.All(c => c is > ' ' and < (char)127) ? s : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

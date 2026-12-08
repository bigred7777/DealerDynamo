using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;

namespace DealerPlatform.Crm.Messaging.Twilio;

/// <summary>
/// The callback half of the Twilio adapter (Plan 4 Task 9, spec 7.2): turns a verified Twilio form post into the common events. No CRM logic:
/// the events go to <see cref="Sending.DeliveryCallbackService"/> and <see cref="InboundMessageService"/>. Pure and stateless.
/// <list type="bullet">
/// <item><b>Status</b> (<see cref="Status"/>): <c>MessageSid</c> and <c>MessageStatus</c> (or the legacy <c>SmsSid</c>/<c>SmsStatus</c>);
/// <c>accepted</c>/<c>queued</c>/<c>sending</c>/<c>sent</c> → Sent, <c>delivered</c> → Delivered, <c>undelivered</c>/<c>failed</c> → Failed
/// with <c>ErrorCode</c> (digits only); anything else (<c>receiving</c>, <c>received</c>, <c>read</c>, <c>canceled</c>, ...) is ignored.
/// The dedupe key is <c>MessageSid:MessageStatus</c>; our id is the URL's <c>m</c> (32 hex digits).</item>
/// <item><b>Inbound</b> (<see cref="Inbound"/>): <c>From</c>, <c>To</c>, <c>Body</c>, <c>MessageSid</c>; the dedupe key is the
/// <c>MessageSid</c>.</item>
/// </list>
/// </summary>
public static class TwilioCallbackTranslator
{
    public const int MaxSidLength = 64;
    public const int MaxErrorCodeLength = 16;

    /// <summary>The status event, or null when the form has no usable message id or the status is one we ignore.</summary>
    public static DeliveryStatusChanged? Status(IReadOnlyDictionary<string, string> form, string? ourId)
    {
        ArgumentNullException.ThrowIfNull(form);
        var sid = Sid(Value(form, "MessageSid") ?? Value(form, "SmsSid"));
        var raw = (Value(form, "MessageStatus") ?? Value(form, "SmsStatus"))?.Trim().ToLowerInvariant();
        if (sid is null || raw is null)
            return null;
        DeliveryStatus? status = raw switch
        {
            "accepted" or "queued" or "sending" or "sent" => DeliveryStatus.Sent,
            "delivered" => DeliveryStatus.Delivered,
            "undelivered" or "failed" => DeliveryStatus.Failed,
            _ => null,
        };
        if (status is not { } s)
            return null;
        var code = s == DeliveryStatus.Failed ? ErrorCode(Value(form, "ErrorCode")) : null;
        Guid? id = Guid.TryParseExact(ourId ?? "", "N", out var parsed) ? parsed : null;
        return new DeliveryStatusChanged(ProviderKind.Twilio, sid + ":" + raw, sid, id, s, code);
    }

    /// <summary>The inbound text, or null when the form has no usable message id.</summary>
    public static InboundSmsReceived? Inbound(IReadOnlyDictionary<string, string> form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var sid = Sid(Value(form, "MessageSid") ?? Value(form, "SmsSid"));
        if (sid is null)
            return null;
        return new InboundSmsReceived(ProviderKind.Twilio, sid, new InboundSms(Value(form, "From"), Value(form, "To"), Value(form, "Body") ?? "", sid));
    }

    private static string? Value(IReadOnlyDictionary<string, string> form, string name) => form.TryGetValue(name, out var v) ? v : null;

    private static string? Sid(string? value) =>
        value?.Trim() is { Length: > 0 and <= MaxSidLength } s && s.All(char.IsAsciiLetterOrDigit) ? s : null;

    private static string? ErrorCode(string? value) =>
        value?.Trim() is { Length: > 0 and <= MaxErrorCodeLength } s && s.All(char.IsAsciiDigit) ? s : null;
}

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// One outbound text. <paramref name="MessageId"/> is the <c>crm.Message</c> id (for matching status callbacks, see
/// <see cref="OutboundEmail"/>). Personal data: <see cref="ToString"/> prints the id only.
/// </summary>
public sealed record OutboundSms(Guid MessageId, string From, string To, string Body)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("MessageId = ").Append(MessageId);
        return true;
    }
}

/// <summary>
/// Sends SMS (spec 8). Throwing means "not sent, or not known to be sent", classified as for <see cref="IEmailProvider"/>. Singleton.
/// <para>
/// <b>Provider contract (Plan 4 Task 1, fix round 2, N2).</b> Any failure after the request may have been written (a broken connection
/// while sending or reading the response, a timeout, a failure to parse or map the provider's response, even to a 2xx) must surface as
/// <see cref="Sending.ProviderSendException"/> with <see cref="Sending.ProviderFailureKind.Unknown"/>: the message then stays Sending and is
/// never resent automatically. <see cref="Sending.ProviderFailureKind.Transient"/> is only for failures known to have happened before
/// sending (name resolution, connecting) or for a classified provider status that means "not accepted". Send POSTs must not go through
/// any retrying <c>DelegatingHandler</c>.
/// </para>
/// </summary>
public interface ISmsProvider
{
    Task<ProviderSendResult> SendAsync(OutboundSms sms, CancellationToken ct);
}

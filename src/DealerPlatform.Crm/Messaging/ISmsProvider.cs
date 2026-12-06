namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// One outbound text. <paramref name="MessageId"/> is the <c>crm.Message</c> id (a real provider's idempotency key, see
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

/// <summary>Sends SMS (spec 8; logging stub only in this plan). Throwing means "not sent, try again" (see <see cref="IEmailProvider"/>). Singleton.</summary>
public interface ISmsProvider
{
    Task<ProviderSendResult> SendAsync(OutboundSms sms, CancellationToken ct);
}

namespace DealerPlatform.Crm.Messaging;

/// <summary>What a provider returns for an accepted message: its own id, kept as <c>crm.Message.ProviderMessageId</c> for status callbacks.</summary>
public sealed record ProviderSendResult(string ProviderMessageId);

/// <summary>
/// One outbound email. <paramref name="MessageId"/> is the <c>crm.Message</c> id: a real provider should pass it as its idempotency key
/// so a redelivered send (provider accepted, our commit failed) is deduplicated on its side. Personal data: <see cref="ToString"/>
/// prints the id only.
/// </summary>
/// <param name="HtmlBody">The rendered body (merge values HTML-encoded).</param>
/// <param name="Headers">Extra headers (Task 16: <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c> on marketing email); null for none.
/// Values may carry tokens: a provider may log header names only.</param>
public sealed record OutboundEmail(Guid MessageId, string From, string To, string? Subject, string HtmlBody, IReadOnlyDictionary<string, string>? Headers = null)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("MessageId = ").Append(MessageId);
        return true;
    }
}

/// <summary>
/// Sends email (spec 8: behind an interface; only the logging stub exists in this plan). Throwing means "not sent, try again": the
/// <c>crm-messages</c> consumer lets the exception reach <c>ConsumerHost</c>, which retries the message. Singleton.
/// </summary>
public interface IEmailProvider
{
    Task<ProviderSendResult> SendAsync(OutboundEmail email, CancellationToken ct);
}

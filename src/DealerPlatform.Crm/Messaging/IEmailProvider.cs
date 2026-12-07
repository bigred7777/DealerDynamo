namespace DealerPlatform.Crm.Messaging;

/// <summary>What a provider returns for an accepted message: its own id, kept as <c>crm.Message.ProviderMessageId</c> for status callbacks.</summary>
public sealed record ProviderSendResult(string ProviderMessageId);

/// <summary>
/// One outbound email. <paramref name="MessageId"/> is the <c>crm.Message</c> id: a real provider passes it along so status callbacks can be
/// matched to the message (no provider is assumed to deduplicate; the two-phase send never resends after an unknown outcome, Plan 4
/// Task 1). Personal data: <see cref="ToString"/> prints the id only.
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
/// Sends email (spec 8: behind an interface). Throwing means "not sent": a <see cref="Sending.ProviderSendException"/> says how
/// (Transient, Permanent, OptedOut, Expired); any other exception is treated as Transient (queued again and retried by the host). See
/// <see cref="Sending.MessageSender"/>. Singleton.
/// </summary>
public interface IEmailProvider
{
    Task<ProviderSendResult> SendAsync(OutboundEmail email, CancellationToken ct);
}

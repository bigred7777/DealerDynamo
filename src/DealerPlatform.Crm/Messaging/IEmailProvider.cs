namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// What a provider returns for an accepted message: its own id, kept as <c>crm.Message.ProviderMessageId</c> for status callbacks, and
/// (Plan 4 Task 7) the SMS segment count the provider reported (Twilio <c>num_segments</c>), when it reported one. Null: the meter
/// computes it (<see cref="Sending.SmsSegments"/>). Ignored for email (one unit per message).
/// </summary>
public sealed record ProviderSendResult(string ProviderMessageId, int? Segments = null);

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
    /// <summary>Plan 4 Task 11 (spec 7.8): the From display name, the rooftop's name; null for none.</summary>
    public string? FromName { get; init; }

    /// <summary>
    /// Plan 4 Task 11 (spec 7.8): the Reply-To address, the rooftop's crm inbound email address (<c>integration.InboundAddress</c> stays the
    /// routing truth), so replies reach the existing email intake; null when the rooftop has none.
    /// </summary>
    public string? ReplyTo { get; init; }

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("MessageId = ").Append(MessageId);
        return true;
    }
}

/// <summary>
/// Sends email (spec 8: behind an interface). Throwing means "not sent, or not known to be sent": a
/// <see cref="Sending.ProviderSendException"/> says how (Transient, Permanent, OptedOut, Expired, Unknown); an exception that is not one
/// is classified by <see cref="Sending.MessageSender"/> (timeouts, cancellations, I/O and most HTTP errors are Unknown, the rest
/// Transient). Singleton.
/// <para>
/// <b>Provider contract (Plan 4 Task 1, fix round 2, N2).</b> Any failure after the request may have been written (a broken connection
/// while sending or reading the response, a timeout, a failure to parse or map the provider's response, even to a 2xx) must surface as
/// <see cref="Sending.ProviderSendException"/> with <see cref="Sending.ProviderFailureKind.Unknown"/>: the message then stays Sending and is
/// never resent automatically. <see cref="Sending.ProviderFailureKind.Transient"/> is only for failures known to have happened before
/// sending (name resolution, connecting) or for a classified provider status that means "not accepted". Send POSTs must not go through
/// any retrying <c>DelegatingHandler</c>.
/// </para>
/// </summary>
public interface IEmailProvider
{
    /// <summary>
    /// Sends <paramref name="email"/> on <paramref name="connection"/> (Plan 4 Task 6: the connection the resolver chose;
    /// <see cref="Providers.ProviderConnectionContext.None"/> for the host's Logging provider). An adapter fetches the connection's secret itself.
    /// </summary>
    Task<ProviderSendResult> SendAsync(Providers.ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct);

    /// <summary>
    /// Looks up a send whose outcome is unknown (Plan 4 Task 2, spec 7.1: the send reaper, after the claim's lease): <see cref="SendLookupResult.Found"/>
    /// only for exactly one send matching <paramref name="lookup"/> (sender, recipient, body hash, window), <see cref="SendLookupResult.NotFound"/>
    /// only when the provider can say for certain that there is none, otherwise <see cref="SendLookupResult.Unknown"/>. An exception counts as
    /// Unknown. Idempotent GET only (retries allowed). The default answers Unknown, which never resends: the reaper fails the email as
    /// <c>send-outcome-unknown</c> after the grace.
    /// </summary>
    Task<SendLookupResult> LookupAsync(Providers.ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
        Task.FromResult<SendLookupResult>(new SendLookupResult.Unknown());
}

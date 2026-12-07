namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// One outbound text. <paramref name="MessageId"/> is the <c>crm.Message</c> id (for matching status callbacks, see
/// <see cref="OutboundEmail"/>), or a <c>crm.SystemSmsRequest</c> id for a system text. <paramref name="ValidityPeriodSeconds"/> (Plan 4
/// Task 9, spec 7.1): how long the provider may keep the text queued, the seconds left before the recipient's quiet hours (computed by
/// <see cref="Sending.MessageSender"/>, at least 60); null for no limit (system texts). Personal data: <see cref="ToString"/> prints the id only.
/// </summary>
public sealed record OutboundSms(Guid MessageId, string From, string To, string Body, int? ValidityPeriodSeconds = null)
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
    /// <summary>
    /// Sends <paramref name="sms"/> on <paramref name="connection"/> (Plan 4 Task 6: the connection the resolver chose;
    /// <see cref="Providers.ProviderConnectionContext.None"/> for the host's Logging provider). An adapter fetches the connection's secret itself.
    /// </summary>
    Task<ProviderSendResult> SendAsync(Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct);

    /// <summary>
    /// Looks up a send whose outcome is unknown (Plan 4 Task 2, spec 7.1: the send reaper, after the claim's lease): <see cref="SendLookupResult.Found"/>
    /// only for exactly one send matching <paramref name="lookup"/> (sender, recipient, body hash, window), <see cref="SendLookupResult.NotFound"/>
    /// only when the provider can say for certain that there is none, otherwise <see cref="SendLookupResult.Unknown"/>. An exception counts as
    /// Unknown. Idempotent GET only (retries allowed). The default answers Unknown, which never resends: the reaper fails the text as
    /// <c>send-outcome-unknown</c> after the grace.
    /// </summary>
    Task<SendLookupResult> LookupAsync(Providers.ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
        Task.FromResult<SendLookupResult>(new SendLookupResult.Unknown());
}

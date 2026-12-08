namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// What the send reaper asks a provider about one send whose outcome is unknown (Plan 4 Task 2, spec 7.1): our id
/// (<c>crm.Message</c> or <c>crm.SystemSmsRequest</c>), the sender and recipient, the SHA-256 of the body as it was claimed, and the window
/// the send must fall in (UTC). Personal data: <see cref="ToString"/> prints the id and the window only.
/// </summary>
public sealed record SendLookup(Guid MessageId, string From, string To, byte[] BodyHash, DateTime SentAfterUtc, DateTime SentBeforeUtc)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("MessageId = ").Append(MessageId).Append(", SentAfterUtc = ").Append(SentAfterUtc.ToString("O"))
            .Append(", SentBeforeUtc = ").Append(SentBeforeUtc.ToString("O"));
        return true;
    }
}

/// <summary>
/// A provider's answer to a <see cref="SendLookup"/>: <see cref="Found"/> (exactly one matching send: its provider id),
/// <see cref="NotFound"/> (clearly none in the window) or <see cref="Unknown"/> (ambiguous, not supported, or the lookup failed).
/// </summary>
public abstract record SendLookupResult
{
    private SendLookupResult()
    {
    }

    /// <summary>Exactly one send matched.</summary>
    public sealed record Found(string ProviderMessageId) : SendLookupResult;

    /// <summary>Clearly no send in the window.</summary>
    public sealed record NotFound : SendLookupResult;

    /// <summary>Cannot tell: several matches, no lookup available, or the lookup failed.</summary>
    public sealed record Unknown : SendLookupResult;
}

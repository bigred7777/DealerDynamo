using DealerPlatform.Data;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// One committed claim of an outbound message (Plan 4 Task 1): the message is <see cref="DeliveryStatus.Sending"/> with
/// <see cref="Message.SendAttempt"/> = <see cref="Attempt"/>, and this carries what the provider call needs. Personal data:
/// <see cref="ToString"/> prints the message id and attempt only.
/// </summary>
/// <param name="Headers">Email only: extra headers (RFC 8058 one-click unsubscribe); null for none.</param>
public sealed record SendClaim(
    Guid MessageId, int Attempt, ContactChannel Channel, string From, string To, string? Subject, string Body,
    IReadOnlyDictionary<string, string>? Headers, DateTime LeaseUntil)
{
    /// <summary>Opens a new context for the claim's tenant (on the claim context's options) to record the outcome in.</summary>
    internal Func<PlatformDbContext> OpenContext { get; init; } = () => throw new InvalidOperationException("The claim has no context to record its outcome in.");

    /// <summary>How many leads the claim recorded a first response on (for the log line).</summary>
    internal int FirstResponses { get; init; }

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("MessageId = ").Append(MessageId).Append(", Attempt = ").Append(Attempt);
        return true;
    }
}

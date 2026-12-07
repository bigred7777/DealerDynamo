using DealerPlatform.Crm.Messaging.Providers;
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

    /// <summary>
    /// SMS only (Plan 4 Task 9, spec 7.1): the seconds left before the recipient's quiet hours at the claim (at least
    /// <see cref="SendOptions.MinValidityPeriod"/>), passed to the provider as the validity period; null for email.
    /// </summary>
    public int? ValidityPeriodSeconds { get; init; }

    /// <summary>Email only (Plan 4 Task 11, spec 7.8): the From display name (the rooftop's name).</summary>
    public string? FromName { get; init; }

    /// <summary>Email only (Plan 4 Task 11, spec 7.8): the Reply-To, the rooftop's crm inbound email address; null when it has none.</summary>
    public string? ReplyTo { get; init; }

    /// <summary>The provider connection the claim's gate resolved (Plan 4 Task 6); <see cref="ProviderConnectionContext.None"/> for the Logging provider.</summary>
    public ProviderConnectionContext Connection { get; init; } = ProviderConnectionContext.None;

    /// <summary>The SMS provider for <see cref="Connection"/> (SMS claims).</summary>
    internal ISmsProvider? Sms { get; init; }

    /// <summary>The email provider for <see cref="Connection"/> (email claims).</summary>
    internal IEmailProvider? Email { get; init; }

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("MessageId = ").Append(MessageId).Append(", Attempt = ").Append(Attempt);
        return true;
    }
}

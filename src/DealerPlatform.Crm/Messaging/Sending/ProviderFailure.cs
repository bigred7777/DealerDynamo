namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// How a provider refused a send (Plan 4 Task 1, spec 7.1). Each provider adapter maps its own errors to one of these.
/// <list type="bullet">
/// <item><see cref="Transient"/>: not sent, try again later (the message goes back to Queued and the host retries).</item>
/// <item><see cref="Permanent"/>: never deliverable as it stands (invalid number, landline): the message is Failed.</item>
/// <item><see cref="OptedOut"/>: the recipient opted out at the carrier or provider (Twilio 21610): Failed, and a CRM OptOut is recorded
/// (source <see cref="MessageSender.ProviderOptOutSource"/>).</item>
/// <item><see cref="Expired"/>: the provider could not deliver in time (the validity period ran out before quiet hours): Failed
/// (<c>expired-quiet-hours</c>).</item>
/// <item><see cref="Unknown"/> (fix round 1, ruling R3): the provider may or may not have accepted it (a timeout, a connection lost after
/// the request may have been sent). Nothing is recorded: the message stays Sending and the reaper settles it; never resent automatically.</item>
/// </list>
/// </summary>
public enum ProviderFailureKind { Transient, Permanent, OptedOut, Expired, Unknown }

/// <summary>
/// A provider's classified refusal of one send. <see cref="Code"/> is a short slug such as <c>twilio-21610</c>: it goes into the
/// timeline note and the logs, so it never carries personal data (no number, address, body or provider message text). An exception a
/// provider throws that is not one of these is classified by <see cref="MessageSender"/> (Unknown for timeouts, cancellations, I/O and
/// most HTTP errors; Transient otherwise).
/// <para>
/// <b>Adapter contract (fix round 2, N2).</b> Throw <see cref="ProviderFailureKind.Unknown"/> for any failure after the request may have
/// been written, including parsing or mapping the provider's response (even a 2xx). Throw <see cref="ProviderFailureKind.Transient"/> only
/// for failures known to have happened before sending, or for a classified provider status that means "not accepted". Send POSTs must not
/// go through any retrying <c>DelegatingHandler</c>.
/// </para>
/// </summary>
public sealed class ProviderSendException : Exception
{
    /// <summary>The longest <see cref="Code"/> kept; a longer one is cut.</summary>
    public const int MaxCodeLength = 64;

    public ProviderSendException(ProviderFailureKind kind, string code)
        : this(kind, code, null)
    {
    }

    public ProviderSendException(ProviderFailureKind kind, string code, Exception? innerException)
        : base(Describe(kind, code), innerException)
    {
        Kind = kind;
        Code = Normalize(code);
    }

    public ProviderFailureKind Kind { get; }

    public string Code { get; }

    private static string Normalize(string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var trimmed = code.Trim();
        return trimmed.Length > MaxCodeLength ? trimmed[..MaxCodeLength] : trimmed;
    }

    private static string Describe(ProviderFailureKind kind, string code) => $"The provider refused the send ({kind}: {Normalize(code)}).";
}

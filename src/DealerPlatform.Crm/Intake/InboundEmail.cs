namespace DealerPlatform.Crm.Intake;

/// <summary>
/// Where <c>integration.usp_ResolveInbound</c> routed an inbound message: the tenant, rooftop and <c>integration.InboundAddress</c>
/// row, the address that matched (normalised, lower-case) and that row's <c>Purpose</c> (<c>leads</c>, <c>crm</c>, ...), read as the
/// tenant after resolving. The only source of the tenant for public intake: never a header or the body.
/// </summary>
public sealed record InboundRouteResult(Guid TenantId, Guid RooftopId, Guid InboundAddressId, string Address, string Purpose)
{
    /// <summary>Ids and purpose; never the address (for a Webhook it is the ADF bearer token).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("TenantId = ").Append(TenantId).Append(", RooftopId = ").Append(RooftopId).Append(", InboundAddressId = ").Append(InboundAddressId)
            .Append(", Purpose = ").Append(Purpose);
        return true;
    }
}

/// <summary>
/// An inbound email, reduced to what CRM needs (Plan 3 Task 8, ruling R4). Personal data: never log an instance.
/// </summary>
/// <param name="From">The first From mailbox's address, lower-cased, or null.</param>
/// <param name="To">Every recipient address found (To, Cc and delivery headers), lower-cased, de-duplicated, in order.</param>
/// <param name="Subject">The subject, or null.</param>
/// <param name="TextBody">The text/plain body, or the HTML body converted to text (tags, scripts and styles removed), or null.</param>
/// <param name="MessageId">The Message-Id header (without angle brackets), or null.</param>
public sealed record InboundEmail(string? From, IReadOnlyList<string> To, string? Subject, string? TextBody, string? MessageId)
{
    /// <summary>Shape only (final review): addresses, subject, body and message id are personal data.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Recipients = ").Append(To.Count).Append(", HasBody = ").Append(TextBody is not null);
        return true;
    }
}

/// <summary>
/// Handles an inbound email routed to an address whose <c>Purpose</c> is <c>crm</c> (replies and conversations, Task 12). Called by
/// <c>POST /webhooks/email/inbound</c> after the signature is verified and the route resolved; the endpoint answers 202 once this
/// returns. Scoped: one per request. The API registers <c>CrmInboundEmailHandler</c> (Task 12). A transient exception (SQL transient
/// error, timeout) makes the endpoint answer 503 so the mail relay retries; any other exception (and
/// <c>InboundMessageRejectedException</c>) is stored in <c>crm.InboundFailure</c> and answered 202, so it never loops.
/// </summary>
public interface IInboundEmailHandler
{
    Task HandleAsync(InboundEmail email, InboundRouteResult route, CancellationToken ct);
}

/// <summary>
/// The <c>integration.InboundAddress.Purpose</c> values public intake understands (R27). Matched exactly, case-insensitively; any
/// other value routes nowhere (the email is acknowledged and dropped, counted as <c>email_unrouted{reason=purpose}</c>).
/// </summary>
public static class InboundPurposes
{
    /// <summary>ADF lead intake.</summary>
    public const string Leads = "leads";

    /// <summary>CRM conversations: handed to <see cref="IInboundEmailHandler"/>.</summary>
    public const string Crm = "crm";

    public static bool IsLeads(string? purpose) => string.Equals(purpose, Leads, StringComparison.OrdinalIgnoreCase);

    public static bool IsCrm(string? purpose) => string.Equals(purpose, Crm, StringComparison.OrdinalIgnoreCase);
}

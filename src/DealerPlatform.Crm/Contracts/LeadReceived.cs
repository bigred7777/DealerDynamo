using DealerPlatform.Data.Crm;

namespace DealerPlatform.Crm.Contracts;

/// <summary>
/// Payload version 1 of <c>crm.lead.received</c>. Produced by ADF intake (Task 8, via <c>AdfLead.ToLeadReceived</c>) and by the
/// website (Plan 4); consumed by lead processing (Task 7). Carries personal data: never log an instance.
/// <para>
/// <see cref="ReceivedAt"/> (added in Task 7, optional so existing producers stay valid) is when the provider says the customer made the
/// inquiry (ADF <c>requestdate</c>), in UTC; processing uses it for <c>Lead.ReceivedAt</c>, never later than the intake time, and falls
/// back to the intake time when it is null.
/// </para>
/// </summary>
public record LeadReceived(
    int Version,
    Guid RawPayloadId,
    Guid RooftopId,
    string SourceName,
    LeadSourceCategory Category,
    LeadType Type,
    string? ProviderLeadId,
    LeadPerson Person,
    DesiredVehicle? Vehicle,
    string? TradeIn,
    string? Comments,
    Guid? FormSubmissionId,
    LeadConsent? Consent,
    DateTime? ReceivedAt = null)
{
    public const int CurrentVersion = 1;
    public const string RoutingKey = "crm.lead.received";

    /// <summary>Ids and shape only (final review): the person, consent text and comments are personal data.</summary>
    protected virtual bool PrintMembers(System.Text.StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append("Version = ").Append(Version).Append(", RawPayloadId = ").Append(RawPayloadId).Append(", RooftopId = ").Append(RooftopId)
            .Append(", Category = ").Append(Category).Append(", Type = ").Append(Type).Append(", FormSubmissionId = ").Append(FormSubmissionId)
            .Append(", HasConsent = ").Append(Consent is not null);
        return true;
    }
}

/// <summary>Email is lower-cased and Phone is E.164 (<c>ContactPoints</c>), or null.</summary>
public record LeadPerson(string? FirstName, string? LastName, string? Email, string? Phone, string? PostalCode)
{
    /// <summary>Which fields are present, never their values (final review).</summary>
    protected virtual bool PrintMembers(System.Text.StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append("HasName = ").Append(FirstName is not null || LastName is not null).Append(", HasEmail = ").Append(Email is not null)
            .Append(", HasPhone = ").Append(Phone is not null);
        return true;
    }
}

public record DesiredVehicle(int? Year, string? Make, string? Model, string? Trim, string? Vin, string? StockNumber, bool? IsNew);

/// <summary>
/// A lead's consent. <see cref="IpAddress"/> and <see cref="CertificateRef"/> (Plan 4 Task 8, optional so existing producers and stored
/// payloads stay valid) are a third-party provider's proof of consent: with <see cref="TextShown"/> (the disclosure) they become a
/// <c>crm.ConsentEvidence</c> row when ADF intake records the consent.
/// </summary>
public record LeadConsent(
    ContactChannel Channel, string ContactPoint, string TextShown, DateTime CapturedAt, string? IpAddress = null, string? CertificateRef = null)
{
    /// <summary>The channel, time and which proof is present only, never the contact point, the text shown or the proof itself (final review).</summary>
    protected virtual bool PrintMembers(System.Text.StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append("Channel = ").Append(Channel).Append(", CapturedAt = ").Append(CapturedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture))
            .Append(", HasIpAddress = ").Append(IpAddress is not null).Append(", HasCertificateRef = ").Append(CertificateRef is not null);
        return true;
    }
}

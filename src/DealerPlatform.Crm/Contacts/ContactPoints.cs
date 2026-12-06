using PhoneNumbers;

namespace DealerPlatform.Crm.Contacts;

/// <summary>
/// Contact-point normalisation (global constraint). Matching, uniqueness checks and consent always use these values, never the raw
/// input: phones as E.164 (libphonenumber, region <c>US</c> unless told otherwise), emails trimmed and lower-cased (invariant).
/// </summary>
public static class ContactPoints
{
    /// <summary>RFC 5321's limit on a forward path's address (and the length of <c>CustomerEmail.Address</c> we accept).</summary>
    public const int MaxEmailLength = 254;

    private static readonly PhoneNumberUtil Phones = PhoneNumberUtil.GetInstance();

    /// <summary>
    /// The number in E.164 (<c>+15551234567</c>), or null when it cannot be a phone number of <paramref name="region"/> (or, with a
    /// leading <c>+</c>, of its own country). An extension (<c>x12</c>) is dropped: E.164 has none.
    /// <para>
    /// "Possible" (the right length for the country), not "valid": libphonenumber's validity check rejects numbers that are not
    /// assigned today, such as the 555 exchange and a central-office code starting with 1, which real lead sources and tests use. The
    /// 7-digit "local only" form is refused: it has no area code.
    /// </para>
    /// </summary>
    public static string? NormalizePhone(string raw, string region = "US")
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64)
            return null;
        try
        {
            var number = Phones.Parse(raw, region);
            return Phones.IsPossibleNumberWithReason(number) == PhoneNumberUtil.ValidationResult.IS_POSSIBLE
                ? Phones.Format(number, PhoneNumberFormat.E164)
                : null;
        }
        catch (NumberParseException)
        {
            return null;
        }
    }

    /// <summary>
    /// Trimmed and lower-cased with the invariant culture, or null when there is no <c>@</c> or the result is longer than
    /// <see cref="MaxEmailLength"/> characters. Deliberately no further validation (no DNS, no RFC 5322 parsing): the address
    /// is a key for matching and consent, and a mail provider rejects what is undeliverable.
    /// </summary>
    public static string? NormalizeEmail(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var email = raw.Trim().ToLowerInvariant();
        return email.Length <= MaxEmailLength && email.Contains('@', StringComparison.Ordinal) ? email : null;
    }
}

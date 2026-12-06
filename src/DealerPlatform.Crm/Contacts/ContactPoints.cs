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
    /// 7-digit "local only" form is refused: it has no area code. Junk numbers are refused too (see <see cref="IsJunk"/>).
    /// </para>
    /// </summary>
    public static string? NormalizePhone(string raw, string region = "US")
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64)
            return null;
        try
        {
            var number = Phones.Parse(raw, region);
            return Phones.IsPossibleNumberWithReason(number) == PhoneNumberUtil.ValidationResult.IS_POSSIBLE && !IsJunk(number)
                ? Phones.Format(number, PhoneNumberFormat.E164)
                : null;
        }
        catch (NumberParseException)
        {
            return null;
        }
    }

    /// <summary>
    /// Numbers no real person has (R16): a national number that is one digit repeated (<c>000 000 0000</c>, <c>777 777 7777</c>),
    /// and, in the North American plan (+1), an area code or exchange starting with 0 or 1, which NANP never assigns. The 555 area
    /// code (fictional numbers, used by tests and demo data) is exempt from the exchange rule, so <c>(555) 123-4567</c> stays valid.
    /// </summary>
    private static bool IsJunk(PhoneNumber number)
    {
        // NationalNumber is numeric, so leading zeros are lost: a NANP number always has 10 digits, so pad it back; elsewhere ask
        // libphonenumber for the national significant number (which keeps a meaningful leading zero, e.g. Italy).
        var national = number.CountryCode == 1
            ? number.NationalNumber.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(10, '0')
            : Phones.GetNationalSignificantNumber(number);
        if (national.Length > 1 && national.All(c => c == national[0]))
            return true;
        if (number.CountryCode != 1 || national.Length != 10)
            return false;
        var areaCode = national[..3];
        var exchange = national[3..6];
        return areaCode[0] is '0' or '1' || (areaCode != "555" && exchange[0] is '0' or '1');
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

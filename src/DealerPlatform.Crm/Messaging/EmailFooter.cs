using System.Net;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The CAN-SPAM footer of commercial email (Task 16; final review I3 extended it from campaigns to automated cadence email): who sends
/// it, the rooftop's postal address (<see cref="PostalAddressKey"/>, the rooftop's setting, else the tenant's) and the recipient's
/// unsubscribe link. <see cref="MessageService.QueueAsync"/> appends it to every <c>Automated</c> and <c>Marketing</c> email (and stores
/// the link for the RFC 8058 headers); no caller builds it.
/// </summary>
public static class EmailFooter
{
    /// <summary>The setting (rooftop row, then tenant) holding the postal address printed in commercial email footers (CAN-SPAM).</summary>
    public const string PostalAddressKey = DealerPlatform.Settings.SettingKeys.PostalAddress;

    /// <summary>Refusal reason: the rooftop has no effective <see cref="PostalAddressKey"/>.</summary>
    public const string PostalAddressMissing = "postal-address-missing";

    /// <summary>Refusal reason: this host cannot issue unsubscribe links (no signing key or public base URL).</summary>
    public const string UnsubscribeKeyMissing = "unsubscribe-key-missing";

    /// <summary>The footer for one recipient. Every part is HTML-encoded.</summary>
    public static string Html(string? rooftopName, string? postalAddress, string unsubscribeLink) =>
        Start(rooftopName, postalAddress) + $"<a href=\"{WebUtility.HtmlEncode(unsubscribeLink)}\">Unsubscribe</a> from these emails.</p>";

    /// <summary>
    /// The longest footer a recipient can get: <paramref name="linkLength"/> is every link's length
    /// (<c>UnsubscribeTokens.LinkLength</c>). Campaign scheduling adds it to the template body against <c>MaxEmailLength</c>.
    /// </summary>
    public static int Length(string? rooftopName, string? postalAddress, int linkLength) =>
        Html(rooftopName, postalAddress, new string('x', linkLength)).Length;

    private static string Start(string? rooftopName, string? postalAddress)
    {
        var sender = string.IsNullOrWhiteSpace(rooftopName) ? "us" : WebUtility.HtmlEncode(rooftopName.Trim());
        var address = string.IsNullOrWhiteSpace(postalAddress) ? "" : "<br>" + WebUtility.HtmlEncode(postalAddress.Trim());
        return $"<hr><p style=\"font-size:12px;color:#666666\">You are receiving this email from {sender}.{address}<br>";
    }
}

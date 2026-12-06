using System.Text;
using MimeKit;
using MimeKit.Text;

namespace DealerPlatform.Crm.Intake;

/// <summary>
/// What <see cref="MimeLeadExtractor.Extract"/> finds in an inbound email. Deconstructs as
/// <c>(recipients, adfXml, textBody)</c>. Personal data: never log an instance.
/// </summary>
/// <param name="Recipients">Envelope delivery headers (<c>Delivered-To</c>, <c>X-Original-To</c>) first, then To and Cc; lower-cased,
/// de-duplicated, at most <see cref="MimeLeadExtractor.MaxRecipients"/>.</param>
/// <param name="AdfXml">The ADF document as text, or null when the message carries none.</param>
/// <param name="TextBody">The text/plain body, else the HTML body converted to text; null when there is neither.</param>
public sealed record MimeLeadExtract(IReadOnlyList<string> Recipients, string? AdfXml, string? TextBody)
{
    /// <summary>
    /// The ADF bytes to store and parse: an XML part's decoded content exactly as sent (its own encoding declaration applies), or the
    /// UTF-8 bytes of the trimmed text body when the ADF is the body. Null when <see cref="AdfXml"/> is.
    /// </summary>
    public byte[]? AdfBytes { get; init; }
}

/// <summary>
/// Pulls the routing and lead content out of a parsed inbound email (Plan 3 Task 8). The ADF comes from the first part whose type is
/// <c>application/xml</c> or <c>text/xml</c> (attachment or inline), else from a text/plain body whose trimmed text starts with
/// <c>&lt;?xml</c> or <c>&lt;adf</c>. Nothing is written to disk: the message is parsed in memory and attachments are only decoded
/// when they are XML. Never throws for odd input except <see cref="FormatException"/> from an HTML body nested deeper than
/// <see cref="MaxHtmlDepth"/> (the caller treats it as having no text body).
/// </summary>
public static class MimeLeadExtractor
{
    /// <summary>Recipients examined at most (each one costs a routing lookup).</summary>
    public const int MaxRecipients = 20;

    /// <summary>Longest text body kept, in characters (an HTML body's text is cut there too).</summary>
    public const int MaxTextLength = 100_000;

    public const int MaxHtmlDepth = 256;

    private static readonly string[] DeliveryHeaders = ["Delivered-To", "X-Original-To"];

    public static MimeLeadExtract Extract(MimeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var text = TextBody(message);
        var (adfXml, adfBytes) = AdfFromParts(message);
        if (adfXml is null && message.TextBody is { } plain && LooksLikeAdf(plain))
        {
            adfXml = plain.Trim();
            adfBytes = Encoding.UTF8.GetBytes(adfXml);
        }

        return new MimeLeadExtract(Recipients(message), adfXml, text) { AdfBytes = adfBytes };
    }

    private static bool LooksLikeAdf(string text)
    {
        var t = text.AsSpan().Trim();
        return t.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) || t.StartsWith("<adf", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> Recipients(MimeMessage message)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        void Add(IEnumerable<MailboxAddress> mailboxes)
        {
            foreach (var mailbox in mailboxes)
            {
                if (result.Count >= MaxRecipients) return;
                var address = mailbox.Address?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(address) && address.Length <= 320 && seen.Add(address))
                    result.Add(address);
            }
        }

        foreach (var name in DeliveryHeaders)
        {
            foreach (var header in message.Headers.Where(h => h.Field.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                if (InternetAddressList.TryParse(header.Value, out var list))
                    Add(list.Mailboxes);
            }
        }
        Add(message.To.Mailboxes);
        Add(message.Cc.Mailboxes);
        return result;
    }

    private static (string? Xml, byte[]? Bytes) AdfFromParts(MimeMessage message)
    {
        foreach (var part in message.BodyParts.OfType<MimePart>())
        {
            var type = part.ContentType;
            if (!(type.IsMimeType("application", "xml") || type.IsMimeType("text", "xml")) || part.Content is null)
                continue;
            using var decoded = new MemoryStream();
            part.Content.DecodeTo(decoded);
            var bytes = decoded.ToArray();
            return (Decode(bytes, type.Charset), bytes);
        }
        return (null, null);
    }

    /// <summary>Text for display and sniffing only: a BOM wins, then the part's charset, then UTF-8 (lenient).</summary>
    private static string Decode(byte[] bytes, string? charset)
    {
        Encoding encoding = Encoding.UTF8;
        if (!string.IsNullOrEmpty(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
            }
        }
        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string? TextBody(MimeMessage message)
    {
        if (message.TextBody is { } plain)
            return Cap(plain);
        if (message.HtmlBody is not { } html)
            return null;
        try
        {
            var converter = new HtmlToText { MaxElementDepth = MaxHtmlDepth, OutputLinkUrls = false, OutputImageAltText = false };
            return Cap(converter.Convert(html));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Cap(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength];
}

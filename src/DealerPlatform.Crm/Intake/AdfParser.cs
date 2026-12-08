using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Crm.Intake;

/// <summary>
/// What an ADF 1.0 prospect yields. Holds everything the mapping extracts, so Task 7 can build a <see cref="LeadReceived"/> from
/// it plus the resolved rooftop and the raw payload id. Personal data: never log an instance.
/// </summary>
/// <param name="RequestDate">prospect/requestdate in UTC (a value without an offset is taken as UTC); null when absent or unparseable.</param>
/// <param name="VendorName">vendor/vendorname: the rooftop hint the caller resolves to a rooftop.</param>
/// <param name="SourceName">provider/name, or null (ToLeadReceived falls back to "ADF").</param>
/// <param name="ProviderLeadId">The provider's id: "{source}:{id}" when the id element has a source attribute, else the bare id.</param>
/// <param name="TradeIn">Text for the vehicle with interest="trade-in" ("2015 Hondo Civix EX"), or null.</param>
/// <param name="Warnings">Short codes, never input text. Currently only <c>multiple-prospects</c>.</param>
/// <param name="Consent">The provider's consent fields (Plan 4 Task 8), or null when the prospect carries none.</param>
public sealed record AdfLead(
    DateTime? RequestDate,
    string? VendorName,
    string? SourceName,
    string? ProviderLeadId,
    LeadPerson Person,
    DesiredVehicle? Vehicle,
    string? TradeIn,
    string? Comments,
    IReadOnlyList<string> Warnings,
    AdfConsent? Consent = null)
{
    /// <summary>
    /// The lead for processing. Plan 4 Task 8: a <see cref="Consent"/> with a disclosure text becomes an SMS <see cref="LeadConsent"/> for the
    /// prospect's phone (captured at the consent's date, else the request date, else when processed), carrying the IP address and certificate
    /// reference as proof; lead processing records it as <c>ThirdPartyLead</c>. No disclosure, or no phone: no consent, as before.
    /// </summary>
    public LeadReceived ToLeadReceived(
        Guid rawPayloadId, Guid rooftopId, LeadSourceCategory category = LeadSourceCategory.Internet, LeadType type = LeadType.Sales) =>
        new(LeadReceived.CurrentVersion, rawPayloadId, rooftopId, SourceName ?? "ADF", category, type, ProviderLeadId, Person,
            Vehicle, TradeIn, Comments, FormSubmissionId: null,
            Consent: Consent is { Disclosure: { } text } && Person.Phone is { } phone
                ? new LeadConsent(ContactChannel.Sms, phone, text, Consent.CapturedAt ?? RequestDate ?? default, Consent.IpAddress, Consent.CertificateRef)
                : null,
            ReceivedAt: RequestDate);

    /// <summary>Shape only (final review): the person, trade-in and comments are personal data.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("HasRequestDate = ").Append(RequestDate is not null).Append(", Warnings = ").Append(Warnings.Count);
        return true;
    }
}

/// <summary>
/// A provider's consent fields on an ADF prospect (Plan 4 Task 8). ADF 1.0 defines none, so they come from a provider extension element
/// (<c>&lt;consent&gt;</c>, or <c>&lt;tcpa&gt;</c>, under <c>customer</c> or <c>prospect</c>) or a tagged <c>comments</c> line; see
/// <see cref="AdfParser"/>. Personal data (the IP address): never log an instance.
/// </summary>
/// <param name="Disclosure">The disclosure text the consumer was shown, or null.</param>
/// <param name="IpAddress">The consumer's IP address (validated, normalised), or null.</param>
/// <param name="CertificateRef">A third-party consent-certificate reference, or null.</param>
/// <param name="CapturedAt">When the consumer agreed (UTC), or null.</param>
public sealed record AdfConsent(string? Disclosure, string? IpAddress, string? CertificateRef, DateTime? CapturedAt)
{
    /// <summary>Which fields are present, never their values.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("HasDisclosure = ").Append(Disclosure is not null).Append(", HasIpAddress = ").Append(IpAddress is not null)
            .Append(", HasCertificateRef = ").Append(CertificateRef is not null);
        return true;
    }
}

public abstract record AdfParseResult
{
    public sealed record Ok(AdfLead Lead) : AdfParseResult;

    /// <summary>A short, fixed reason code (<c>xml</c>, <c>encoding</c>, <c>doctype</c>, <c>too-large</c>, <c>no-contact-point</c>). Never input text.</summary>
    public sealed record Rejected(string Reason) : AdfParseResult;
}

/// <summary>
/// Safe parser for ADF/XML 1.0 lead payloads from third parties. Never throws for bad input: every failure is a
/// <see cref="AdfParseResult.Rejected"/> with a fixed reason code. DTDs and entities are refused outright (XXE, billion laughs).
/// Element and attribute names are matched case-insensitively.
/// <para>
/// <b>Consent (Plan 4 Task 8).</b> ADF 1.0 has no consent element, so providers that pass TCPA consent use an extension. Recognised: a
/// <c>&lt;consent&gt;</c> (or <c>&lt;tcpa&gt;</c>) element under <c>customer</c> (first) or <c>prospect</c>, with children
/// <c>disclosure</c> (or <c>text</c>), <c>ipaddress</c> (or <c>ip</c>), <c>certificate</c> (or <c>certificateref</c>) and <c>date</c>. When it
/// gives no disclosure, a line of <c>customer/comments</c> starting with <c>TCPA:</c> or <c>Consent:</c> (any case) is taken as the
/// disclosure, but then (final fix wave F11) without proof: the IP address and certificate are dropped. An IP address that does not parse is dropped. Nothing found: <see cref="AdfLead.Consent"/> is null, so no consent is
/// recorded and none is eligible.
/// </para>
/// </summary>
public static class AdfParser
{
    public const int MaxDisclosureLength = 2000;
    public const int MaxCertificateRefLength = 200;
    public const int MaxIpAddressLength = 45;

    // Lead.cs / Customer.cs configure no length for these columns (nvarchar(max)), so the caps below are defensive choices, not column
    // sizes. Where a column does have a size, the cap equals it: TradeInDescription 500, CustomerAddress.PostalCode 20,
    // CustomerEmail.Address 320 (NormalizeEmail already limits to 254).
    public const int MaxNameLength = 100;
    public const int MaxMakeModelTrimLength = 100;
    public const int MaxVinLength = 32;
    public const int MaxStockLength = 50;
    public const int MaxPostalCodeLength = 20;
    public const int MaxTradeInLength = 500;
    public const int MaxCommentsLength = 4000;
    public const int MaxSourceNameLength = 100;
    public const int MaxProviderLeadIdLength = 100;
    public const int MaxVendorNameLength = 200;

    public const long DefaultMaxBytes = 1_048_576;

    /// <summary>Longest element nesting accepted (ADF is about 5 deep). Deeper documents are rejected as <c>xml</c> before any tree is built.</summary>
    public const int MaxDepth = 32;

    /// <summary>At most this many <c>name</c>, <c>email</c> and <c>phone</c> elements per contact are examined (bounds parse cost on hostile input).</summary>
    public const int MaxContactElements = 10;

    /// <summary>
    /// Parses an ADF payload. Never throws (except <see cref="OutOfMemoryException"/>): any failure is a <see cref="AdfParseResult.Rejected"/>.
    /// Reasons: <c>io</c> when reading the stream fails (including timeouts, cancellation, or a synchronous read the host forbids);
    /// <c>xml</c> for any other unexpected failure. Callers should pass a buffered, synchronously readable stream (for example a
    /// <see cref="MemoryStream"/> filled asynchronously from <c>Request.Body</c>, or <c>EnableBuffering</c>): Kestrel's body stream
    /// refuses synchronous reads, which this method would report as <c>io</c>.
    /// </summary>
    public static AdfParseResult Parse(Stream xml, long maxBytes = DefaultMaxBytes)
    {
        byte[]? bytes;
        try
        {
            bytes = ReadBounded(xml, maxBytes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AdfParseResult.Rejected("io");
        }
        if (bytes is null)
            return new AdfParseResult.Rejected("too-large");
        try
        {
            return ParseBytes(bytes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AdfParseResult.Rejected("xml");
        }
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> bytes; null when the stream holds more. Never buffers more than max + 1.</summary>
    private static byte[]? ReadBounded(Stream input, long maxBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        long total = 0;
        int n;
        while ((n = input.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += n;
            if (total > maxBytes)
                return null;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    private static AdfParseResult ParseBytes(byte[] bytes)
    {
        XDocument doc;
        try
        {
            var normalized = NormalizeDeclaration(bytes);
            // Pre-pass: reject deep documents before the recursive XDocument machinery sees them.
            using (var scan = CreateReader(bytes, normalized))
            {
                while (scan.Read())
                {
                    if (scan.Depth > MaxDepth)
                        return new AdfParseResult.Rejected("xml");
                }
            }
            using var reader = CreateReader(bytes, normalized);
            doc = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException)
        {
            return new AdfParseResult.Rejected(Classify(bytes));
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return new AdfParseResult.Rejected("encoding");
        }

        var root = doc.Root;
        if (root is null || !Is(root, "adf"))
            return new AdfParseResult.Rejected("xml");
        var prospects = root.Elements().Where(e => Is(e, "prospect")).ToList();
        if (prospects.Count == 0)
            return new AdfParseResult.Rejected("xml");

        var warnings = new List<string>();
        if (prospects.Count > 1)
            warnings.Add("multiple-prospects");
        return Map(prospects[0], warnings);
    }

    private static XmlReader CreateReader(byte[] bytes, string? normalizedText)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = true,
        };
        return normalizedText is null
            ? XmlReader.Create(new MemoryStream(bytes), settings)
            : XmlReader.Create(new StringReader(normalizedText), settings);
    }

    /// <summary>
    /// The published ADF 1.0 samples start with an upper-case declaration (<c>&lt;?XML VERSION="1.0"?&gt;</c>), which XmlReader refuses.
    /// When the (UTF-8 or UTF-16, decoded strictly) text starts, after an optional BOM and whitespace, with such a declaration, returns
    /// the whole text with that one declaration lower-cased; the caller then parses the text, so the declared encoding is not consulted
    /// (only UTF-8 and UTF-16 are supported on this path). Returns null when no normalisation is needed or the bytes do not decode.
    /// </summary>
    private static string? NormalizeDeclaration(byte[] bytes)
    {
        string text;
        try
        {
            text = Decode(bytes, strict: true);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        var m = UpperDeclaration.Match(text);
        if (!m.Success)
            return null;
        var decl = m.Groups["decl"];
        if (decl.Value.StartsWith("<?xml", StringComparison.Ordinal))
            return null;
        // The declaration must be the first thing in the text, so the BOM and leading whitespace go.
        return decl.Value.ToLowerInvariant() + text[(decl.Index + decl.Length)..];
    }

    private static readonly System.Text.RegularExpressions.Regex UpperDeclaration = new(
        @"\A\uFEFF?\s*(?<decl><\?xml\s[^?>]*\?>)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Why an XmlException happened, without ever looking at the message (it can quote input).</summary>
    private static string Classify(byte[] bytes)
    {
        string text;
        try
        {
            text = Decode(bytes, strict: true);
        }
        catch (DecoderFallbackException)
        {
            return "encoding";
        }
        return text.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) || text.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase)
            ? "doctype"
            : "xml";
    }

    private static string Decode(byte[] bytes, bool strict)
    {
        Encoding enc = bytes switch
        {
            [0xFF, 0xFE, ..] => new UnicodeEncoding(false, false, strict),
            [0xFE, 0xFF, ..] => new UnicodeEncoding(true, false, strict),
            // No BOM but "<\0": UTF-16 LE (XML spec appendix F).
            [0x3C, 0x00, ..] => new UnicodeEncoding(false, false, strict),
            [0x00, 0x3C, ..] => new UnicodeEncoding(true, false, strict),
            _ => new UTF8Encoding(false, strict),
        };
        return enc.GetString(bytes);
    }

    private static AdfParseResult Map(XElement prospect, List<string> warnings)
    {
        var contact = Child(Child(prospect, "customer"), "contact");

        string? first = null, last = null, full = null;
        foreach (var name in Children(contact, "name").Take(MaxContactElements))
        {
            var part = Attr(name, "part")?.ToLowerInvariant();
            var value = Text(name, MaxNameLength);
            if (value is null) continue;
            switch (part)
            {
                case "first": first ??= value; break;
                case "last": last ??= value; break;
                default: full ??= value; break;
            }
        }
        if (first is null && last is null && full is not null)
        {
            var i = full.LastIndexOf(' ');
            if (i > 0) { first = full[..i].TrimEnd(); last = full[(i + 1)..]; }
            else first = full;
        }

        string? email = null;
        foreach (var e in Children(contact, "email").Take(MaxContactElements))
        {
            email = ContactPoints.NormalizeEmail(Text(e, 400) ?? "");
            if (email is not null) break;
        }

        var phones = Children(contact, "phone").Take(MaxContactElements)
            .Select(p => (Voice: string.Equals(Attr(p, "type"), "voice", StringComparison.OrdinalIgnoreCase),
                          Number: ContactPoints.NormalizePhone(Text(p, 64) ?? "")))
            .Where(p => p.Number is not null)
            .ToList();
        var phone = (phones.FirstOrDefault(p => p.Voice).Number) ?? phones.FirstOrDefault().Number;

        if (email is null && phone is null)
            return new AdfParseResult.Rejected("no-contact-point");

        var postal = Text(Child(Child(contact, "address"), "postalcode"), MaxPostalCodeLength);
        var person = new LeadPerson(Cap(first, MaxNameLength), Cap(last, MaxNameLength), email, phone, postal);

        DesiredVehicle? vehicle = null;
        string? tradeIn = null;
        foreach (var v in Children(prospect, "vehicle"))
        {
            var interest = Attr(v, "interest")?.ToLowerInvariant();
            if (interest == "trade-in")
            {
                tradeIn ??= TradeInText(v);
                continue;
            }
            vehicle ??= MapVehicle(v);
        }

        var providerName = Text(Child(Child(prospect, "provider"), "name"), MaxSourceNameLength);
        var vendor = Text(Child(Child(prospect, "vendor"), "vendorname"), MaxVendorNameLength);
        var idElement = Child(prospect, "id");
        var idValue = Text(idElement, MaxProviderLeadIdLength);
        var idSource = idElement is null ? null : Cap(Attr(idElement, "source"), MaxSourceNameLength);
        // "{source}:{id}" so two providers' ids cannot collide in dedupe (R19).
        var providerId = idValue is null ? null : Cap(idSource is null ? idValue : $"{idSource}:{idValue}", MaxProviderLeadIdLength);
        var comments = Text(Child(Child(prospect, "customer"), "comments"), MaxCommentsLength);

        return new AdfParseResult.Ok(new AdfLead(
            ParseDate(Text(Child(prospect, "requestdate"), 64)), vendor, providerName, providerId, person, vehicle, tradeIn, comments,
            warnings, MapConsent(prospect, comments)));
    }

    /// <summary>The consent extension (see the type remarks), or null when the prospect carries no consent field.</summary>
    private static AdfConsent? MapConsent(XElement prospect, string? comments)
    {
        var customer = Child(prospect, "customer");
        var element = Child(customer, "consent") ?? Child(customer, "tcpa") ?? Child(prospect, "consent") ?? Child(prospect, "tcpa");
        var structured = Text(Child(element, "disclosure") ?? Child(element, "text"), MaxDisclosureLength);
        var disclosure = structured ?? DisclosureFromComments(comments);
        var ip = NormalizeIp(Text(Child(element, "ipaddress") ?? Child(element, "ip"), 64));
        var certificate = Text(Child(element, "certificate") ?? Child(element, "certificateref"), MaxCertificateRefLength);
        // Final fix wave (F11): proof needs the structured disclosure. A disclosure taken from a comments line still records the (relayed,
        // Verbal) consent, but never with proof: the IP address and certificate are dropped with it.
        if (structured is null)
            (ip, certificate) = (null, null);
        var date = ParseDate(Text(Child(element, "date"), 64));
        return disclosure is null && ip is null && certificate is null ? null : new AdfConsent(disclosure, ip, certificate, date);
    }

    private static readonly string[] DisclosureTags = ["TCPA:", "Consent:"];

    private static string? DisclosureFromComments(string? comments)
    {
        if (comments is null)
            return null;
        foreach (var line in comments.Split('\n'))
        {
            var trimmed = line.Trim();
            foreach (var tag in DisclosureTags)
            {
                if (trimmed.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
                    return Cap(trimmed[tag.Length..], MaxDisclosureLength);
            }
        }
        return null;
    }

    /// <summary>An IPv4 or IPv6 address in canonical text, or null when <paramref name="value"/> is not one.</summary>
    private static string? NormalizeIp(string? value)
    {
        if (value is null || !(value.Contains('.') || value.Contains(':')) || !System.Net.IPAddress.TryParse(value, out var address))
            return null;
        var text = address.ToString();
        return text.Length <= MaxIpAddressLength ? text : null;
    }

    private static DesiredVehicle? MapVehicle(XElement v)
    {
        int? year = int.TryParse(Text(Child(v, "year"), 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y is >= 1900 and <= 2100
            ? y : null;
        var status = Attr(v, "status")?.ToLowerInvariant();
        bool? isNew = status switch { "new" => true, "used" => false, _ => null };
        var vehicle = new DesiredVehicle(
            year,
            Text(Child(v, "make"), MaxMakeModelTrimLength),
            Text(Child(v, "model"), MaxMakeModelTrimLength),
            Text(Child(v, "trim"), MaxMakeModelTrimLength),
            Text(Child(v, "vin"), MaxVinLength),
            Text(Child(v, "stock"), MaxStockLength),
            isNew);
        return vehicle is { Year: null, Make: null, Model: null, Trim: null, Vin: null, StockNumber: null, IsNew: null } ? null : vehicle;
    }

    private static string? TradeInText(XElement v)
    {
        var parts = new[] { Text(Child(v, "year"), 4), Text(Child(v, "make"), MaxMakeModelTrimLength),
                            Text(Child(v, "model"), MaxMakeModelTrimLength), Text(Child(v, "trim"), MaxMakeModelTrimLength) }
            .Where(p => p is not null);
        return Cap(string.Join(' ', parts), MaxTradeInLength) is { Length: > 0 } s ? s : null;
    }

    private static DateTime? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;

    private static bool Is(XElement e, string name) => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<XElement> Children(XElement? parent, string name) =>
        parent?.Elements().Where(e => Is(e, name)) ?? [];

    private static XElement? Child(XElement? parent, string name) => Children(parent, name).FirstOrDefault();

    private static string? Attr(XElement e, string name) =>
        e.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>Direct text/CDATA children only, read iteratively (XElement.Value recurses and could overflow the stack).</summary>
    private static string? Text(XElement? e, int max)
    {
        if (e is null) return null;
        var sb = new StringBuilder();
        for (var n = e.FirstNode; n is not null; n = n.NextNode)
        {
            if (n is XText t) sb.Append(t.Value);
        }
        return Cap(sb.ToString(), max);
    }

    private static string? Cap(string? s, int max)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length > max)
        {
            var cut = max;
            if (char.IsHighSurrogate(s[cut - 1])) cut--;
            s = s[..cut].TrimEnd();
        }
        return s.Length == 0 ? null : s;
    }
}

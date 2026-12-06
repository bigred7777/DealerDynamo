using System.Text;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Crm.Tests;

public class AdfParserTests
{
    private static MemoryStream Fixture(string name) =>
        new(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "adf", name)));

    private static MemoryStream Utf8(string xml) => new(new UTF8Encoding(false).GetBytes(xml));

    private static AdfLead Ok(AdfParseResult r) => Assert.IsType<AdfParseResult.Ok>(r).Lead;

    private static string Rejected(AdfParseResult r) => Assert.IsType<AdfParseResult.Rejected>(r).Reason;

    private static string Adf(string contact) =>
        $"<?xml version=\"1.0\"?><adf><prospect><customer><contact>{contact}</contact></customer></prospect></adf>";

    [Fact]
    public void Parses_minimal_adf()
    {
        var lead = Ok(AdfParser.Parse(Fixture("minimal.xml")));
        Assert.Equal("pat.example@example.test", lead.Person.Email);
        Assert.Equal("Pat", lead.Person.FirstName);
        Assert.Equal("Example", lead.Person.LastName);
        Assert.Null(lead.Person.Phone);
        Assert.Equal(2026, lead.Vehicle!.Year);
        Assert.Equal("Tovota", lead.Vehicle.Make);
        Assert.True(lead.Vehicle.IsNew);
        Assert.Equal("Springfield Motors", lead.VendorName);
        Assert.Equal(new DateTime(2026, 3, 14, 15, 22, 0, DateTimeKind.Utc), lead.RequestDate);
        Assert.Null(lead.SourceName);
        Assert.Empty(lead.Warnings);
    }

    [Fact]
    public void Parses_full_adf_with_trade_in()
    {
        var lead = Ok(AdfParser.Parse(Fixture("full.xml")));
        Assert.Equal("LeadHub", lead.SourceName);
        Assert.Equal("LeadHub:LH-20260314-0042", lead.ProviderLeadId);
        Assert.Equal("Jordan", lead.Person.FirstName);
        Assert.Equal("Sample", lead.Person.LastName);
        Assert.Equal("+15551234567", lead.Person.Phone);
        Assert.Equal("90210", lead.Person.PostalCode);
        Assert.Equal("Interested in financing options.", lead.Comments);
        Assert.Equal("Springfield Motors", lead.VendorName);
        var v = lead.Vehicle!;
        Assert.Equal((2022, "Fordson", "Trailblaze", "LX"), (v.Year, v.Make, v.Model, v.Trim));
        Assert.Equal("1ABCD23EFGH456789", v.Vin);
        Assert.Equal("A1234", v.StockNumber);
        Assert.False(v.IsNew);
        Assert.Equal("2015 Hondo Civix EX", lead.TradeIn);

        var received = lead.ToLeadReceived(Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(1, received.Version);
        Assert.Equal("LeadHub", received.SourceName);
        Assert.Equal(LeadSourceCategory.Internet, received.Category);
        Assert.Equal(LeadType.Sales, received.Type);
        Assert.Equal("LeadHub:LH-20260314-0042", received.ProviderLeadId);
        Assert.Null(received.Consent);
    }

    [Fact]
    public void ToLeadReceived_falls_back_to_ADF_source_name()
    {
        var lead = Ok(AdfParser.Parse(Fixture("minimal.xml")));
        Assert.Equal("ADF", lead.ToLeadReceived(Guid.NewGuid(), Guid.NewGuid()).SourceName);
    }

    [Theory]
    [InlineData("Mary Ann Smith", "Mary Ann", "Smith")]
    [InlineData("  Cher  ", "Cher", null)]
    public void Full_name_split(string full, string? first, string? last)
    {
        var lead = Ok(AdfParser.Parse(Utf8(Adf($"<name part=\"full\">{full}</name><email>a@b.test</email>"))));
        Assert.Equal(first, lead.Person.FirstName);
        Assert.Equal(last, lead.Person.LastName);
    }

    [Fact]
    public void Prefers_voice_phone()
    {
        var lead = Ok(AdfParser.Parse(Utf8(Adf(
            "<phone type=\"cellphone\">555-222-3333</phone><phone type=\"VOICE\">555-123-4567</phone>"))));
        Assert.Equal("+15551234567", lead.Person.Phone);
        // No voice phone: the first valid one.
        lead = Ok(AdfParser.Parse(Utf8(Adf("<phone type=\"fax\">555-222-3333</phone><phone>555-123-4567</phone>"))));
        Assert.Equal("+15552223333", lead.Person.Phone);
    }

    [Fact]
    public void Doctype_and_entities_are_refused()
    {
        Assert.Equal("doctype", Rejected(AdfParser.Parse(Fixture("doctype.xml"))));
        var bomb = "<?xml version=\"1.0\"?><!DOCTYPE adf [<!ENTITY a \"aaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]><adf>&b;</adf>";
        Assert.Equal("doctype", Rejected(AdfParser.Parse(Utf8(bomb))));
    }

    [Fact]
    public void Oversized_is_refused()
    {
        var pad = new string('x', 5000);
        var xml = Adf($"<name part=\"full\">A B</name><email>a@b.test</email>") + "<!--" + pad + "-->";
        Assert.Equal("too-large", Rejected(AdfParser.Parse(Utf8(xml), maxBytes: 1000)));
        // Exactly at the limit is fine.
        var bytes = new UTF8Encoding(false).GetBytes(Adf("<email>a@b.test</email>"));
        Assert.IsType<AdfParseResult.Ok>(AdfParser.Parse(new MemoryStream(bytes), bytes.Length));
        Assert.Equal("too-large", Rejected(AdfParser.Parse(new MemoryStream(bytes), bytes.Length - 1)));
    }

    [Fact]
    public void Non_xml_is_rejected_not_thrown()
    {
        Assert.Equal("xml", Rejected(AdfParser.Parse(Utf8("this is not xml at all, SECRET-123"))));
        Assert.Equal("xml", Rejected(AdfParser.Parse(Utf8("<adf><prospect>"))));
        Assert.Equal("xml", Rejected(AdfParser.Parse(Utf8(""))));
        Assert.Equal("xml", Rejected(AdfParser.Parse(Utf8("<html/>"))));
        Assert.Equal("xml", Rejected(AdfParser.Parse(Utf8("<adf/>"))));
    }

    [Fact]
    public void Invalid_bytes_are_an_encoding_rejection()
    {
        var head = new UTF8Encoding(false).GetBytes("<?xml version=\"1.0\"?><adf><prospect><customer><contact><name part=\"full\">Zo");
        var tail = new UTF8Encoding(false).GetBytes("</name><email>a@b.test</email></contact></customer></prospect></adf>");
        var bytes = head.Concat(new byte[] { 0xFF, 0xFE, 0xC3 }).Concat(tail).ToArray();
        Assert.Equal("encoding", Rejected(AdfParser.Parse(new MemoryStream(bytes))));
    }

    [Fact]
    public void Utf16_is_accepted()
    {
        var xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" + Adf("<name part=\"full\">Zoë Ünal</name><email>z@b.test</email>")
            .Replace("<?xml version=\"1.0\"?>", "", StringComparison.Ordinal);
        foreach (var enc in new Encoding[] { new UnicodeEncoding(false, true), new UnicodeEncoding(true, true) })
        {
            var bytes = enc.GetPreamble().Concat(enc.GetBytes(xml)).ToArray();
            var lead = Ok(AdfParser.Parse(new MemoryStream(bytes)));
            Assert.Equal("Zoë", lead.Person.FirstName);
            Assert.Equal("Ünal", lead.Person.LastName);
        }
    }

    [Fact]
    public void No_contact_point_rejected()
    {
        Assert.Equal("no-contact-point", Rejected(AdfParser.Parse(Fixture("no-contact.xml"))));
        Assert.Equal("no-contact-point", Rejected(AdfParser.Parse(Utf8(Adf("<name>X Y</name><email>not-an-email</email>")))));
    }

    [Fact]
    public void Multiple_prospects_warns()
    {
        var lead = Ok(AdfParser.Parse(Fixture("multiple-prospects.xml")));
        Assert.Equal("first@example.test", lead.Person.Email);
        Assert.Equal(new[] { "multiple-prospects" }, lead.Warnings);
    }

    [Fact]
    public void Long_values_are_capped_and_rejection_reasons_carry_no_input()
    {
        var lead = Ok(AdfParser.Parse(Utf8(Adf(
            $"<name part=\"first\">{new string('a', 500)}</name><email>a@b.test</email><address><postalcode>{new string('9', 50)}</postalcode></address>"))));
        Assert.Equal(AdfParser.MaxNameLength, lead.Person.FirstName!.Length);
        Assert.Equal(AdfParser.MaxPostalCodeLength, lead.Person.PostalCode!.Length);
    }

    [Fact]
    public void Deeply_nested_document_is_rejected_without_crash()
    {
        var n = 100_000;
        var xml = "<adf><prospect><customer><contact><email>a@b.test</email></contact>" +
                  "<comments>" + string.Concat(Enumerable.Repeat("<a>", n)) + "x" + string.Concat(Enumerable.Repeat("</a>", n)) +
                  "</comments></customer></prospect></adf>";
        Assert.Equal("xml", Rejected(AdfParser.Parse(Utf8(xml))));
    }

    private sealed class ThrowingStream(Exception ex) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw ex;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void Stream_failures_are_rejected_not_thrown()
    {
        Assert.Equal("io", Rejected(AdfParser.Parse(new ThrowingStream(new InvalidOperationException("sync read")))));
        Assert.Equal("io", Rejected(AdfParser.Parse(new ThrowingStream(new TimeoutException()))));
        Assert.Equal("io", Rejected(AdfParser.Parse(new ThrowingStream(new OperationCanceledException()))));
    }

    [Fact]
    public void Uppercase_declaration_from_adf_spec_sample_parses()
    {
        var lead = Ok(AdfParser.Parse(Fixture("uppercase-declaration.xml")));
        Assert.Equal("casey@example.test", lead.Person.Email);
        Assert.Equal("Casey", lead.Person.FirstName);
        // Same in UTF-16, with a BOM.
        var xml = new StreamReader(Fixture("uppercase-declaration.xml")).ReadToEnd().Replace("UTF-8", "UTF-16", StringComparison.Ordinal);
        var enc = new UnicodeEncoding(false, true);
        var lead16 = Ok(AdfParser.Parse(new MemoryStream(enc.GetPreamble().Concat(enc.GetBytes(xml)).ToArray())));
        Assert.Equal("casey@example.test", lead16.Person.Email);
    }

    [Fact]
    public void Only_first_ten_contact_elements_are_examined()
    {
        var phones = string.Concat(Enumerable.Repeat("<phone>junk</phone>", 50_000));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("no-contact-point", Rejected(AdfParser.Parse(Utf8(Adf(phones)))));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        // A valid phone beyond the 10th element is ignored.
        var late = string.Concat(Enumerable.Repeat("<phone>junk</phone>", 10)) + "<phone>555-123-4567</phone>";
        Assert.Equal("no-contact-point", Rejected(AdfParser.Parse(Utf8(Adf(late)))));
    }
}

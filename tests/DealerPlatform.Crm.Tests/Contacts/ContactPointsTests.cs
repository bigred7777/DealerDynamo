using DealerPlatform.Crm.Contacts;

namespace DealerPlatform.Crm.Tests.Contacts;

public sealed class ContactPointsTests
{
    [Theory]
    [InlineData("(555) 123-4567", "+15551234567")]
    [InlineData("555.123.4567", "+15551234567")]
    [InlineData("+1 555 123 4567", "+15551234567")]
    [InlineData("1-555-123-4567 x12", "+15551234567")]
    [InlineData("123", null)]
    // Junk (R16): one digit repeated, or an area code / exchange starting with 0 or 1.
    [InlineData("(000) 000-0000", null)]
    [InlineData("111-111-1111", null)]
    [InlineData("(155) 123-4567", null)]
    [InlineData("(212) 055-1234", null)]
    [InlineData("(212) 155-1234", null)]
    [InlineData("+1 055 123 4567", null)]
    [InlineData("(212) 555-0123", "+12125550123")]
    public void Phone_formats_normalise_to_e164(string raw, string? expected) =>
        Assert.Equal(expected, ContactPoints.NormalizePhone(raw));

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("not a phone", null)]
    [InlineData("+44 20 7946 0958", "+442079460958")]
    [InlineData("020 7946 0958", null)] // a UK national number is not a US number
    [InlineData("+44 7777 777777", null)] // repeated digit outside NANP too
    public void Phone_edge_cases(string raw, string? expected) => Assert.Equal(expected, ContactPoints.NormalizePhone(raw));

    [Fact]
    public void Phone_honours_region() => Assert.Equal("+442079460958", ContactPoints.NormalizePhone("020 7946 0958", "GB"));

    [Theory]
    [InlineData(" Bob@X.com ", "bob@x.com")]
    [InlineData("bob@x.com", "bob@x.com")]
    [InlineData("ÉLODIE@EXAMPLE.FR", "élodie@example.fr")]
    [InlineData("no-at-sign.example.com", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void Email_normalises(string raw, string? expected) => Assert.Equal(expected, ContactPoints.NormalizeEmail(raw));

    [Fact]
    public void Email_longer_than_254_is_refused()
    {
        var local = new string('a', 64);
        var ok = local + "@" + new string('b', 254 - 65);
        Assert.Equal(254, ok.Length);
        Assert.Equal(ok, ContactPoints.NormalizeEmail(ok));
        Assert.Null(ContactPoints.NormalizeEmail(ok + "c"));
        // Surrounding whitespace is trimmed before the length check.
        Assert.Equal(ok, ContactPoints.NormalizeEmail("  " + ok + "  "));
    }

    [Fact]
    public void Email_uses_invariant_lower_casing()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // Turkish culture lower-cases "I" to dotless "ı"; normalisation must not depend on the thread culture.
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            Assert.Equal("bill@example.com", ContactPoints.NormalizeEmail("BILL@EXAMPLE.COM"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }
}

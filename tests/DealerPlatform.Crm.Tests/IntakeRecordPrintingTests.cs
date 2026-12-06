using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Crm.Tests;

/// <summary>
/// Final review: the intake records carry names, phones, emails and addresses; their compiler-generated ToString would print them
/// into any log or exception message that formats an instance. They print ids and shapes only.
/// </summary>
public sealed class IntakeRecordPrintingTests
{
    private const string First = "Zebediah";
    private const string Last = "Quarrington";
    private const string Email = "zeb.quarrington@customer.example";
    private const string Phone = "+15557654321";
    private const string Postal = "02134";
    private const string Comment = "Call me after 5 at home";
    private const string Token = "0123456789abcdef0123456789abcdef";

    private static readonly string[] Secrets = [First, Last, Email, Phone, Postal, Comment, Token, "I agree to texts"];

    private static void AssertClean(object value)
    {
        var text = value.ToString()!;
        foreach (var secret in Secrets)
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Intake_records_print_no_personal_data()
    {
        var person = new LeadPerson(First, Last, Email, Phone, Postal);
        var consent = new LeadConsent(ContactChannel.Sms, Phone, "I agree to texts", DateTime.UtcNow);
        var raw = Guid.NewGuid();
        var lead = new LeadReceived(LeadReceived.CurrentVersion, raw, Guid.NewGuid(), "AutoTrader", LeadSourceCategory.Internet, LeadType.Sales, "p:1",
            person, new DesiredVehicle(2026, "Hondo", "Civix", null, null, null, true), "2015 trade", Comment, null, consent);
        var adf = new AdfLead(DateTime.UtcNow, "Dealer", "AutoTrader", "p:1", person, null, "2015 trade", Comment, []);
        var email = new InboundEmail(Email, [Email, "crm@dealer.example"], "Re: " + First, Comment, "id@" + Last);
        var extract = new MimeLeadExtract([Email], "<adf>" + Last + "</adf>", Comment);
        var route = new InboundRouteResult(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Token, "leads");
        var customer = new NewCustomer(CustomerType.Individual, First, Last, null, null, [new NewEmail(Email)], [new NewPhone(Phone)]);

        foreach (var value in new object[] { person, consent, lead, adf, email, extract, route, customer, new NewEmail(Email), new NewPhone(Phone) })
            AssertClean(value);
        AssertClean(new IntakeInput(Guid.NewGuid(), "adf", "adf-http", [1, 2], lead, null, "p:1"));
        Assert.Contains(raw.ToString(), lead.ToString(), StringComparison.Ordinal);
    }
}

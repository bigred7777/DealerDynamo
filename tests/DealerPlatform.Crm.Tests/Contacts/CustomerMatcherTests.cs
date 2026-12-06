using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Contacts;

[Collection("platform")]
public sealed class CustomerMatcherTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    [Fact]
    public async Task Match_by_email_case_insensitive()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        var bob = await CrmTestData.CustomerAsync(Sql, tenantId, "Bob", "Builder", emails: ["bob@x.com"]);
        await CrmTestData.CustomerAsync(Sql, tenantId, "Alice", "Builder", emails: ["alice@x.com"]);

        await using var db = TenantScope.Create(Sql, tenantId);
        Assert.Equal(new MatchResult(bob, false), await CustomerMatcher.MatchAsync(db, new MatchInput(" Bob@X.com ", null, null, null), default));
        // The email wins even when the other fields point nowhere.
        Assert.Equal(new MatchResult(bob, false),
            await CustomerMatcher.MatchAsync(db, new MatchInput("BOB@x.COM", "+1 555 999 0000", "Someone", "Else"), default));
        Assert.Equal(new MatchResult(null, false), await CustomerMatcher.MatchAsync(db, new MatchInput("nobody@x.com", null, null, null), default));
        Assert.Equal(new MatchResult(null, false), await CustomerMatcher.MatchAsync(db, new MatchInput(null, null, null, null), default));
    }

    [Fact]
    public async Task Match_by_phone_requires_same_last_name()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        var smith = await CrmTestData.CustomerAsync(Sql, tenantId, "Jo", "Smith", phones: ["+15551234567"]);

        await using var db = TenantScope.Create(Sql, tenantId);
        Assert.Equal(new MatchResult(smith, false), await CustomerMatcher.MatchAsync(db, new MatchInput(null, "(555) 123-4567", "Joanne", "SMITH"), default));
        Assert.Equal(new MatchResult(null, false), await CustomerMatcher.MatchAsync(db, new MatchInput(null, "(555) 123-4567", "Jo", "Jones"), default));
        Assert.Equal(new MatchResult(null, false), await CustomerMatcher.MatchAsync(db, new MatchInput(null, "(555) 123-4567", "Jo", null), default));
        // An email that matches no one falls through to the phone rule.
        Assert.Equal(new MatchResult(smith, false),
            await CustomerMatcher.MatchAsync(db, new MatchInput("new@x.com", "555.123.4567", null, "smith"), default));
    }

    [Fact]
    public async Task Ambiguous_match_creates_new_customer_flagged_possible_duplicate()
    {
        var (tenantId, rooftop, _) = await CrmTestData.TenantAsync(Sql);
        var first = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Lee", emails: ["shared@x.com"], phones: ["+15550001111"]);
        var second = await CrmTestData.CustomerAsync(Sql, tenantId, "Sam", "Lee", emails: ["shared@x.com"], phones: ["+15550001111"]);
        var service = new CustomerService(TimeProvider.System);

        // Shared email (and a shared phone with the same last name): neither existing customer may get the lead.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            Assert.Equal(new MatchResult(null, true), await CustomerMatcher.MatchAsync(db, new MatchInput("Shared@X.com", null, null, null), default));
            Assert.Equal(new MatchResult(null, true), await CustomerMatcher.MatchAsync(db, new MatchInput(null, "555-000-1111", null, "lee"), default));

            var outcome = await service.CreateFromMatchAsync(db, new NewCustomer(
                CustomerType.Individual, "Pat", "Lee", null, rooftop, [new NewEmail(" SHARED@x.com ")], [new NewPhone("(555) 000-1111")]), default);
            await db.SaveChangesAsync();

            Assert.True(outcome.Created);
            Assert.True(outcome.PossibleDuplicate);
            Assert.NotEqual(first, outcome.CustomerId);
            Assert.NotEqual(second, outcome.CustomerId);
        }

        await using (var check = TenantScope.Create(Sql, tenantId))
        {
            var created = await check.Set<Customer>().SingleAsync(c => c.PossibleDuplicate && c.LastName == "Lee");
            Assert.Equal(rooftop, created.PrimaryRooftopId);
            Assert.False((await check.Set<Customer>().SingleAsync(c => c.Id == first)).PossibleDuplicate);
            Assert.Equal("shared@x.com", (await check.Set<CustomerEmail>().SingleAsync(e => e.CustomerId == created.Id)).Address);
            Assert.Equal("+15550001111", (await check.Set<CustomerPhone>().SingleAsync(p => p.CustomerId == created.Id)).Number);
        }
    }

    [Fact]
    public async Task Ambiguous_email_with_unique_phone_outside_candidates_is_ambiguous()
    {
        // R14: the email is shared by two customers; phone + last name points at a THIRD customer. Conflicting signals: no match.
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        await CrmTestData.CustomerAsync(Sql, tenantId, "Ann", "Ray", emails: ["family@x.com"]);
        await CrmTestData.CustomerAsync(Sql, tenantId, "Ben", "Ray", emails: ["family@x.com"]);
        await CrmTestData.CustomerAsync(Sql, tenantId, "Cy", "Ray", phones: ["+15554440000"]);

        await using var db = TenantScope.Create(Sql, tenantId);
        Assert.Equal(new MatchResult(null, true),
            await CustomerMatcher.MatchAsync(db, new MatchInput("family@x.com", "(555) 444-0000", "Cy", "Ray"), default));
    }

    [Fact]
    public async Task Ambiguous_email_resolved_by_phone_among_candidates_matches()
    {
        // R14: the email is shared by two customers; phone + last name picks exactly one OF THEM: that one.
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        await CrmTestData.CustomerAsync(Sql, tenantId, "Ann", "Ray", emails: ["family@x.com"], phones: ["+15554441111"]);
        var ben = await CrmTestData.CustomerAsync(Sql, tenantId, "Ben", "Ray", emails: ["family@x.com"], phones: ["+15554442222"]);
        // Same phone and last name as Ben, but not sharing the email: does not count against Ben.
        await CrmTestData.CustomerAsync(Sql, tenantId, "Old", "Ray", phones: ["+15554442222"]);

        await using var db = TenantScope.Create(Sql, tenantId);
        Assert.Equal(new MatchResult(ben, false),
            await CustomerMatcher.MatchAsync(db, new MatchInput("FAMILY@x.com", "555-444-2222", "Ben", "ray"), default));
        // Without a phone (or with one that matches neither), the shared email stays ambiguous.
        Assert.Equal(new MatchResult(null, true), await CustomerMatcher.MatchAsync(db, new MatchInput("family@x.com", null, "Ben", "Ray"), default));
        Assert.Equal(new MatchResult(null, true), await CustomerMatcher.MatchAsync(db, new MatchInput("family@x.com", "555-444-9999", "Ben", "Ray"), default));
    }

    [Fact]
    public async Task Concurrent_create_from_match_tolerates_duplicate_contact_point()
    {
        // Two leads for the same existing customer, processed at once, both bring the same new email and phone.
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        var existing = await CrmTestData.CustomerAsync(Sql, tenantId, "Ida", "Wells", emails: ["ida@x.com"]);
        var service = new CustomerService(TimeProvider.System);

        async Task<CustomerFromMatch> LeadAsync()
        {
            await using var db = TenantScope.Create(Sql, tenantId);
            await using var tx = await db.Database.BeginTransactionAsync();
            var outcome = await service.CreateFromMatchAsync(db, new NewCustomer(
                CustomerType.Individual, "Ida", "Wells", null, null, [new NewEmail("ida@x.com"), new NewEmail("ida.new@x.com")],
                [new NewPhone("555 777 8888")]), default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return outcome;
        }

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(LeadAsync)));
        Assert.All(outcomes, o => Assert.Equal(new CustomerFromMatch(existing, false, false), o));

        await using var check = TenantScope.Create(Sql, tenantId);
        Assert.Equal(["ida.new@x.com", "ida@x.com"],
            await check.Set<CustomerEmail>().Where(e => e.CustomerId == existing).OrderBy(e => e.Address).Select(e => e.Address).ToListAsync());
        var phone = await check.Set<CustomerPhone>().SingleAsync(p => p.CustomerId == existing);
        Assert.Equal("+15557778888", phone.Number);
        Assert.True(phone.IsPrimary); // the customer had no phone: the added one is primary, exactly once
    }

    [Fact]
    public async Task Unique_match_reuses_customer_and_adds_missing_contact_points()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        var existing = await CrmTestData.CustomerAsync(Sql, tenantId, "Kim", "Park", emails: ["kim@x.com"]);
        var service = new CustomerService(TimeProvider.System);

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var outcome = await service.CreateFromMatchAsync(db, new NewCustomer(
                CustomerType.Individual, "Kim", "Park", null, null, [new NewEmail("KIM@x.com"), new NewEmail("kim.work@x.com")],
                [new NewPhone("555 222 3333"), new NewPhone("garbage")]), default);
            await db.SaveChangesAsync();
            Assert.Equal(new CustomerFromMatch(existing, false, false), outcome);
        }

        await using var check = TenantScope.Create(Sql, tenantId);
        Assert.Equal(["kim.work@x.com", "kim@x.com"],
            await check.Set<CustomerEmail>().Where(e => e.CustomerId == existing).OrderBy(e => e.Address).Select(e => e.Address).ToListAsync());
        Assert.Equal(["+15552223333"], await check.Set<CustomerPhone>().Where(p => p.CustomerId == existing).Select(p => p.Number).ToListAsync());
        Assert.Equal(1, await check.Set<Customer>().CountAsync());
    }

    [Fact]
    public async Task Soft_deleted_contact_points_and_customers_do_not_match()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        var gone = await CrmTestData.CustomerAsync(Sql, tenantId, "Old", "Gone", emails: ["gone@x.com"]);
        var moved = await CrmTestData.CustomerAsync(Sql, tenantId, "Old", "Moved", emails: ["moved@x.com"]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Remove(await db.Set<Customer>().SingleAsync(c => c.Id == gone));
            db.Remove(await db.Set<CustomerEmail>().SingleAsync(e => e.CustomerId == moved));
            await db.SaveChangesAsync();
        }

        await using var check = TenantScope.Create(Sql, tenantId);
        Assert.Equal(new MatchResult(null, false), await CustomerMatcher.MatchAsync(check, new MatchInput("gone@x.com", null, null, null), default));
        Assert.Equal(new MatchResult(null, false), await CustomerMatcher.MatchAsync(check, new MatchInput("moved@x.com", null, null, null), default));
    }
}

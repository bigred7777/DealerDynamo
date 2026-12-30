using System.Collections.Concurrent;
using System.Data.Common;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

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
    [Fact]
    public async Task Shared_placeholder_email_resolves_among_many_candidates_by_phone_and_last_name()
    {
        // A placeholder address many customers share (noemail@example.com): the matcher must not depend on loading them all, and R14
        // still applies: phone + last name may pick exactly one of THOSE customers.
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            for (var i = 0; i < 300; i++)
            {
                var c = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = "P" + i, LastName = "Holder" + i };
                db.Add(c);
                db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = c.Id, Address = "noemail@example.com", Label = ContactLabel.Other, IsPrimary = true });
            }

            await db.SaveChangesAsync();
        }

        var target = await CrmTestData.CustomerAsync(Sql, tenantId, "Real", "Person", emails: ["noemail@example.com"], phones: ["+15553334444"]);
        var outsider = await CrmTestData.CustomerAsync(Sql, tenantId, "Real", "Person", emails: ["own@x.com"], phones: ["+15553335555"]);

        await using var check = TenantScope.Create(Sql, tenantId);
        Assert.Equal(new MatchResult(target, false),
            await CustomerMatcher.MatchAsync(check, new MatchInput("NoEmail@Example.com", "555-333-4444", null, "person"), default));
        // The phone points at a customer outside the email's candidates: no match, ambiguous.
        Assert.Equal(new MatchResult(null, true),
            await CustomerMatcher.MatchAsync(check, new MatchInput("noemail@example.com", "555-333-5555", null, "Person"), default));
        Assert.NotEqual(Guid.Empty, outsider);
        Assert.Equal(new MatchResult(null, true), await CustomerMatcher.MatchAsync(check, new MatchInput("noemail@example.com", null, null, null), default));
    }

    /// <summary>
    /// Holds each context after its first contact-point INSERT that added a row until the other context has done the same (or 3 s
    /// pass): two transactions inserting the same two points in opposite order then deadlock for certain.
    /// </summary>
    private sealed class FirstInsertGate : DbCommandInterceptor
    {
        private readonly ConcurrentDictionary<DbContext, bool> _gated = new();
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (result > 0 && command.CommandText.Contains("INSERT crm.CustomerEmail", StringComparison.Ordinal)
                && eventData.Context is { } context && _gated.TryAdd(context, true))
            {
                if (Interlocked.Increment(ref _arrived) == 2)
                    _both.TrySetResult();
                await Task.WhenAny(_both.Task, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken));
            }

            return result;
        }
    }

    private sealed record FixedTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }

    [Fact]
    public async Task Concurrent_matches_adding_the_same_new_emails_in_opposite_order_do_not_deadlock()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        var existing = await CrmTestData.CustomerAsync(Sql, tenantId, "Kim", "Park", emails: ["kim@x.com"]);
        var service = new CustomerService(TimeProvider.System);
        var gate = new FirstInsertGate();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).AddInterceptors(gate).Options;

        async Task<CustomerFromMatch> LeadAsync(string[] emails)
        {
            await using var db = new PlatformDbContext(options, new FixedTenant(tenantId));
            await using var tx = await db.Database.BeginTransactionAsync();
            var outcome = await service.CreateFromMatchAsync(db, new NewCustomer(
                CustomerType.Individual, "Kim", "Park", null, null, [new NewEmail("kim@x.com"), .. emails.Select(e => new NewEmail(e))], []), default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return outcome;
        }

        var outcomes = await Task.WhenAll(
            Task.Run(() => LeadAsync(["zed@x.com", "amy@x.com"])), Task.Run(() => LeadAsync(["amy@x.com", "zed@x.com"])));

        Assert.All(outcomes, o => Assert.Equal(new CustomerFromMatch(existing, false, false), o));
        await using var check = TenantScope.Create(Sql, tenantId);
        Assert.Equal(["amy@x.com", "kim@x.com", "zed@x.com"],
            await check.Set<CustomerEmail>().Where(e => e.CustomerId == existing).OrderBy(e => e.Address).Select(e => e.Address).ToListAsync());
    }
}

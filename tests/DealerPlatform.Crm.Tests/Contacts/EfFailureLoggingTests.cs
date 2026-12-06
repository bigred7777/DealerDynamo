using System.Net;
using System.Net.Http.Json;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Tests.Contacts;

/// <summary>
/// Final review I1: SQL Server's unique-violation text ends with the duplicate key value (an email or a phone number). EF Core logs
/// SaveChanges and command failures with the exception attached, so every context suppresses those events in code; the exception
/// still reaches the caller.
/// </summary>
[Collection("platform")]
public sealed class EfFailureLoggingTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    private sealed record Tenant(Guid? TenantId, Guid? UserId) : ITenantContext;

    [Fact]
    public async Task Unique_violation_on_a_contact_point_logs_no_address()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql);
        const string address = "leaky.person@example.com";
        const string phone = "+15550001234";
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Leaky", "Person", emails: [address], phones: [phone]);

        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).UseLoggerFactory(factory).Options;

        await using (var db = new PlatformDbContext(options, new Tenant(tenantId, null)))
        {
            db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customerId, Address = address, Label = ContactLabel.Work });
            var thrown = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(CustomerService.IsUniqueViolation(thrown));
        }

        await using (var db = new PlatformDbContext(options, new Tenant(tenantId, null)))
        {
            db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = customerId, Number = phone, Label = ContactLabel.Work });
            var thrown = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(CustomerService.IsUniqueViolation(thrown));
        }

        Assert.NotEmpty(logs.Entries); // the logger did capture EF's other events
        Assert.DoesNotContain(logs.Entries, e => e.AllText.Contains(address, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logs.Entries, e => e.AllText.Contains(phone, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error && e.Category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Racing_add_email_through_the_api_logs_no_address()
    {
        await using var api = new ApiFactory(platform);
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var user = await TestSignIn.CreateAsync(Sql, api.NewClient, tenantId, api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, ["customer.read", "customer.write"], a);
        var created = await user.Client.PostAsJsonAsync("/api/customers", new { type = "Individual", lastName = "Race" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<CreatedId>())!.Id;

        const string address = "racer.secret@example.com";
        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            user.Client.PostAsJsonAsync($"/api/customers/{id}/emails", new { address, label = "Home", isPrimary = false })));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));

        Assert.DoesNotContain(api.Logs.Entries, e => e.AllText.Contains(address, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Create_with_two_emails_or_phones_that_normalise_alike_is_400_before_saving()
    {
        await using var api = new ApiFactory(platform);
        var (tenantId, a, _) = await CrmTestData.TenantAsync(Sql);
        var user = await TestSignIn.CreateAsync(Sql, api.NewClient, tenantId, api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, ["customer.read", "customer.write"], a);

        var emails = await user.Client.PostAsJsonAsync("/api/customers", new
        {
            type = "Individual", lastName = "Twice",
            emails = new[] { new { address = "twice@x.com", label = "Home", isPrimary = true }, new { address = " TWICE@X.com ", label = "Work", isPrimary = false } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, emails.StatusCode);
        Assert.Contains("emails[1].address", await emails.Content.ReadAsStringAsync());

        var phones = await user.Client.PostAsJsonAsync("/api/customers", new
        {
            type = "Individual", lastName = "Twice",
            phones = new[] { new { number = "(555) 222-3333", label = "Mobile", isPrimary = true }, new { number = "+15552223333", label = "Work", isPrimary = false } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, phones.StatusCode);
        Assert.Contains("phones[1].number", await phones.Content.ReadAsStringAsync());

        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        Assert.Equal(0, await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM crm.Customer WHERE LastName = N'Twice'"));
    }

    [Fact]
    public void Every_context_ignores_the_failure_events_whoever_built_its_options()
    {
        var ids = new[] { CoreEventId.SaveChangesFailed, RelationalEventId.CommandError, CoreEventId.QueryIterationFailed };

        using var platformDb = new PlatformDbContext(
            new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer("Server=.;Database=x").Options, new Tenant(null, null));
        using var reporting = new ReportingDbContext(
            new DbContextOptionsBuilder<ReportingDbContext>().UseSqlServer("Server=.;Database=x").Options, new Tenant(null, null));
        using var accounts = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer("Server=.;Database=x").Options);

        foreach (var db in new DbContext[] { platformDb, reporting, accounts })
        {
            var warnings = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.WarningsConfiguration;
            foreach (var id in ids)
                Assert.True(warnings.GetBehavior(id) == WarningBehavior.Ignore, $"{db.GetType().Name}: {id.Name}");
        }
    }

    private sealed record CreatedId(Guid Id);
}

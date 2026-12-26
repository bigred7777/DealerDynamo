using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Data.Tests.Crm;

[Collection("sql")]
public class CrmSchemaTests(SqlServerFixture sql)
{
    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(sql, tenantId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static SqlException Sql(DbUpdateException e) => Assert.IsType<SqlException>(e.InnerException);

    private async Task<Guid> AddCustomerAsync(Guid tenant, string last = "Smith")
    {
        await using var db = As(tenant);
        var c = new Customer { TenantId = tenant, Type = CustomerType.Individual, FirstName = "Pat", LastName = last, LifecycleStage = LifecycleStage.Prospect };
        db.Add(c);
        await db.SaveChangesAsync();
        return c.Id;
    }

    /// <summary>CRM showroom Task 2: the index behind "in the showroom now" holds only open visits that are not deleted.</summary>
    [Fact]
    public async Task Open_showroom_visits_have_a_filtered_index_by_store_and_arrival()
    {
        await using var admin = await Db.OpenAsync(sql.AdminConnectionString);
        var row = Assert.Single(await Db.QueryAsync(admin, """
            SELECT i.filter_definition, i.is_unique,
                   (SELECT STRING_AGG(COL_NAME(c.object_id, c.column_id), ',') WITHIN GROUP (ORDER BY c.key_ordinal)
                    FROM sys.index_columns c WHERE c.object_id = i.object_id AND c.index_id = i.index_id AND c.key_ordinal > 0)
            FROM sys.indexes i WHERE i.object_id = OBJECT_ID(N'crm.ShowroomVisit') AND i.name = N'IX_ShowroomVisit_Open'
            """));
        Assert.Equal("([DepartedAt] IS NULL AND [IsDeleted]=(0))", row[0]);
        Assert.Equal(false, row[1]);
        Assert.Equal("TenantId,RooftopId,ArrivedAt", row[2]);
    }

    /// <summary>
    /// CRM return visits Task 1: a walk-in's retry key is used once in a dealership, by a deleted visit too; visits without one are not limited.
    /// </summary>
    [Fact]
    public async Task Showroom_visit_client_key_is_unique_in_a_tenant_when_given()
    {
        await using (var admin = await Db.OpenAsync(sql.AdminConnectionString))
        {
            var row = Assert.Single(await Db.QueryAsync(admin, """
                SELECT i.filter_definition, i.is_unique,
                       (SELECT STRING_AGG(COL_NAME(c.object_id, c.column_id), ',') WITHIN GROUP (ORDER BY c.key_ordinal)
                        FROM sys.index_columns c WHERE c.object_id = i.object_id AND c.index_id = i.index_id AND c.key_ordinal > 0)
                FROM sys.indexes i WHERE i.object_id = OBJECT_ID(N'crm.ShowroomVisit') AND i.name = N'IX_ShowroomVisit_ClientKey'
                """));
            Assert.Equal("([ClientKey] IS NOT NULL)", row[0]);
            Assert.Equal(true, row[1]);
            Assert.Equal("TenantId,ClientKey", row[2]);
        }

        var key = Guid.NewGuid();
        var (first, firstStore) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        var (second, secondStore) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        await AddAsync(first, firstStore, null, null, key);
        await AddAsync(second, secondStore, key);
        var refused = Sql(await Assert.ThrowsAsync<DbUpdateException>(() => AddAsync(first, firstStore, key)));
        Assert.Equal(2601, refused.Number);
        Assert.Contains("IX_ShowroomVisit_ClientKey", refused.Message, StringComparison.Ordinal);

        async Task AddAsync(Guid tenant, Guid store, params Guid?[] keys)
        {
            var customer = await AddCustomerAsync(tenant);
            await using var db = As(tenant);
            foreach (var k in keys)
                db.Add(new ShowroomVisit
                {
                    TenantId = tenant, RooftopId = store, CustomerId = customer, ArrivedAt = DateTime.UtcNow, UpType = UpType.Fresh, ClientKey = k,
                });
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Customer_soft_delete_hides_from_queries()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        var id = await AddCustomerAsync(t);

        await using (var db = As(t))
        {
            var c = await db.Set<Customer>().SingleAsync(x => x.Id == id);
            c.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        await using var check = As(t);
        Assert.False(await check.Set<Customer>().AnyAsync(x => x.Id == id));
        var hidden = await check.Set<Customer>().IgnoreQueryFilters().SingleAsync(x => x.Id == id);
        Assert.True(hidden.IsDeleted);
    }

    [Fact]
    public async Task Deleting_customer_cascades_to_phones_but_not_leads()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        var customerId = await AddCustomerAsync(t);
        Guid leadId;
        await using (var db = As(t))
        {
            var source = new LeadSource { TenantId = t, Name = "Web", Category = LeadSourceCategory.Internet };
            db.Add(source);
            db.Add(new CustomerPhone { TenantId = t, CustomerId = customerId, Number = "+15555550100", Label = ContactLabel.Mobile, IsPrimary = true });
            await db.SaveChangesAsync();
            var lead = new Lead
            {
                TenantId = t, RooftopId = rooftop, CustomerId = customerId, LeadSourceId = source.Id,
                Type = LeadType.Sales, Status = LeadStatus.New, ReceivedAt = DateTime.UtcNow
            };
            db.Add(lead);
            await db.SaveChangesAsync();
            leadId = lead.Id;
        }

        // The lead restricts the delete.
        await using (var db = As(t))
        {
            db.HardDelete(await db.Set<Customer>().SingleAsync(x => x.Id == customerId));
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Sql(e).Number);
        }

        // Without the lead the customer goes and takes its phones with it.
        await using (var db = As(t))
        {
            db.HardDelete(await db.Set<Lead>().SingleAsync(x => x.Id == leadId));
            await db.SaveChangesAsync();
        }

        await using (var db = As(t))
        {
            db.HardDelete(await db.Set<Customer>().SingleAsync(x => x.Id == customerId));
            await db.SaveChangesAsync();
        }

        await using var check = As(t);
        Assert.Equal(0, await check.Set<CustomerPhone>().IgnoreQueryFilters().CountAsync(p => p.CustomerId == customerId));
    }

    [Fact]
    public async Task Activity_without_subject_violates_check()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        await using var db = As(t);
        db.Add(new Activity { TenantId = t, Kind = ActivityKind.Note, OccurredAt = DateTime.UtcNow, Body = "orphan" });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var ex = Sql(e);
        Assert.Equal(547, ex.Number);
        Assert.Contains("CK_Activity_Subject", ex.Message);
    }

    [Fact]
    public async Task Task_without_subject_violates_check()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        await using var db = As(t);
        db.Add(new CrmTask { TenantId = t, Title = "x", Type = TaskType.Call, Priority = TaskPriority.Normal, Status = TaskStatus.Open });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains("CK_Task_Subject", Sql(e).Message);
    }

    [Fact]
    public async Task Activity_linked_to_customer_succeeds()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        var customerId = await AddCustomerAsync(t);
        await using var db = As(t);
        db.Add(new Activity { TenantId = t, CustomerId = customerId, Kind = ActivityKind.Call, Direction = Direction.Outbound, OccurredAt = DateTime.UtcNow, RecordingRef = "rec/1" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Consent_latest_row_wins_per_contact_point()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        var customerId = await AddCustomerAsync(t);
        const string mobile = "+15555550101", other = "+15555550102";
        var t0 = DateTime.UtcNow.AddMinutes(-10);

        async Task Record(string point, ConsentStatus status, DateTime at)
        {
            await using var db = As(t);
            db.Add(new ContactConsent
            {
                TenantId = t, CustomerId = customerId, Channel = ContactChannel.Sms, ContactPoint = point,
                Status = status, Source = "test", CapturedAt = at
            });
            await db.SaveChangesAsync();
        }

        await Record(mobile, ConsentStatus.OptIn, t0);
        await Record(other, ConsentStatus.OptIn, t0);
        await Record(mobile, ConsentStatus.OptOut, t0.AddMinutes(5));

        await using var check = As(t);
        var latest = await ConsentQueries.LatestPerContactPoint(check.Set<ContactConsent>()).ToListAsync();
        Assert.Equal(2, latest.Count);
        Assert.Equal(ConsentStatus.OptOut, latest.Single(c => c.ContactPoint == mobile).Status);
        Assert.Equal(ConsentStatus.OptIn, latest.Single(c => c.ContactPoint == other).Status);
    }

    [Fact]
    public async Task Consent_is_append_only_for_the_app_login()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        var customerId = await AddCustomerAsync(t);
        await using (var db = As(t))
        {
            db.Add(new ContactConsent
            {
                TenantId = t, CustomerId = customerId, Channel = ContactChannel.Email, ContactPoint = "a@x.test",
                Status = ConsentStatus.OptIn, Source = "test", CapturedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var upd = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE crm.ContactConsent SET Status = N'OptOut'"));
        Assert.True(Db.IsPermissionDenied(upd));
        var del = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "DELETE crm.ContactConsent"));
        Assert.True(Db.IsPermissionDenied(del));
    }

    [Fact]
    public async Task Segment_definition_must_be_json()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        await using var db = As(t);
        db.Add(new Segment { TenantId = t, Name = "bad", DefinitionJson = "not json" });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);

        await using var ok = As(t);
        ok.Add(new Segment { TenantId = t, Name = "good", DefinitionJson = "{\"minEquity\":5000}" });
        await ok.SaveChangesAsync();
    }

    [Fact]
    public async Task Second_sensitive_row_for_a_customer_throws()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Crm " + Unique());
        var customerId = await AddCustomerAsync(t);
        foreach (var expectFail in new[] { false, true })
        {
            await using var db = As(t);
            db.Add(new CustomerSensitive { TenantId = t, CustomerId = customerId, SsnLast4 = "1234", EncryptionKeyId = "k1" });
            if (expectFail)
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            else
                await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Lead_for_other_tenants_customer_fails_composite_fk()
    {
        var (t1, rooftop1) = await TestData.SeedTenantAsync(sql, "Crm1 " + Unique());
        var (t2, _) = await TestData.SeedTenantAsync(sql, "Crm2 " + Unique());
        var foreignCustomer = await AddCustomerAsync(t2);
        await using var db = As(t1);
        var source = new LeadSource { TenantId = t1, Name = "Web", Category = LeadSourceCategory.Internet };
        db.Add(source);
        await db.SaveChangesAsync();
        db.Add(new Lead
        {
            TenantId = t1, RooftopId = rooftop1, CustomerId = foreignCustomer, LeadSourceId = source.Id,
            Type = LeadType.Sales, Status = LeadStatus.New, ReceivedAt = DateTime.UtcNow
        });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }
}

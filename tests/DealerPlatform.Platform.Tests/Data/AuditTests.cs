using System.Text.Json;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Fi;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Parts;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Data;

public class AuditProbe : TenantEntity, ISoftDeletable, IAudited
{
    public string Name { get; set; } = "";
    public bool IsDeleted { get; set; }

    /// <summary>Named like a person's columns (people data encryption, Task 2): only <see cref="User"/>'s are redacted, never another entity's.</summary>
    public string? Email { get; set; }

    public string? DisplayName { get; set; }
}

public class NotAudited : TenantEntity
{
    public string Name { get; set; } = "";
}

/// <summary>Throwaway entities on dbo tables the test creates: no audited production entity is soft-deletable.</summary>
public sealed class AuditProbeContext(DbContextOptions<AuditProbeContext> options, ITenantContext tenant)
    : PlatformDbContext(options, tenant)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<AuditProbe>().ToTable("AuditProbe", "dbo");
        mb.Entity<NotAudited>().ToTable("NotAudited", "dbo");
        base.OnModelCreating(mb);
    }
}

[Collection("platform")]
public class AuditTests(PlatformFixture platform) : IAsyncLifetime
{
    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// The probe table has a TenantId outside the tenant schemas and no security.TableAccess row, so while it exists the migrator
    /// (usp_RebuildTenantPolicies / usp_ApplyGrants) refuses to run against the shared database. Drop it after every test.
    /// </summary>
    public async Task DisposeAsync() => await Db.ExecAsync(Sql.AdminConnectionString, "DROP TABLE IF EXISTS dbo.AuditProbe;");

    private sealed record Who(Guid? TenantId, Guid? UserId) : ITenantContext;

    private sealed record Request(string? IpAddress) : IRequestInfo;

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private PlatformDbContext As(Guid tenant, Guid? user = null) => TenantScope.Create(Sql, tenant, user);

    private async Task<(Guid Tenant, Guid Rooftop)> TenantAsync() => await TestData.SeedTenantAsync(Sql, "Audit " + Unique());

    private static Deal NewDeal(Guid t, Guid r, string? number = null) =>
        new() { TenantId = t, RooftopId = r, DealNumber = number ?? "D-" + Unique(), Type = DealType.Retail, Status = DealStatus.Quote };

    private static async Task<List<AuditLog>> LogsAsync(PlatformDbContext db, string? type = null) =>
        await db.Set<AuditLog>().Where(a => type == null || a.EntityType == type).OrderBy(a => a.At).ToListAsync();

    private static HashSet<string> Keys(string? json) => JsonDocument.Parse(json!).RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();

    private async Task<DbContextOptions<AuditProbeContext>> ProbeOptionsAsync()
    {
        await using (var conn = new SqlConnection(Sql.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                IF OBJECT_ID(N'dbo.AuditProbe') IS NULL
                    CREATE TABLE dbo.AuditProbe (
                        TenantId uniqueidentifier NOT NULL, Id uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED,
                        CreatedAt datetime2(3) NOT NULL, UpdatedAt datetime2(3) NOT NULL,
                        CreatedBy uniqueidentifier NULL, UpdatedBy uniqueidentifier NULL,
                        RowVersion rowversion NOT NULL, Name nvarchar(100) NOT NULL, IsDeleted bit NOT NULL DEFAULT 0,
                        Email nvarchar(320) NULL, DisplayName nvarchar(200) NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        return new DbContextOptionsBuilder<AuditProbeContext>().UseSqlServer(Sql.AdminConnectionString).Options;
    }

    [Fact]
    public async Task Insert_of_deal_writes_audit_row_with_after_json()
    {
        var (t, r) = await TenantAsync();
        var user = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).Options;
        Guid dealId;
        await using (var db = new PlatformDbContext(options, new Who(t, user), new Request("203.0.113.9")))
        {
            var deal = NewDeal(t, r, "D-100");
            db.Add(deal);
            await db.SaveChangesAsync();
            dealId = deal.Id;
        }

        await using var read = As(t);
        var row = Assert.Single(await LogsAsync(read, "Deal"));
        Assert.Equal("Insert", row.Action);
        Assert.Equal(dealId, row.EntityId);
        Assert.Equal(user, row.UserId);
        Assert.Equal("203.0.113.9", row.IpAddress);
        Assert.Null(row.BeforeJson);
        var after = JsonDocument.Parse(row.AfterJson!).RootElement;
        Assert.Equal("D-100", after.GetProperty("DealNumber").GetString());
        Assert.Equal("Quote", after.GetProperty("Status").GetString());
        Assert.False(after.TryGetProperty("RowVersion", out _));
        Assert.False(after.TryGetProperty("UpdatedAt", out _));
    }

    [Fact]
    public async Task Update_records_only_changed_fields()
    {
        var (t, r) = await TenantAsync();
        Guid id;
        await using (var db = As(t))
        {
            var deal = NewDeal(t, r);
            db.Add(deal);
            await db.SaveChangesAsync();
            id = deal.Id;
        }

        await using (var db = As(t))
        {
            var deal = await db.Set<Deal>().SingleAsync(d => d.Id == id);
            deal.Status = DealStatus.Pending;
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var update = Assert.Single(await LogsAsync(read, "Deal"), a => a.Action == "Update");
        Assert.Equal(["Status"], Keys(update.BeforeJson));
        Assert.Equal(["Status"], Keys(update.AfterJson));
        Assert.Contains("Quote", update.BeforeJson);
        Assert.Contains("Pending", update.AfterJson);
    }

    [Fact]
    public async Task Hard_delete_recorded_as_Delete_with_before_json()
    {
        var (t, _) = await TenantAsync();
        var options = await ProbeOptionsAsync();
        Guid id;
        await using (var db = new AuditProbeContext(options, new Who(t, null)))
        {
            var probe = new AuditProbe { TenantId = t, Name = "gone" };
            db.Add(probe);
            await db.SaveChangesAsync();
            id = probe.Id;
        }

        await using (var db = new AuditProbeContext(options, new Who(t, null)))
        {
            db.HardDelete(await db.Set<AuditProbe>().SingleAsync(p => p.Id == id));
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var row = Assert.Single(await LogsAsync(read, "AuditProbe"), a => a.Action == "Delete");
        Assert.Null(row.AfterJson);
        Assert.Equal("gone", JsonDocument.Parse(row.BeforeJson!).RootElement.GetProperty("Name").GetString());
    }

    [Fact]
    public async Task Soft_delete_recorded_as_SoftDelete()
    {
        var (t, _) = await TenantAsync();
        var options = await ProbeOptionsAsync();
        Guid id;
        await using (var db = new AuditProbeContext(options, new Who(t, null)))
        {
            var probe = new AuditProbe { TenantId = t, Name = "p" };
            db.Add(probe);
            await db.SaveChangesAsync();
            id = probe.Id;
        }

        await using (var db = new AuditProbeContext(options, new Who(t, null)))
        {
            db.Remove(await db.Set<AuditProbe>().SingleAsync(p => p.Id == id));
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var rows = (await LogsAsync(read, "AuditProbe")).Where(a => a.EntityId == id).ToList();
        Assert.Equal(["Insert", "SoftDelete"], rows.Select(a => a.Action));
        Assert.Equal(["IsDeleted"], Keys(rows[1].BeforeJson));
        Assert.Contains("true", rows[1].AfterJson);
    }

    [Fact]
    public async Task Encrypted_columns_never_appear_in_audit_json()
    {
        var (t, r) = await TenantAsync();
        Guid customerId, appId;
        await using (var db = As(t))
        {
            var customer = new Customer { TenantId = t, Type = CustomerType.Individual, FirstName = "Ada", LastName = "Lovelace" };
            db.Add(customer);
            await db.SaveChangesAsync();
            customerId = customer.Id;
            var app = new CreditApplication
            {
                TenantId = t, RooftopId = r, CustomerId = customerId, EncryptionKeyId = "key-1",
                IncomeEncrypted = [1, 2, 3], ConsentAt = DateTime.UtcNow,
            };
            db.Add(app);
            await db.SaveChangesAsync();
            appId = app.Id;
        }

        await using (var db = As(t))
        {
            var app = await db.Set<CreditApplication>().SingleAsync(a => a.Id == appId);
            app.IncomeEncrypted = [9, 9, 9];
            app.EmployerEncrypted = [7];
            app.EncryptionKeyId = "key-2";
            app.ConsentAt = app.ConsentAt.AddDays(-1);
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var rows = (await LogsAsync(read, "CreditApplication")).Where(a => a.EntityId == appId).ToList();
        Assert.Equal(2, rows.Count);
        Assert.DoesNotContain("Encrypted", rows[0].AfterJson);
        Assert.DoesNotContain("EncryptionKeyId", rows[0].AfterJson);
        Assert.Equal(["ConsentAt"], Keys(rows[1].AfterJson));
        Assert.Equal(["ConsentAt"], Keys(rows[1].BeforeJson));
    }

    [Fact]
    public async Task A_persons_insert_update_and_delete_rows_hold_markers_never_values()
    {
        var (t, _) = await TenantAsync();
        var tag = Unique();
        var email = $"pia.{tag}@example.com";
        var user = await TestPeople.NewAsync(Sql, t, email, "Pia Audit" + tag);
        await using (var db = As(t))
        {
            db.Add(user);
            await db.SaveChangesAsync();
        }

        await using (var db = As(t))
        {
            // A new address and name, as the people writer stores them (Task 7: encrypted only).
            var person = await db.Set<User>().SingleAsync(u => u.Id == user.Id);
            var values = await TestPeople.Writer(Sql).EncryptAsync(t, user.Id, $"pia.other.{tag}@example.com", "Pia Renamed" + tag, default);
            person.EmailEncrypted = values.EmailEncrypted;
            person.DisplayNameEncrypted = values.DisplayNameEncrypted;
            person.EncryptionKeyId = values.EncryptionKeyId;
            person.EmailFingerprint = values.EmailFingerprint;
            person.Status = UserStatus.Disabled;
            await db.SaveChangesAsync();
        }

        await using (var db = As(t))
        {
            db.Remove(await db.Set<User>().SingleAsync(u => u.Id == user.Id));
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var rows = (await LogsAsync(read, "User")).Where(a => a.EntityId == user.Id).ToList();
        Assert.Equal(["Insert", "Update", "Delete"], rows.Select(a => a.Action));

        var inserted = JsonDocument.Parse(rows[0].AfterJson!).RootElement;
        Assert.Equal(AuditSettings.SetMarker, inserted.GetProperty("Email").GetString());
        Assert.Equal(AuditSettings.SetMarker, inserted.GetProperty("DisplayName").GetString());
        Assert.Equal(JsonValueKind.Null, inserted.GetProperty("IdentityProviderSubject").ValueKind); // unlinked: nothing to say, as before
        Assert.Equal("Invited", inserted.GetProperty("Status").GetString());

        Assert.Equal(["DisplayName", "Email", "Status"], Keys(rows[1].BeforeJson).Order());
        foreach (var json in new[] { rows[1].BeforeJson, rows[1].AfterJson })
        {
            var side = JsonDocument.Parse(json!).RootElement;
            Assert.Equal(AuditSettings.ChangedMarker, side.GetProperty("Email").GetString());
            Assert.Equal(AuditSettings.ChangedMarker, side.GetProperty("DisplayName").GetString());
        }

        var deleted = JsonDocument.Parse(rows[2].BeforeJson!).RootElement;
        Assert.Equal(AuditSettings.SetMarker, deleted.GetProperty("Email").GetString());
        Assert.Equal(AuditSettings.SetMarker, deleted.GetProperty("DisplayName").GetString());

        foreach (var row in rows)
        {
            var json = (row.BeforeJson ?? "") + (row.AfterJson ?? "");
            Assert.DoesNotContain("pia", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("example.com", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(tag, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Encrypted", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Fingerprint", json, StringComparison.Ordinal);
            Assert.DoesNotContain("EncryptionKeyId", json, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// People data encryption Task 7 (spec E7, ruling Q3): a rename re-encrypts both fields under one key id, yet the change log says only that
    /// the name changed: a marker under <c>DisplayName</c> (from the encrypted name), none under <c>Email</c> (from the address fingerprint,
    /// which a rename leaves alone), and no ciphertext, key id or fingerprint.
    /// </summary>
    [Fact]
    public async Task A_rename_writes_a_changed_marker_under_DisplayName_and_no_ciphertext()
    {
        var (t, _) = await TenantAsync();
        var tag = Unique();
        var user = await TestPeople.NewAsync(Sql, t, $"ren.{tag}@example.com", "Ren Audit" + tag);
        await using (var db = As(t))
        {
            db.Add(user);
            await db.SaveChangesAsync();
        }

        await using (var db = As(t))
        {
            var person = await db.Set<User>().SingleAsync(u => u.Id == user.Id);
            Assert.True(await TestPeople.Writer(Sql).RenameAsync(db, person, "Ren Renamed" + tag, default));
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var update = Assert.Single(await LogsAsync(read, "User"), a => a.EntityId == user.Id && a.Action == "Update");
        Assert.Equal(["DisplayName"], Keys(update.BeforeJson));
        Assert.Equal(["DisplayName"], Keys(update.AfterJson));
        Assert.Equal(AuditSettings.ChangedMarker, JsonDocument.Parse(update.BeforeJson!).RootElement.GetProperty("DisplayName").GetString());
        Assert.Equal(AuditSettings.ChangedMarker, JsonDocument.Parse(update.AfterJson!).RootElement.GetProperty("DisplayName").GetString());
        var json = update.BeforeJson + update.AfterJson;
        foreach (var never in new[] { "Encrypted", "Fingerprint", "EncryptionKeyId", "Ren", tag, "example.com" })
            Assert.DoesNotContain(never, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Only_a_persons_fingerprint_and_encrypted_name_are_audited_under_another_name()
    {
        Assert.Equal("Email", AuditSettings.AuditName(typeof(User), nameof(User.EmailFingerprint)));
        Assert.Equal("DisplayName", AuditSettings.AuditName(typeof(User), nameof(User.DisplayNameEncrypted)));
        Assert.Equal(nameof(User.EmailEncrypted), AuditSettings.AuditName(typeof(User), nameof(User.EmailEncrypted)));
        Assert.Equal("EmailFingerprint", AuditSettings.AuditName(typeof(AuditProbe), "EmailFingerprint"));
        Assert.True(AuditSettings.IsRedacted(typeof(User), "IdentityProviderSubject"));
    }

    [Fact]
    public async Task Another_entitys_email_is_still_audited_in_clear()
    {
        var (t, _) = await TenantAsync();
        var options = await ProbeOptionsAsync();
        var email = $"vendor.{Unique()}@example.com";
        Guid id;
        await using (var db = new AuditProbeContext(options, new Who(t, null)))
        {
            var probe = new AuditProbe { TenantId = t, Name = "p", Email = email, DisplayName = "Probe Contact" };
            db.Add(probe);
            await db.SaveChangesAsync();
            id = probe.Id;
        }

        await using (var db = new AuditProbeContext(options, new Who(t, null)))
        {
            var probe = await db.Set<AuditProbe>().SingleAsync(p => p.Id == id);
            probe.DisplayName = "Probe Renamed";
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var rows = (await LogsAsync(read, "AuditProbe")).Where(a => a.EntityId == id).ToList();
        var inserted = JsonDocument.Parse(rows[0].AfterJson!).RootElement;
        Assert.Equal(email, inserted.GetProperty("Email").GetString());
        Assert.Equal("Probe Contact", inserted.GetProperty("DisplayName").GetString());
        Assert.Equal("Probe Contact", JsonDocument.Parse(rows[1].BeforeJson!).RootElement.GetProperty("DisplayName").GetString());
        Assert.Equal("Probe Renamed", JsonDocument.Parse(rows[1].AfterJson!).RootElement.GetProperty("DisplayName").GetString());

        // The rule is by entity type: a vendor's or a lender contact's address is not a person's.
        Assert.False(AuditSettings.IsRedacted(typeof(Vendor), nameof(Vendor.Email)));
        Assert.False(AuditSettings.IsRedacted(typeof(Lender), nameof(Lender.ContactEmail)));
        Assert.True(AuditSettings.IsRedacted(typeof(User), nameof(User.IdentityProviderSubject)));
        Assert.True(AuditSettings.IsRedacted(typeof(CustomerSensitive), nameof(CustomerSensitive.SsnLast4)));
    }

    [Fact]
    public async Task Non_audited_entity_writes_nothing()
    {
        var (t, _) = await TenantAsync();
        await using (var db = As(t))
        {
            db.Add(new Customer { TenantId = t, Type = CustomerType.Individual, FirstName = "Grace", LastName = "Hopper" });
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        Assert.Empty(await LogsAsync(read, "Customer"));
    }

    [Fact]
    public async Task Audit_row_rolls_back_with_failed_save()
    {
        var (t, r) = await TenantAsync();
        await using (var db = As(t))
        {
            db.Add(NewDeal(t, r, "DUP"));
            db.Add(NewDeal(t, r, "DUP"));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains(((SqlException)ex.InnerException!).Number, new[] { 2601, 2627 });
        }

        await using var read = As(t);
        Assert.Empty(await LogsAsync(read));
        Assert.False(await read.Set<Deal>().AnyAsync());
    }

    [Fact]
    public async Task Audit_rows_are_tenant_scoped()
    {
        var (a, ra) = await TenantAsync();
        var (b, _) = await TenantAsync();
        await using (var db = As(a))
        {
            db.Add(NewDeal(a, ra));
            await db.SaveChangesAsync();
        }

        await using (var asA = As(a))
            Assert.Single(await LogsAsync(asA, "Deal"));
        await using (var asB = As(b))
            Assert.Empty(await LogsAsync(asB));
    }

    [Fact]
    public async Task AuditReadAsync_writes_read_row()
    {
        var (t, _) = await TenantAsync();
        var entity = Guid.NewGuid();
        await using (var db = As(t, Guid.NewGuid()))
            await db.AuditReadAsync("CreditApplication", entity, "Income", CancellationToken.None);

        await using var read = As(t);
        var row = Assert.Single(await LogsAsync(read));
        Assert.Equal("Read:Income", row.Action);
        Assert.Equal(entity, row.EntityId);
        Assert.Equal("CreditApplication", row.EntityType);
    }

    [Fact]
    public async Task Retry_after_failed_save_does_not_duplicate_audit_rows()
    {
        var (t, r) = await TenantAsync();
        Guid existing;
        await using (var seed = As(t))
        {
            var d = NewDeal(t, r, "TAKEN");
            seed.Add(d);
            await seed.SaveChangesAsync();
            existing = d.Id;
        }

        await using var db = As(t);
        var deal = NewDeal(t, r, "TAKEN");
        db.Add(deal);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Empty(db.ChangeTracker.Entries<AuditLog>());

        deal.DealNumber = "FREE-" + Unique();
        await db.SaveChangesAsync();

        await using var read = As(t);
        var inserts = (await LogsAsync(read, "Deal")).Where(a => a.Action == "Insert").ToList();
        Assert.Equal(2, inserts.Count); // the seeded deal and the retried one, once each
        Assert.Single(inserts, a => a.EntityId == deal.Id);
        Assert.Single(inserts, a => a.EntityId == existing);
    }

    /// <summary>Cancels the save from inside it: after the audit rows were captured, when the first command is about to run.</summary>
    private sealed class CancelOnFirstCommand(CancellationTokenSource cts) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Armed { get; set; } = true;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                Armed = false;
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Retry_after_cancelled_save_does_not_duplicate_audit_rows()
    {
        // Task 4 minor: SaveChangesCanceled must discard the pending audit rows like SaveChangesFailed does.
        var (t, r) = await TenantAsync();
        using var cts = new CancellationTokenSource();
        var canceller = new CancelOnFirstCommand(cts);
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).AddInterceptors(canceller).Options;
        await using var db = new PlatformDbContext(options, new Who(t, null));
        var deal = NewDeal(t, r);
        db.Add(deal);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(cts.Token));
        Assert.Empty(db.ChangeTracker.Entries<AuditLog>());

        await db.SaveChangesAsync();

        await using var read = As(t);
        var row = Assert.Single(await LogsAsync(read, "Deal"));
        Assert.Equal(deal.Id, row.EntityId);
        Assert.Equal("Insert", row.Action);
    }

    [Fact]
    public async Task AuditReadAsync_does_not_save_unrelated_pending_changes()
    {
        var (t, r) = await TenantAsync();
        await using (var db = As(t))
        {
            db.Add(NewDeal(t, r, "PENDING"));
            await db.AuditReadAsync("CreditApplication", Guid.NewGuid(), "Income", CancellationToken.None);
        }

        await using var read = As(t);
        Assert.Equal("Read:Income", Assert.Single(await LogsAsync(read)).Action);
        Assert.False(await read.Set<Deal>().AnyAsync());
    }

    [Fact]
    public async Task AuditReadAsync_rolls_back_with_the_callers_transaction()
    {
        var (t, _) = await TenantAsync();
        await using (var db = As(t))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.AuditReadAsync("CreditApplication", Guid.NewGuid(), "Income", CancellationToken.None);
            await tx.RollbackAsync();
        }

        await using var read = As(t);
        Assert.Empty(await LogsAsync(read));
    }
}

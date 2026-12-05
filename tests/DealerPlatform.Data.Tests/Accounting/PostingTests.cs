using System.Data;
using DealerPlatform.Data.Accounting;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Accounting;

/// <summary>
/// The general ledger and accounting.usp_PostJournalEntry (Review Focus 4). Every write goes through tenant scopes on the
/// least-privilege app login; ledger rows are read back on the admin connection with the tenant's session context (still
/// filtered by RLS) where a test needs to see past the app login; App_reads_ledger_of_own_tenant_only proves the app login itself
/// can read the ledger (ReadProcWrite: SELECT granted, writes denied).
/// </summary>
[Collection("sql")]
public class PostingTests(SqlServerFixture sql)
{
    private static readonly DateOnly PostingDate = new(2026, 12, 5);

    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(sql, tenantId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private sealed record Books(Guid TenantId, Guid RooftopId, Guid CompanyId, Guid PeriodId, Guid SourceId,
        Guid Cash, Guid Sales, Guid Receivable);

    private async Task<T> AddAsync<T>(Guid tenant, T entity) where T : class
    {
        await using var db = As(tenant);
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    /// <summary>A company with an open December 2026 period, a source, three accounts and its journal number sequence.</summary>
    private async Task<Books> SetupAsync(Guid? tenant = null, Guid? rooftop = null)
    {
        var (t, r) = tenant is null ? await TestData.SeedTenantAsync(sql, "GL " + Unique()) : (tenant.Value, rooftop!.Value);
        await using var db = As(t);
        var company = new AccountingCompany
        {
            TenantId = t, Name = "Books " + Unique(), LegalName = "Example Motors LLC", DealerNumber = "DN" + Unique(),
            FiscalYearStartMonth = 1, BaseCurrency = "USD"
        };
        db.Add(company);
        await db.SaveChangesAsync();

        var roof = await db.Set<Rooftop>().SingleAsync(x => x.Id == r);
        roof.AccountingCompanyId = company.Id;
        var period = new FiscalPeriod
        {
            TenantId = t, AccountingCompanyId = company.Id, Year = 2026, Period = 12,
            StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2026, 12, 31), Status = FiscalPeriodStatus.Open
        };
        var source = new JournalSource { TenantId = t, Code = "VS" + Unique(), Name = "Vehicle sale" };
        var cash = NewAccount(t, company.Id, "1000", AccountType.Asset);
        var sales = NewAccount(t, company.Id, "4000", AccountType.Income);
        var receivable = NewAccount(t, company.Id, "1200", AccountType.Asset, ControlType.Customer);
        db.AddRange(period, source, cash, sales, receivable);
        db.Add(new NumberSequence
        {
            TenantId = t, ScopeType = SequenceScope.AccountingCompany, ScopeId = company.Id, Kind = SequenceKind.JournalEntry, NextValue = 1
        });
        await db.SaveChangesAsync();
        return new Books(t, r, company.Id, period.Id, source.Id, cash.Id, sales.Id, receivable.Id);
    }

    private static Account NewAccount(Guid t, Guid company, string number, AccountType type, ControlType control = ControlType.None)
        => new() { TenantId = t, AccountingCompanyId = company, Number = number, Name = "Acct " + number, Type = type, ControlType = control };

    private static JournalLineRequest Dr(Guid account, decimal amount, string? control = null, Guid? rooftop = null, Guid? department = null)
        => new(account, amount, 0m, control, department, rooftop, null);

    private static JournalLineRequest Cr(Guid account, decimal amount, string? control = null, Guid? rooftop = null, Guid? department = null)
        => new(account, 0m, amount, control, department, rooftop, null);

    private static PostJournalEntryRequest Request(Books b, IReadOnlyList<JournalLineRequest> lines, Guid? sourceDocumentId = null,
        Guid? reverses = null, DateOnly? date = null, Guid? companyId = null, short revision = 1)
        => new(companyId ?? b.CompanyId, b.SourceId, "Deal", sourceDocumentId, date ?? PostingDate, "Test entry", lines, reverses, revision);

    /// <summary>Posts in its own committed transaction, as a business module would at the end of its unit of work.</summary>
    private async Task<Guid> PostAsync(Books b, PostJournalEntryRequest req)
    {
        await using var db = As(b.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = await db.PostJournalEntryAsync(req, CancellationToken.None);
        await tx.CommitAsync();
        return id;
    }

    private async Task<SqlException> PostFailsAsync(Books b, PostJournalEntryRequest req)
    {
        await using var db = As(b.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        return await Assert.ThrowsAsync<SqlException>(() => db.PostJournalEntryAsync(req, CancellationToken.None));
    }

    private Task<SqlConnection> ReadAsync(Guid tenant) => Db.OpenAsync(sql.AdminConnectionString, tenant);

    private async Task<int> CountAsync(Guid tenant, string table)
    {
        await using var conn = await ReadAsync(tenant);
        return Convert.ToInt32(await Db.ScalarAsync(conn, $"SELECT COUNT(*) FROM accounting.{table}"));
    }

    private async Task<(decimal Debit, decimal Credit)?> BalanceAsync(Guid tenant, Guid account)
    {
        await using var conn = await ReadAsync(tenant);
        var rows = await Db.QueryAsync(conn, "SELECT DebitTotal, CreditTotal FROM accounting.AccountBalance WHERE AccountId = @a", ("@a", account));
        return rows.Count == 0 ? null : ((decimal)rows.Single()[0]!, (decimal)rows.Single()[1]!);
    }

    private async Task<long> NextJournalNumberAsync(Books b)
    {
        await using var db = As(b.TenantId);
        return await db.Set<NumberSequence>().Where(s => s.ScopeId == b.CompanyId && s.Kind == SequenceKind.JournalEntry)
            .Select(s => s.NextValue).SingleAsync();
    }

    private async Task AssertNothingPostedAsync(Books b)
    {
        Assert.Equal(0, await CountAsync(b.TenantId, "JournalEntry"));
        Assert.Equal(0, await CountAsync(b.TenantId, "JournalLine"));
        Assert.Equal(0, await CountAsync(b.TenantId, "AccountBalance"));
        Assert.Equal(1, await NextJournalNumberAsync(b));
    }

    [Fact]
    public async Task Balanced_entry_posts_and_updates_balances()
    {
        var b = await SetupAsync();
        var first = await PostAsync(b, Request(b, [Dr(b.Cash, 100m), Cr(b.Sales, 100m)]));
        await PostAsync(b, Request(b, [Dr(b.Cash, 50.25m), Cr(b.Sales, 30m), Cr(b.Sales, 20.25m)]));

        await using var conn = await ReadAsync(b.TenantId);
        var entry = (await Db.QueryAsync(conn, """
            SELECT Number, PeriodId, PostingDate, SourceId, AccountingCompanyId FROM accounting.JournalEntry WHERE Id = @id
            """, ("@id", first))).Single();
        Assert.Equal(1L, entry[0]);
        Assert.Equal(b.PeriodId, entry[1]);
        Assert.Equal(new DateTime(2026, 12, 5), entry[2]);
        Assert.Equal(b.SourceId, entry[3]);
        Assert.Equal(b.CompanyId, entry[4]);
        var lines = await Db.QueryAsync(conn, "SELECT [LineNo], AccountId, Debit, Credit FROM accounting.JournalLine WHERE EntryId = @id ORDER BY [LineNo]", ("@id", first));
        Assert.Equal(2, lines.Count);
        Assert.Equal([1, b.Cash, 100m, 0m], lines[0]);
        Assert.Equal([2, b.Sales, 0m, 100m], lines[1]);
        var numbers = (await Db.QueryAsync(conn, "SELECT Number FROM accounting.JournalEntry ORDER BY Number")).Select(r => (long)r[0]!);
        Assert.Equal([1L, 2L], numbers);

        Assert.Equal((150.25m, 0m), await BalanceAsync(b.TenantId, b.Cash));
        Assert.Equal((0m, 150.25m), await BalanceAsync(b.TenantId, b.Sales));
        Assert.Equal(3, await NextJournalNumberAsync(b)); // NextValue is the next number to hand out
    }

    [Fact]
    public async Task Entry_off_by_one_cent_throws_50001_and_writes_nothing()
    {
        var b = await SetupAsync();
        var e = await PostFailsAsync(b, Request(b, [Dr(b.Cash, 100.00m), Cr(b.Sales, 99.99m)]));
        Assert.Equal(50001, e.Number);
        await AssertNothingPostedAsync(b);
    }

    [Fact]
    public async Task Single_line_entry_throws_50001()
    {
        var b = await SetupAsync();
        Assert.Equal(50001, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 100m)]))).Number);
        Assert.Equal(50001, (await PostFailsAsync(b, Request(b, []))).Number);
        // A line that is neither a debit nor a credit is rejected up front too, not by the CHECK after the header is written.
        Assert.Equal(50001, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 100m), Cr(b.Sales, 100m), Dr(b.Cash, 0m)]))).Number);
        await AssertNothingPostedAsync(b);
    }

    [Fact]
    public async Task Posting_to_closed_period_throws_50002()
    {
        var b = await SetupAsync();
        // No period covers the date.
        Assert.Equal(50002, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 1m), Cr(b.Sales, 1m)], date: new DateOnly(2027, 1, 2)))).Number);

        await using (var db = As(b.TenantId))
        {
            var period = await db.Set<FiscalPeriod>().SingleAsync(p => p.Id == b.PeriodId);
            period.Status = FiscalPeriodStatus.Closed;
            await db.SaveChangesAsync();
        }

        Assert.Equal(50002, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 1m), Cr(b.Sales, 1m)]))).Number);
        await AssertNothingPostedAsync(b);
    }

    [Fact]
    public async Task Account_from_other_company_throws_50003()
    {
        var b = await SetupAsync();
        var other = await AddAsync(b.TenantId, new AccountingCompany
        {
            TenantId = b.TenantId, Name = "Other " + Unique(), LegalName = "Other LLC", DealerNumber = "X" + Unique(), FiscalYearStartMonth = 1, BaseCurrency = "USD"
        });
        var foreignAccount = await AddAsync(b.TenantId, NewAccount(b.TenantId, other.Id, "1000", AccountType.Asset));
        var foreignRooftop = await AddAsync(b.TenantId, new Rooftop
        {
            TenantId = b.TenantId, Name = "Other store", DealerCode = "D-" + Unique(), AccountingCompanyId = other.Id
        });
        var foreignDepartment = await AddAsync(b.TenantId, new Department
        {
            TenantId = b.TenantId, RooftopId = foreignRooftop.Id, Type = DepartmentType.Service, Name = "Service"
        });
        var original = await PostAsync(b, Request(b, [Dr(b.Cash, 5m), Cr(b.Sales, 5m)]));

        Assert.Equal(50003, (await PostFailsAsync(b, Request(b, [Dr(foreignAccount.Id, 10m), Cr(b.Sales, 10m)]))).Number);
        Assert.Equal(50003, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 10m, rooftop: foreignRooftop.Id), Cr(b.Sales, 10m)]))).Number);
        Assert.Equal(50003, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 10m, department: foreignDepartment.Id), Cr(b.Sales, 10m)]))).Number);
        // The company's own rooftop is fine.
        await PostAsync(b, Request(b, [Dr(b.Cash, 10m, rooftop: b.RooftopId), Cr(b.Sales, 10m)]));

        // Reversing an entry of company A while posting into company B.
        await using (var db = As(b.TenantId))
        {
            db.Add(new FiscalPeriod
            {
                TenantId = b.TenantId, AccountingCompanyId = other.Id, Year = 2026, Period = 12,
                StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2026, 12, 31), Status = FiscalPeriodStatus.Open
            });
            db.Add(new NumberSequence { TenantId = b.TenantId, ScopeType = SequenceScope.AccountingCompany, ScopeId = other.Id, Kind = SequenceKind.JournalEntry, NextValue = 1 });
            db.Add(NewAccount(b.TenantId, other.Id, "4000", AccountType.Income));
            await db.SaveChangesAsync();
        }

        Guid otherSales;
        await using (var db = As(b.TenantId))
            otherSales = await db.Set<Account>().Where(a => a.AccountingCompanyId == other.Id && a.Number == "4000").Select(a => a.Id).SingleAsync();
        Assert.Equal(50003, (await PostFailsAsync(b, Request(b, [Dr(foreignAccount.Id, 5m), Cr(otherSales, 5m)], reverses: original, companyId: other.Id))).Number);
    }

    [Fact]
    public async Task Other_tenants_company_is_invisible_to_posting()
    {
        var a = await SetupAsync();
        var b = await SetupAsync();
        // Tenant B names tenant A's company and accounts: RLS hides them, so the procedure rejects the posting.
        var e = await PostFailsAsync(b, Request(b, [Dr(a.Cash, 1m), Cr(a.Sales, 1m)], companyId: a.CompanyId));
        Assert.Equal(50003, e.Number);
        await AssertNothingPostedAsync(a);
        await AssertNothingPostedAsync(b);
    }

    [Fact]
    public async Task Control_account_line_without_control_number_throws_50004()
    {
        var b = await SetupAsync();
        Assert.Equal(50004, (await PostFailsAsync(b, Request(b, [Dr(b.Receivable, 10m), Cr(b.Sales, 10m)]))).Number);
        Assert.Equal(50004, (await PostFailsAsync(b, Request(b, [Dr(b.Receivable, 10m, "   "), Cr(b.Sales, 10m)]))).Number);
        await AssertNothingPostedAsync(b);

        await PostAsync(b, Request(b, [Dr(b.Receivable, 10m, "CUST-1001"), Cr(b.Sales, 10m)]));
        await using var conn = await ReadAsync(b.TenantId);
        Assert.Equal("CUST-1001", await Db.ScalarAsync(conn, "SELECT ControlNumber FROM accounting.JournalLine WHERE AccountId = @a", ("@a", b.Receivable)));
    }

    [Fact]
    public async Task Second_reversal_throws()
    {
        var b = await SetupAsync();
        var original = await PostAsync(b, Request(b, [Dr(b.Cash, 40m), Cr(b.Sales, 40m)], Guid.NewGuid()));
        await PostAsync(b, Request(b, [Cr(b.Cash, 40m), Dr(b.Sales, 40m)], reverses: original));

        var e = await PostFailsAsync(b, Request(b, [Cr(b.Cash, 40m), Dr(b.Sales, 40m)], reverses: original));
        Assert.Equal(50005, e.Number);
        Assert.Equal(2, await CountAsync(b.TenantId, "JournalEntry"));
    }

    /// <summary>Posts an original with a department, a rooftop and a control account, so a reversal must mirror all of them.</summary>
    private async Task<(Books B, Guid Original, Guid Department)> OriginalForReversalAsync()
    {
        var b = await SetupAsync();
        var department = await AddAsync(b.TenantId, new Department { TenantId = b.TenantId, RooftopId = b.RooftopId, Type = DepartmentType.NewSales, Name = "New" });
        var original = await PostAsync(b, Request(b,
        [
            Dr(b.Receivable, 60m, "CUST-7", rooftop: b.RooftopId), Dr(b.Cash, 40m),
            Cr(b.Sales, 100m, rooftop: b.RooftopId, department: department.Id)
        ], Guid.NewGuid()));
        return (b, original, department.Id);
    }

    private async Task AssertReversalRejectedAsync(Books b, Guid original, IReadOnlyList<JournalLineRequest> lines, int expected, DateOnly? date = null)
    {
        var e = await PostFailsAsync(b, Request(b, lines, reverses: original, date: date));
        Assert.Equal(expected, e.Number);
        // Nothing written, no number used, and the original stays reversible.
        Assert.Equal(1, await CountAsync(b.TenantId, "JournalEntry"));
        Assert.Equal(3, await CountAsync(b.TenantId, "JournalLine"));
        Assert.Equal(2, await NextJournalNumberAsync(b));
        Assert.Equal((40m, 0m), await BalanceAsync(b.TenantId, b.Cash));
    }

    private static JournalLineRequest[] ExactMirror(Books b, Guid department) =>
    [
        Cr(b.Receivable, 60m, " CUST-7 ", rooftop: b.RooftopId), // control numbers compare trimmed
        Dr(b.Sales, 70m, rooftop: b.RooftopId, department: department), Dr(b.Sales, 30m, rooftop: b.RooftopId, department: department), // split lines aggregate
        Cr(b.Cash, 40m),
    ];

    [Fact]
    public async Task Reversal_with_different_amounts_throws_50007()
    {
        var (b, original, dept) = await OriginalForReversalAsync();
        await AssertReversalRejectedAsync(b, original,
            [Cr(b.Receivable, 61m, "CUST-7", rooftop: b.RooftopId), Dr(b.Sales, 101m, rooftop: b.RooftopId, department: dept), Cr(b.Cash, 40m)], 50007);
        // Debits and credits not swapped (a repeat of the original rather than its reversal).
        await AssertReversalRejectedAsync(b, original,
            [Dr(b.Receivable, 60m, "CUST-7", rooftop: b.RooftopId), Dr(b.Cash, 40m), Cr(b.Sales, 100m, rooftop: b.RooftopId, department: dept)], 50007);
        await PostAsync(b, Request(b, ExactMirror(b, dept), reverses: original));
    }

    [Fact]
    public async Task Reversal_with_different_account_throws_50007()
    {
        var (b, original, dept) = await OriginalForReversalAsync();
        var other = await AddAsync(b.TenantId, NewAccount(b.TenantId, b.CompanyId, "1010", AccountType.Asset));
        await AssertReversalRejectedAsync(b, original,
            [Cr(b.Receivable, 60m, "CUST-7", rooftop: b.RooftopId), Dr(b.Sales, 100m, rooftop: b.RooftopId, department: dept), Cr(other.Id, 40m)], 50007);
        // Same accounts, but wrong department, rooftop or control number.
        await AssertReversalRejectedAsync(b, original,
            [Cr(b.Receivable, 60m, "CUST-7", rooftop: b.RooftopId), Dr(b.Sales, 100m, rooftop: b.RooftopId), Cr(b.Cash, 40m)], 50007);
        await AssertReversalRejectedAsync(b, original,
            [Cr(b.Receivable, 60m, "CUST-7"), Dr(b.Sales, 100m, rooftop: b.RooftopId, department: dept), Cr(b.Cash, 40m)], 50007);
        await AssertReversalRejectedAsync(b, original,
            [Cr(b.Receivable, 60m, "CUST-8", rooftop: b.RooftopId), Dr(b.Sales, 100m, rooftop: b.RooftopId, department: dept), Cr(b.Cash, 40m)], 50007);
    }

    [Fact]
    public async Task Partial_reversal_throws_50007()
    {
        var (b, original, dept) = await OriginalForReversalAsync();
        await AssertReversalRejectedAsync(b, original,
            [Cr(b.Receivable, 60m, "CUST-7", rooftop: b.RooftopId), Dr(b.Sales, 60m, rooftop: b.RooftopId, department: dept)], 50007);
        // Extra lines beyond the mirror are rejected too.
        await AssertReversalRejectedAsync(b, original, [.. ExactMirror(b, dept), Dr(b.Cash, 5m), Cr(b.Sales, 5m)], 50007);
    }

    [Fact]
    public async Task Reversal_dated_before_original_throws()
    {
        var (b, original, dept) = await OriginalForReversalAsync();
        await AssertReversalRejectedAsync(b, original, ExactMirror(b, dept), 50012, date: new DateOnly(2026, 12, 4));
        // Same day (or later) is fine.
        await PostAsync(b, Request(b, ExactMirror(b, dept), reverses: original, date: PostingDate));
    }

    [Fact]
    public async Task Reversal_entry_links_to_original()
    {
        var b = await SetupAsync();
        var deal = Guid.NewGuid();
        var original = await PostAsync(b, Request(b, [Dr(b.Cash, 75m), Cr(b.Sales, 75m)], deal));
        // The reversal may carry the same source document: the idempotency index covers originals only.
        var reversal = await PostAsync(b, Request(b, [Cr(b.Cash, 75m), Dr(b.Sales, 75m)], deal, reverses: original));
        // ... and re-posting revision 1 is still blocked: the original stays revision 1 (a corrected re-post is revision 2, see below).
        await using (var db = As(b.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<DuplicatePostingException>(() => db.PostJournalEntryAsync(Request(b, [Dr(b.Cash, 70m), Cr(b.Sales, 70m)], deal), CancellationToken.None));
        }

        await using var conn = await ReadAsync(b.TenantId);
        Assert.Equal(original, await Db.ScalarAsync(conn, "SELECT ReversesEntryId FROM accounting.JournalEntry WHERE Id = @id", ("@id", reversal)));
        Assert.Null(await Db.ScalarAsync(conn, "SELECT ReversesEntryId FROM accounting.JournalEntry WHERE Id = @id", ("@id", original)));
        Assert.Equal((75m, 75m), await BalanceAsync(b.TenantId, b.Cash));
        Assert.Equal((75m, 75m), await BalanceAsync(b.TenantId, b.Sales));
    }

    [Fact]
    public async Task Duplicate_source_document_throws_DuplicatePostingException()
    {
        var b = await SetupAsync();
        var deal = Guid.NewGuid();
        await PostAsync(b, Request(b, [Dr(b.Cash, 10m), Cr(b.Sales, 10m)], deal));

        // A retry after a timeout posts the same document again.
        await using (var db = As(b.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var e = await Assert.ThrowsAsync<DuplicatePostingException>(() => db.PostJournalEntryAsync(Request(b, [Dr(b.Cash, 10m), Cr(b.Sales, 10m)], deal), CancellationToken.None));
            Assert.Equal(2601, Assert.IsType<SqlException>(e.InnerException).Number);
        }

        Assert.Equal(1, await CountAsync(b.TenantId, "JournalEntry"));
        Assert.Equal((10m, 0m), await BalanceAsync(b.TenantId, b.Cash));
        Assert.Equal(2, await NextJournalNumberAsync(b));
        // Entries without a source document are not deduplicated.
        await PostAsync(b, Request(b, [Dr(b.Cash, 1m), Cr(b.Sales, 1m)]));
        await PostAsync(b, Request(b, [Dr(b.Cash, 1m), Cr(b.Sales, 1m)]));
        Assert.Equal(3, await CountAsync(b.TenantId, "JournalEntry"));
    }

    // Ruling R15: reverse-and-rebook of a deal / reopen-and-reclose of an RO posts the same source document again as revision n + 1.
    [Fact]
    public async Task Reversed_source_document_can_be_reposted_as_next_revision()
    {
        var b = await SetupAsync();
        var deal = Guid.NewGuid();
        var rev1 = await PostAsync(b, Request(b, [Dr(b.Cash, 50m), Cr(b.Sales, 50m)], deal));
        await PostAsync(b, Request(b, [Cr(b.Cash, 50m), Dr(b.Sales, 50m)], deal, reverses: rev1));
        var rev2 = await PostAsync(b, Request(b, [Dr(b.Cash, 45m), Cr(b.Sales, 45m)], deal, revision: 2));

        await using (var conn = await ReadAsync(b.TenantId))
        {
            Assert.Equal((short)1, await Db.ScalarAsync(conn, "SELECT SourceRevision FROM accounting.JournalEntry WHERE Id = @id", ("@id", rev1)));
            Assert.Equal((short)2, await Db.ScalarAsync(conn, "SELECT SourceRevision FROM accounting.JournalEntry WHERE Id = @id", ("@id", rev2)));
            // The reversal records the revision it undoes.
            Assert.Equal((short)1, await Db.ScalarAsync(conn, "SELECT SourceRevision FROM accounting.JournalEntry WHERE ReversesEntryId = @id", ("@id", rev1)));
        }

        Assert.Equal((95m, 50m), await BalanceAsync(b.TenantId, b.Cash));

        // ... and again: reverse revision 2, post revision 3.
        await PostAsync(b, Request(b, [Cr(b.Cash, 45m), Dr(b.Sales, 45m)], deal, reverses: rev2));
        await PostAsync(b, Request(b, [Dr(b.Cash, 44m), Cr(b.Sales, 44m)], deal, revision: 3));
        Assert.Equal(5, await CountAsync(b.TenantId, "JournalEntry"));
    }

    [Fact]
    public async Task Next_revision_while_previous_unreversed_throws_50013_and_writes_nothing()
    {
        var b = await SetupAsync();
        var deal = Guid.NewGuid();
        await PostAsync(b, Request(b, [Dr(b.Cash, 50m), Cr(b.Sales, 50m)], deal));

        var e = await PostFailsAsync(b, Request(b, [Dr(b.Cash, 45m), Cr(b.Sales, 45m)], deal, revision: 2));
        Assert.Equal(50013, e.Number);
        Assert.Equal(1, await CountAsync(b.TenantId, "JournalEntry"));
        Assert.Equal(2, await NextJournalNumberAsync(b));
        Assert.Equal((50m, 0m), await BalanceAsync(b.TenantId, b.Cash));
    }

    [Fact]
    public async Task Skipping_a_revision_throws_50013()
    {
        var b = await SetupAsync();
        var deal = Guid.NewGuid();
        // Revision 2 of a document that was never posted.
        Assert.Equal(50013, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 5m), Cr(b.Sales, 5m)], deal, revision: 2))).Number);
        // Revision 0 / negative are never valid.
        Assert.Equal(50013, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 5m), Cr(b.Sales, 5m)], deal, revision: 0))).Number);
        Assert.Equal(50013, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 5m), Cr(b.Sales, 5m)], revision: 2))).Number);
        await AssertNothingPostedAsync(b);

        var rev1 = await PostAsync(b, Request(b, [Dr(b.Cash, 50m), Cr(b.Sales, 50m)], deal));
        await PostAsync(b, Request(b, [Cr(b.Cash, 50m), Dr(b.Sales, 50m)], deal, reverses: rev1));
        var e = await PostFailsAsync(b, Request(b, [Dr(b.Cash, 45m), Cr(b.Sales, 45m)], deal, revision: 3));
        Assert.Equal(50013, e.Number);
        Assert.Equal(2, await CountAsync(b.TenantId, "JournalEntry"));
        Assert.Equal(3, await NextJournalNumberAsync(b));
    }

    [Fact]
    public async Task Duplicate_revision_throws_DuplicatePostingException()
    {
        var b = await SetupAsync();
        var deal = Guid.NewGuid();
        var rev1 = await PostAsync(b, Request(b, [Dr(b.Cash, 50m), Cr(b.Sales, 50m)], deal));
        await PostAsync(b, Request(b, [Cr(b.Cash, 50m), Dr(b.Sales, 50m)], deal, reverses: rev1));
        await PostAsync(b, Request(b, [Dr(b.Cash, 45m), Cr(b.Sales, 45m)], deal, revision: 2));

        foreach (var revision in new short[] { 2, 1 })
        {
            await using var db = As(b.TenantId);
            await using var tx = await db.Database.BeginTransactionAsync();
            var e = await Assert.ThrowsAsync<DuplicatePostingException>(() =>
                db.PostJournalEntryAsync(Request(b, [Dr(b.Cash, 45m), Cr(b.Sales, 45m)], deal, revision: revision), CancellationToken.None));
            Assert.Equal(2601, Assert.IsType<SqlException>(e.InnerException).Number);
        }

        Assert.Equal(3, await CountAsync(b.TenantId, "JournalEntry"));
    }

    [Fact]
    public async Task Posting_failure_dooms_caller_transaction_without_error_266()
    {
        var b = await SetupAsync();
        var businessCode = "BIZ" + Unique();
        await using (var db = As(b.TenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Add(new JournalSource { TenantId = b.TenantId, Code = businessCode, Name = "Business write before posting" });
            await db.SaveChangesAsync();

            var e = await Assert.ThrowsAsync<SqlException>(() => db.PostJournalEntryAsync(Request(b, [Dr(b.Cash, 10m), Cr(b.Sales, 9m)]), CancellationToken.None));
            Assert.Equal(50001, e.Number);
            Assert.DoesNotContain(e.Errors.Cast<SqlError>(), x => x.Number == 266);

            // The server already rolled the transaction back (XACT_ABORT); the caller's rollback must still end cleanly.
            await tx.RollbackAsync();
            Assert.Equal(0, Convert.ToInt32(await db.Database.SqlQueryRaw<int>("SELECT @@TRANCOUNT AS Value").SingleAsync()));
        }

        await using (var db = As(b.TenantId))
            Assert.False(await db.Set<JournalSource>().AnyAsync(s => s.Code == businessCode));
        await AssertNothingPostedAsync(b);
    }

    [Fact]
    public async Task Call_without_transaction_throws_50009()
    {
        var b = await SetupAsync();
        await using (var db = As(b.TenantId))
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.PostJournalEntryAsync(Request(b, [Dr(b.Cash, 1m), Cr(b.Sales, 1m)]), CancellationToken.None));

        // The procedure enforces it too, for callers that bypass the wrapper.
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, b.TenantId);
        await using var cmd = new SqlCommand("accounting.usp_PostJournalEntry", conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@AccountingCompanyId", b.CompanyId);
        cmd.Parameters.AddWithValue("@SourceId", b.SourceId);
        cmd.Parameters.AddWithValue("@SourceDocumentType", "Deal");
        cmd.Parameters.AddWithValue("@SourceDocumentId", DBNull.Value);
        cmd.Parameters.Add("@PostingDate", SqlDbType.Date).Value = new DateTime(2026, 12, 5);
        cmd.Parameters.AddWithValue("@Description", "no transaction");
        var lines = new DataTable();
        foreach (var (name, type) in new[] { ("LineNo", typeof(int)), ("AccountId", typeof(Guid)), ("Debit", typeof(decimal)), ("Credit", typeof(decimal)),
                     ("ControlNumber", typeof(string)), ("DepartmentId", typeof(Guid)), ("RooftopId", typeof(Guid)), ("Memo", typeof(string)) })
            lines.Columns.Add(name, type);
        lines.Rows.Add(1, b.Cash, 1m, 0m, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        lines.Rows.Add(2, b.Sales, 0m, 1m, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        var p = cmd.Parameters.AddWithValue("@Lines", lines);
        p.SqlDbType = SqlDbType.Structured;
        p.TypeName = "accounting.JournalLineInput";
        cmd.Parameters.Add("@EntryId", SqlDbType.UniqueIdentifier).Direction = ParameterDirection.Output;

        var e = await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal(50009, e.Number);
        await AssertNothingPostedAsync(b);
    }

    [Fact]
    public async Task Twenty_parallel_postings_to_same_accounts_all_succeed_and_balance()
    {
        var b = await SetupAsync();
        var amounts = Enumerable.Range(1, 20).Select(i => i * 1.01m).ToArray();
        using var start = new SemaphoreSlim(0);
        var tasks = amounts.Select(async (amount, i) =>
        {
            await using var db = As(b.TenantId);
            await db.Database.OpenConnectionAsync();
            await using var tx = await db.Database.BeginTransactionAsync();
            await start.WaitAsync();
            // Alternate the line order, so lock ordering inside the procedure (not the caller) must prevent deadlocks.
            IReadOnlyList<JournalLineRequest> lines = i % 2 == 0
                ? [Dr(b.Cash, amount), Cr(b.Sales, amount)]
                : [Cr(b.Sales, amount), Dr(b.Cash, amount)];
            var id = await db.PostJournalEntryAsync(Request(b, lines, Guid.NewGuid()), CancellationToken.None);
            await tx.CommitAsync();
            return id;
        }).ToArray();
        start.Release(tasks.Length);
        var ids = await Task.WhenAll(tasks);

        Assert.Equal(20, ids.Distinct().Count());
        var total = amounts.Sum();
        Assert.Equal((total, 0m), await BalanceAsync(b.TenantId, b.Cash));
        Assert.Equal((0m, total), await BalanceAsync(b.TenantId, b.Sales));
        await using var conn = await ReadAsync(b.TenantId);
        var numbers = (await Db.QueryAsync(conn, "SELECT Number FROM accounting.JournalEntry ORDER BY Number")).Select(r => (long)r[0]!);
        Assert.Equal(Enumerable.Range(1, 20).Select(n => (long)n), numbers);
        var sums = (await Db.QueryAsync(conn, "SELECT SUM(Debit), SUM(Credit) FROM accounting.JournalLine")).Single();
        Assert.Equal(total, sums[0]);
        Assert.Equal(total, sums[1]);
        Assert.Equal(21, await NextJournalNumberAsync(b));
    }

    [Fact]
    public async Task Period_close_waits_for_inflight_posting()
    {
        var b = await SetupAsync();
        await using var poster = As(b.TenantId);
        await using var tx = await poster.Database.BeginTransactionAsync();
        var inflight = await poster.PostJournalEntryAsync(Request(b, [Dr(b.Cash, 12m), Cr(b.Sales, 12m)]), CancellationToken.None);
        var posterSpid = Convert.ToInt16(await poster.Database.SqlQueryRaw<short>("SELECT @@SPID AS Value").SingleAsync());

        // 1. With a short lock timeout the close cannot get the period row while the posting is open.
        await using (var closer = await Db.OpenAsync(sql.AppConnectionString, b.TenantId))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(closer,
                "SET LOCK_TIMEOUT 200; UPDATE accounting.FiscalPeriod SET Status = N'Closed' WHERE Id = @p;", ("@p", b.PeriodId)));
            Assert.Equal(1222, e.Number);
        }

        // 2. A close without a timeout is blocked by the posting session (observed, not slept on) and finishes after the commit.
        await using var closer2 = await Db.OpenAsync(sql.AppConnectionString, b.TenantId);
        var closerSpid = Convert.ToInt16(await Db.ScalarAsync(closer2, "SELECT @@SPID"));
        var close = Db.ExecAsync(closer2, "UPDATE accounting.FiscalPeriod SET Status = N'Closed' WHERE Id = @p;", ("@p", b.PeriodId));
        await WaitUntilBlockedAsync(closerSpid, posterSpid);
        Assert.False(close.IsCompleted);

        await tx.CommitAsync();
        Assert.Equal(1, await close.WaitAsync(TimeSpan.FromSeconds(30)));

        // The in-flight posting landed in the period before it closed; the next one is rejected.
        await using (var conn = await ReadAsync(b.TenantId))
            Assert.Equal(b.PeriodId, await Db.ScalarAsync(conn, "SELECT PeriodId FROM accounting.JournalEntry WHERE Id = @id", ("@id", inflight)));
        Assert.Equal(50002, (await PostFailsAsync(b, Request(b, [Dr(b.Cash, 1m), Cr(b.Sales, 1m)]))).Number);
    }

    /// <summary>Polls sys.dm_exec_requests (admin) until <paramref name="waiter"/> is blocked by <paramref name="holder"/>.</summary>
    private async Task WaitUntilBlockedAsync(short waiter, short holder)
    {
        await using var admin = await Db.OpenAsync(sql.AdminConnectionString);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var blocker = await Db.ScalarAsync(admin, "SELECT blocking_session_id FROM sys.dm_exec_requests WHERE session_id = @s", ("@s", waiter));
            if (blocker is not null && Convert.ToInt16(blocker) == holder)
                return;
            Assert.True(DateTime.UtcNow < deadline, $"Session {waiter} was never blocked by {holder} (blocker: {blocker ?? "none"}).");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Two_rooftops_share_one_set_of_books()
    {
        var b = await SetupAsync();
        var second = await AddAsync(b.TenantId, new Rooftop
        {
            TenantId = b.TenantId, Name = "Second store", DealerCode = "D-" + Unique(), AccountingCompanyId = b.CompanyId
        });
        var e1 = await PostAsync(b, Request(b, [Dr(b.Cash, 20m, rooftop: b.RooftopId), Cr(b.Sales, 20m, rooftop: b.RooftopId)]));
        var e2 = await PostAsync(b, Request(b, [Dr(b.Cash, 30m, rooftop: second.Id), Cr(b.Sales, 30m, rooftop: second.Id)]));

        await using var conn = await ReadAsync(b.TenantId);
        // One journal number sequence and one balance per account for the company, with the store kept on each line.
        Assert.Equal(1L, await Db.ScalarAsync(conn, "SELECT Number FROM accounting.JournalEntry WHERE Id = @id", ("@id", e1)));
        Assert.Equal(2L, await Db.ScalarAsync(conn, "SELECT Number FROM accounting.JournalEntry WHERE Id = @id", ("@id", e2)));
        var byStore = await Db.QueryAsync(conn, "SELECT RooftopId, SUM(Debit) FROM accounting.JournalLine GROUP BY RooftopId ORDER BY SUM(Debit)");
        Assert.Equal([b.RooftopId, 20m], byStore[0]);
        Assert.Equal([second.Id, 30m], byStore[1]);
        Assert.Equal((50m, 0m), await BalanceAsync(b.TenantId, b.Cash));

        // A rooftop may only point at its own tenant's company (composite FK).
        var other = await SetupAsync();
        await using var db = As(other.TenantId);
        db.Add(new Rooftop { TenantId = other.TenantId, Name = "Sneaky", DealerCode = "D-" + Unique(), AccountingCompanyId = b.CompanyId });
        var fk = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Assert.IsType<SqlException>(fk.InnerException).Number);
    }

    [Fact]
    public async Task App_role_cannot_insert_journal_line_directly()
    {
        var b = await SetupAsync();
        var entry = await PostAsync(b, Request(b, [Dr(b.Cash, 5m), Cr(b.Sales, 5m)]));
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, b.TenantId);

        foreach (var statement in new[]
                 {
                     "INSERT accounting.JournalLine (Id, TenantId, AccountingCompanyId, EntryId, [LineNo], AccountId, Debit, Credit, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @c, @e, 9, @a, 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME())",
                     "UPDATE accounting.JournalLine SET Debit = 6 WHERE EntryId = @e",
                     "DELETE accounting.JournalLine WHERE EntryId = @e",
                     "UPDATE accounting.JournalEntry SET Description = N'x' WHERE Id = @e",
                     "DELETE accounting.JournalEntry WHERE Id = @e",
                     "INSERT accounting.AccountBalance (Id, TenantId, AccountingCompanyId, AccountId, PeriodId, DebitTotal, CreditTotal, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @c, @a, @p, 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME())",
                     "UPDATE accounting.AccountBalance SET DebitTotal = 0 WHERE AccountId = @a",
                     "DELETE accounting.AccountBalance WHERE AccountId = @a",
                     "INSERT accounting.JournalEntry (Id, TenantId, AccountingCompanyId, Number, SourceId, SourceDocumentType, PostingDate, PeriodId, Description, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @c, 99, @c, N'Deal', '2026-12-05', @p, N'x', SYSUTCDATETIME(), SYSUTCDATETIME())",
                 })
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, statement,
                ("@t", b.TenantId), ("@c", b.CompanyId), ("@e", entry), ("@a", b.Cash), ("@p", b.PeriodId)));
            Assert.True(Db.IsPermissionDenied(e), $"{statement}: expected permission denied, got {e.Number}: {e.Message}");
        }

        // What the app may do instead: execute the procedure, and use its table type (granted by usp_ApplyGrants from ProcAccess).
        Assert.Equal(1, Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT HAS_PERMS_BY_NAME(N'accounting.usp_PostJournalEntry', N'OBJECT', N'EXECUTE')")));
        await using (var admin = await Db.OpenAsync(sql.AdminConnectionString))
            Assert.Equal(1, Convert.ToInt32(await Db.ScalarAsync(admin, """
                SELECT COUNT(*) FROM sys.database_permissions p JOIN sys.types t ON p.class = 6 AND t.user_type_id = p.major_id
                WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app') AND p.permission_name = 'EXECUTE' AND p.state = 'G'
                  AND SCHEMA_NAME(t.schema_id) = N'accounting' AND t.name = N'JournalLineInput'
                """)));

        // The EF model is read-only for the ledger: SaveChanges refuses before any SQL is sent.
        await using var db = As(b.TenantId);
        db.Add(new JournalLine { TenantId = b.TenantId, AccountingCompanyId = b.CompanyId, EntryId = entry, LineNo = 9, AccountId = b.Cash, Debit = 1m });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task App_reads_ledger_of_own_tenant_only()
    {
        var a = await SetupAsync();
        var b = await SetupAsync();
        var entryA = await PostAsync(a, Request(a, [Dr(a.Cash, 11m), Cr(a.Sales, 11m)]));
        await PostAsync(b, Request(b, [Dr(b.Cash, 22m), Cr(b.Sales, 22m)]));
        await PostAsync(b, Request(b, [Dr(b.Cash, 33m), Cr(b.Sales, 33m)]));

        // Raw SELECT on the app login: granted, and RLS limits it to the tenant's own rows.
        foreach (var (books, entries) in new[] { (a, 1), (b, 2) })
        {
            await using var conn = await Db.OpenAsync(sql.AppConnectionString, books.TenantId);
            Assert.Equal(entries, Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM accounting.JournalEntry")));
            Assert.Equal(entries * 2, Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM accounting.JournalLine")));
            Assert.Equal(2, Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM accounting.AccountBalance")));
            Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM accounting.JournalLine WHERE TenantId <> @t", ("@t", books.TenantId))));
        }

        // The read-only EF mapping works for dp_app through a tenant scope.
        await using var db = As(a.TenantId);
        var entry = await db.Set<JournalEntry>().Include(e => e.Lines).SingleAsync();
        Assert.Equal(entryA, entry.Id);
        Assert.Equal(1L, entry.Number);
        Assert.Equal(PostingDate, entry.PostingDate);
        Assert.Equal([(1, a.Cash, 11m, 0m), (2, a.Sales, 0m, 11m)],
            entry.Lines.OrderBy(l => l.LineNo).Select(l => (l.LineNo, l.AccountId, l.Debit, l.Credit)));
        var cash = await db.Set<AccountBalance>().SingleAsync(x => x.AccountId == a.Cash);
        Assert.Equal((11m, 0m, AccountBalance.NoDepartment, a.PeriodId), (cash.DebitTotal, cash.CreditTotal, cash.DepartmentId, cash.PeriodId));
        Assert.False(await db.Set<JournalLine>().AnyAsync(l => l.TenantId == b.TenantId));
    }

    [Fact]
    public async Task Updating_posted_line_throws_even_for_admin()
    {
        var b = await SetupAsync();
        var entry = await PostAsync(b, Request(b, [Dr(b.Cash, 5m), Cr(b.Sales, 5m)]));
        await using var admin = await Db.OpenAsync(sql.AdminConnectionString, b.TenantId);

        foreach (var statement in new[]
                 {
                     "UPDATE accounting.JournalLine SET Memo = N'edited' WHERE EntryId = @e",
                     "UPDATE accounting.JournalLine SET Debit = Debit + 1 WHERE EntryId = @e AND Debit > 0",
                     "DELETE accounting.JournalLine WHERE EntryId = @e",
                     "UPDATE accounting.JournalEntry SET Description = N'edited' WHERE Id = @e",
                     "UPDATE accounting.JournalEntry SET PostingDate = DATEADD(day, 1, PostingDate) WHERE Id = @e",
                 })
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(admin, statement, ("@e", entry)));
            Assert.True(e.Number is 50010 or 50011, $"{statement}: expected the ledger trigger, got {e.Number}: {e.Message}");
        }

        // Deleting a header is stopped by its lines' FK before the AFTER trigger runs (the trigger is the backstop).
        var del = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(admin, "DELETE accounting.JournalEntry WHERE Id = @e", ("@e", entry)));
        Assert.True(del.Number is 547 or 50010, $"expected FK or trigger, got {del.Number}: {del.Message}");

        Assert.Equal(2, Convert.ToInt32(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM accounting.JournalLine WHERE EntryId = @e AND Memo IS NULL", ("@e", entry))));
        Assert.Equal((5m, 0m), await BalanceAsync(b.TenantId, b.Cash));
    }

    [Fact]
    public async Task Stock_unit_cost_journal_entry_fk_is_tenant_composite()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var fks = await Db.QueryAsync(conn, """
            SELECT COL_NAME(c.parent_object_id, c.parent_column_id)
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns c ON c.constraint_object_id = f.object_id
            WHERE f.parent_object_id = OBJECT_ID(N'inventory.StockUnitCost') AND f.referenced_object_id = OBJECT_ID(N'accounting.JournalEntry')
            ORDER BY c.constraint_column_id
            """);
        Assert.Equal(["TenantId", "JournalEntryId"], fks.Select(r => (string)r[0]!));
    }
}

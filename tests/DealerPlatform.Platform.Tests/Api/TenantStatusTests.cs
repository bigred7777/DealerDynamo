using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 5 Task 2: a tenant status change needs a reason (1-500 characters), keeps a trial end date only for Trial, refuses to reopen a
/// Closed tenant, and audits the reason and the operator.
/// </summary>
[Collection("platform")]
public sealed class TenantStatusTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string TenantClosed = "https://dealer-platform/errors/tenant-closed";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Status " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static Task<HttpResponseMessage> PostStatusAsync(Operator op, Guid tenantId, object body) =>
        op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/status", body);

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var root = JsonDocument.Parse(body).RootElement.Clone();
        Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
    }

    private async Task<(string Status, DateTime? TrialEndsAt)> TenantRowAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var row = Assert.Single(await Db.QueryAsync(admin, "SELECT Status, TrialEndsAt FROM platform.Tenant WHERE Id = @t", ("@t", tenantId)));
        return ((string)row[0]!, (DateTime?)row[1]);
    }

    private async Task<int> AuditCountAsync(Guid tenantId)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(admin,
            "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:SetTenantStatus'", ("@t", tenantId)))!;
    }

    /// <summary>EXEC platform.usp_SetTenantStatus on the platform login, as the tenant; the SQL error number, or null on success.</summary>
    private async Task<int?> ProcAsync(Guid tenantId, string status, string? reason, DateTime? trialEndsAt = null)
    {
        await using var conn = await Db.OpenAsync(Sql.PlatformConnectionString, tenantId);
        try
        {
            await Db.ExecAsync(conn, "EXEC platform.usp_SetTenantStatus @Status = @s, @Reason = @r, @TrialEndsAt = @e",
                ("@s", status), ("@r", (object?)reason ?? DBNull.Value), ("@e", (object?)trialEndsAt ?? DBNull.Value));
            return null;
        }
        catch (SqlException e)
        {
            return e.Number;
        }
    }

    [Fact]
    public async Task Status_change_needs_a_reason()
    {
        var t = await TenantAsync();
        var op = await OperatorAsync();

        foreach (var body in new object[]
                 {
                     new { status = "Suspended" },
                     new { status = "Suspended", reason = "   " },
                     new { status = "Suspended", reason = new string('x', 501) },
                 })
        {
            var problem = await ProblemAsync(await PostStatusAsync(op, t, body), HttpStatusCode.BadRequest, ValidationFailed);
            Assert.True(problem.GetProperty("errors").TryGetProperty("reason", out _), problem.ToString());
        }
        Assert.Equal("Active", (await TenantRowAsync(t)).Status);

        // The procedure refuses a blank or missing reason itself (50075), whoever calls it.
        Assert.Equal(50075, await ProcAsync(t, "Suspended", null));
        Assert.Equal(50075, await ProcAsync(t, "Suspended", "  "));
        Assert.Equal("Active", (await TenantRowAsync(t)).Status);

        await ExpectAsync(await PostStatusAsync(op, t, new { status = "Suspended", reason = new string('x', 500) }), HttpStatusCode.NoContent);
        Assert.Equal("Suspended", (await TenantRowAsync(t)).Status);
    }

    [Fact]
    public async Task Status_change_audits_reason_and_operator()
    {
        var t = await TenantAsync();
        var op = await OperatorAsync();
        await ExpectAsync(await PostStatusAsync(op, t, new { status = "Suspended", reason = "Unpaid invoice 4417" }), HttpStatusCode.NoContent);

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        var row = Assert.Single(await Db.QueryAsync(admin,
            "SELECT BeforeJson, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:SetTenantStatus'", ("@t", t)));
        using var before = JsonDocument.Parse((string)row[0]!);
        using var after = JsonDocument.Parse((string)row[1]!);
        Assert.Equal("Active", before.RootElement.GetProperty("Status").GetString());
        Assert.Equal("Suspended", after.RootElement.GetProperty("Status").GetString());
        Assert.Equal("Unpaid invoice 4417", after.RootElement.GetProperty("Reason").GetString());
        Assert.Equal(op.AccountId.ToString("D"), after.RootElement.GetProperty("Operator").GetString(), ignoreCase: true);
        Assert.False(after.RootElement.TryGetProperty("TrialEndsAt", out var ends) && ends.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task Trial_end_date_is_stored_and_cleared_on_other_status()
    {
        var t = await TenantAsync();
        var op = await OperatorAsync();
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var ends = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(30);

        // In the past, or with a status other than Trial: 400, nothing changes.
        var past = await ProblemAsync(await PostStatusAsync(op, t, new { status = "Trial", reason = "Extend", trialEndsAt = now.AddMinutes(-1) }),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(past.GetProperty("errors").TryGetProperty("trialEndsAt", out _), past.ToString());
        var notTrial = await ProblemAsync(await PostStatusAsync(op, t, new { status = "Active", reason = "Paid", trialEndsAt = ends }),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(notTrial.GetProperty("errors").TryGetProperty("trialEndsAt", out _), notTrial.ToString());
        Assert.Equal(("Active", (DateTime?)null), await TenantRowAsync(t));

        await ExpectAsync(await PostStatusAsync(op, t, new { status = "Trial", reason = "Pilot", trialEndsAt = ends }), HttpStatusCode.NoContent);
        Assert.Equal(("Trial", (DateTime?)ends), await TenantRowAsync(t));

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
        {
            var after = (string)(await Db.ScalarAsync(admin,
                "SELECT TOP (1) AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:SetTenantStatus' ORDER BY At DESC, Id", ("@t", t)))!;
            using var json = JsonDocument.Parse(after);
            Assert.Equal(ends, json.RootElement.GetProperty("TrialEndsAt").GetDateTime());
        }

        await ExpectAsync(await PostStatusAsync(op, t, new { status = "Active", reason = "Converted" }), HttpStatusCode.NoContent);
        Assert.Equal(("Active", (DateTime?)null), await TenantRowAsync(t));

        // The procedure clears a trial end date passed with any other status.
        Assert.Null(await ProcAsync(t, "Trial", "Pilot again", ends));
        Assert.Equal(("Trial", (DateTime?)ends), await TenantRowAsync(t));
        Assert.Null(await ProcAsync(t, "Suspended", "Paused", ends));
        Assert.Equal(("Suspended", (DateTime?)null), await TenantRowAsync(t));
    }

    [Fact]
    public async Task Closed_cannot_be_reopened()
    {
        var t = await TenantAsync();
        var op = await OperatorAsync();
        await ExpectAsync(await PostStatusAsync(op, t, new { status = "Closed", reason = "Dealer left" }), HttpStatusCode.NoContent);

        foreach (var status in new[] { "Active", "Trial", "Suspended", "Closed" })
            await ProblemAsync(await PostStatusAsync(op, t, new { status, reason = "Reopen" }), HttpStatusCode.Conflict, TenantClosed);
        Assert.Equal(50076, await ProcAsync(t, "Active", "Reopen"));

        Assert.Equal(("Closed", (DateTime?)null), await TenantRowAsync(t));
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        Assert.Equal(1, await Db.ScalarAsync(admin,
            "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:SetTenantStatus'", ("@t", t)));
    }

    [Fact]
    public async Task Status_trial_end_date_and_audit_commit_or_roll_back_together()
    {
        var t = await TenantAsync();
        var ends = new DateTime(2031, 3, 1, 0, 0, 0, DateTimeKind.Utc);

        // The helper runs inside the procedure's transaction: a caller's transaction that rolls back takes all three with it.
        await using (var conn = await Db.OpenAsync(Sql.PlatformConnectionString, t))
            await Db.ExecAsync(conn, """
                BEGIN TRANSACTION;
                EXEC platform.usp_SetTenantStatus @Status = N'Trial', @Reason = N'Rolled back', @TrialEndsAt = @e;
                IF NOT EXISTS (SELECT 1 FROM platform.Tenant WHERE Id = @t AND TrialEndsAt = @e) THROW 59999, N'helper did not run', 1;
                ROLLBACK TRANSACTION;
                """, ("@e", ends), ("@t", t));
        Assert.Equal(("Active", (DateTime?)null), await TenantRowAsync(t));
        Assert.Equal(0, await AuditCountAsync(t));

        // A successful Trial change: status, trial end date and audit row are all there.
        Assert.Null(await ProcAsync(t, "Trial", "Pilot", ends));
        Assert.Equal(("Trial", (DateTime?)ends), await TenantRowAsync(t));
        Assert.Equal(1, await AuditCountAsync(t));

        // A refused change (Closed -> Trial) changes none of them.
        Assert.Null(await ProcAsync(t, "Closed", "Dealer left"));
        Assert.Equal(50076, await ProcAsync(t, "Trial", "Reopen", ends));
        Assert.Equal(("Closed", (DateTime?)null), await TenantRowAsync(t));
        Assert.Equal(2, await AuditCountAsync(t));
    }

    [Fact]
    public async Task Trial_end_date_helper_cannot_be_executed_directly()
    {
        var t = await TenantAsync();
        foreach (var login in new[] { Sql.AppConnectionString, Sql.PlatformConnectionString })
        {
            await using var conn = await Db.OpenAsync(login, t);
            var e = await Assert.ThrowsAsync<SqlException>(() =>
                Db.ExecAsync(conn, "EXEC platform.usp_SetTenantTrialEndsAt @TrialEndsAt = @e", ("@e", new DateTime(2031, 3, 1, 0, 0, 0, DateTimeKind.Utc))));
            Assert.True(Db.IsPermissionDenied(e), $"{e.Number}: {e.Message}");
        }
        Assert.Equal(("Active", (DateTime?)null), await TenantRowAsync(t));
    }

    [Fact]
    public async Task Status_name_is_accepted_in_any_case()
    {
        var t = await TenantAsync();
        var op = await OperatorAsync();
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var ends = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(14);

        await ExpectAsync(await PostStatusAsync(op, t, new { status = "trial", reason = "Pilot", trialEndsAt = ends }), HttpStatusCode.NoContent);
        Assert.Equal(("Trial", (DateTime?)ends), await TenantRowAsync(t));
        await ExpectAsync(await PostStatusAsync(op, t, new { status = " SUSPENDED ", reason = "Paused" }), HttpStatusCode.NoContent);
        Assert.Equal(("Suspended", (DateTime?)null), await TenantRowAsync(t));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests;

/// <summary>
/// Plan 3 Task 4: <c>PUT/GET /api/customers/{id}/sensitive</c>, row-bound field encryption (AAD carries the CustomerId), the read
/// audit, and that no value, last-4 or ciphertext reaches a response it should not, a problem document or the logs.
/// </summary>
[Collection("platform")]
public sealed class SensitiveDataTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string ServerError = "https://dealer-platform/errors/server-error";

    private static readonly string[] Writer = ["customer.read", "customer.write"];
    private static readonly string[] WriterReader = ["customer.read", "customer.write", "customer.sensitive.read"];

    // Distinctive values, so a search of logs and bodies cannot match by accident.
    private const string Ssn = "219-47-8352";
    private const string SsnDigits = "219478352";
    private const string Last4 = "8352";
    private const string Dob = "1975-03-14";
    private const string License = "QZ7-4419-XKV";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(SignedInUser User, Guid TenantId, Guid Rooftop)> UserAsync(string[] permissions, Guid? tenant = null, Guid? rooftop = null)
    {
        Guid tenantId, a;
        if (tenant is { } t && rooftop is { } r)
            (tenantId, a) = (t, r);
        else
            (tenantId, a, _) = await CrmTestData.TenantAsync(Sql, "Sens");
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions, a);
        return (user, tenantId, a);
    }

    private static object FullBody(string ssn = Ssn, string dob = Dob, string license = License) => new
    {
        ssn, dateOfBirth = dob, driverLicenseNumber = license, driverLicenseState = "pr", driverLicenseExpiry = "2029-06-30",
    };

    private static HttpRequestMessage Put(Guid customerId, object body, string? etag = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/customers/{customerId}/sensitive") { Content = JsonContent.Create(body) };
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        return request;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<(JsonElement Root, string Text)> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var root = JsonDocument.Parse(text).RootElement.Clone();
        Assert.Equal(type, root.GetProperty("type").GetString());
        return (root, text);
    }

    private static void AssertNoValues(string text)
    {
        foreach (var value in new[] { Ssn, SsnDigits, Dob, License, "2029-06-30" })
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
        AssertNoLast4(text);
    }

    /// <summary>The last four digits as a token of their own (not inside a GUID or a longer number).</summary>
    private static void AssertNoLast4(string text) =>
        Assert.False(Regex.IsMatch(text, $"(?<![0-9A-Za-z]){Last4}(?![0-9A-Za-z])"), "the SSN's last four digits appear in: " + text);

    private async Task<CustomerSensitive> RowAsync(Guid tenantId, Guid customerId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<CustomerSensitive>().AsNoTracking().SingleAsync(s => s.CustomerId == customerId);
    }

    [Fact]
    public async Task Ciphertext_copied_to_another_customer_fails_to_decrypt()
    {
        var (user, tenantId, _) = await UserAsync(WriterReader);
        var a = await CrmTestData.CustomerAsync(Sql, tenantId, "Alice", "Able");
        var b = await CrmTestData.CustomerAsync(Sql, tenantId, "Bert", "Baker");
        await JsonAsync(await user.Client.SendAsync(Put(a, FullBody())), HttpStatusCode.NoContent);
        await JsonAsync(await user.Client.SendAsync(Put(b, FullBody("323-45-6789", "1990-07-01", "B-1"))), HttpStatusCode.NoContent);
        var rowA = await RowAsync(tenantId, a);

        // The encryptor itself: A's SSN ciphertext decrypts only with A's row id.
        var encryptor = _api.Services.GetRequiredService<IFieldEncryptor>();
        var value = new EncryptedValue(rowA.SsnEncrypted!, rowA.EncryptionKeyId);
        Assert.Equal(SsnDigits, await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, a, value, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, b, value, default));

        // Someone with write access to the table copies A's ciphertext (same tenant, same key) onto B's row.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var rowB = await db.Set<CustomerSensitive>().SingleAsync(s => s.CustomerId == b);
            rowB.SsnEncrypted = rowA.SsnEncrypted;
            rowB.DateOfBirthEncrypted = rowA.DateOfBirthEncrypted;
            rowB.DriverLicenseNumberEncrypted = rowA.DriverLicenseNumberEncrypted;
            rowB.EncryptionKeyId = rowA.EncryptionKeyId;
            await db.SaveChangesAsync();
        }

        var rowBId = (await RowAsync(tenantId, b)).Id;
        var (_, text) = await ProblemAsync(await user.Client.GetAsync($"/api/customers/{b}/sensitive"), HttpStatusCode.InternalServerError, ServerError);
        AssertNoValues(text);

        // Fail closed: nothing was handed out, so nothing was recorded as read.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Empty(await db.Set<AuditLog>().Where(l => l.EntityId == rowBId && l.Action.StartsWith("Read:")).ToListAsync());

        // A is untouched.
        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{a}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(SsnDigits, view.GetProperty("ssn").GetString());
    }

    [Fact]
    public async Task Sensitive_read_requires_permission_and_is_audited()
    {
        var (writer, tenantId, rooftop) = await UserAsync(Writer);
        var (reader, _, _) = await UserAsync(WriterReader, tenantId, rooftop);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Carol", "Danvers");

        // customer.write may store the data but not read it back.
        await JsonAsync(await writer.Client.SendAsync(Put(customerId, FullBody())), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.Client.GetAsync($"/api/customers/{customerId}/sensitive")).StatusCode);

        // The 360 shows the last four digits only, to anyone with customer.read.
        var profile = await user360(writer.Client, customerId);
        Assert.Equal(Last4, profile.GetProperty("ssnLast4").GetString());
        Assert.False(profile.TryGetProperty("ssn", out _));
        Assert.False(profile.TryGetProperty("dateOfBirth", out _));
        Assert.False(profile.TryGetProperty("driverLicenseNumber", out _));
        Assert.DoesNotContain(SsnDigits, profile.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Dob, profile.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(License, profile.GetRawText(), StringComparison.Ordinal);

        var response = await reader.Client.GetAsync($"/api/customers/{customerId}/sensitive");
        var view = await JsonAsync(response, HttpStatusCode.OK);
        Assert.Equal(SsnDigits, view.GetProperty("ssn").GetString());
        Assert.Equal(Last4, view.GetProperty("ssnLast4").GetString());
        Assert.Equal(Dob, view.GetProperty("dateOfBirth").GetString());
        Assert.Equal(License, view.GetProperty("driverLicenseNumber").GetString());
        Assert.Equal("PR", view.GetProperty("driverLicenseState").GetString());
        Assert.Equal("2029-06-30", view.GetProperty("driverLicenseExpiry").GetString());
        Assert.NotNull(response.Headers.ETag);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);

        var row = await RowAsync(tenantId, customerId);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var reads = await db.Set<AuditLog>().AsNoTracking().Where(l => l.EntityId == row.Id && l.Action.StartsWith("Read:")).ToListAsync();
            Assert.Equal(["Read:DateOfBirth", "Read:DriverLicenseNumber", "Read:Record", "Read:Ssn"], reads.Select(l => l.Action).Order());
            Assert.All(reads, l =>
            {
                Assert.Equal(nameof(CustomerSensitive), l.EntityType);
                Assert.Equal(reader.UserId, l.UserId);
                Assert.Null(l.BeforeJson);
                Assert.Null(l.AfterJson);
            });
        }

        // A customer that does not exist, or one in another tenant (RLS), is 404 for both verbs.
        Assert.Equal(HttpStatusCode.NotFound, (await reader.Client.GetAsync($"/api/customers/{Guid.NewGuid()}/sensitive")).StatusCode);
        var (otherTenant, _, _) = await CrmTestData.TenantAsync(Sql, "Other");
        var foreign = await CrmTestData.CustomerAsync(Sql, otherTenant, "Eve", "Elsewhere");
        await ProblemAsync(await reader.Client.GetAsync($"/api/customers/{foreign}/sensitive"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await reader.Client.SendAsync(Put(foreign, FullBody())), HttpStatusCode.NotFound, NotFound);

        // An existing customer with nothing stored: 200 with nulls, and nothing to audit.
        var empty = await CrmTestData.CustomerAsync(Sql, tenantId, "Nora", "None");
        var none = await JsonAsync(await reader.Client.GetAsync($"/api/customers/{empty}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("ssn").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await user360(reader.Client, empty)).GetProperty("ssnLast4").ValueKind);

        static async Task<JsonElement> user360(HttpClient client, Guid id) => await JsonAsync(await client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Put_never_echoes_values()
    {
        var (user, tenantId, _) = await UserAsync(WriterReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Put");

        // First write: no row yet, so no If-Match is needed (one sent anyway cannot match anything: 412).
        await ProblemAsync(await user.Client.SendAsync(Put(customerId, FullBody(), "\"AAAAAAAAB9E=\"")), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        var created = await user.Client.SendAsync(Put(customerId, FullBody()));
        Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);
        Assert.Equal("", await created.Content.ReadAsStringAsync());
        var etag = created.Headers.ETag?.Tag;
        Assert.NotNull(etag);

        // Stored: last four in clear, the rest as ciphertext that does not contain the plaintext.
        var row = await RowAsync(tenantId, customerId);
        Assert.Equal(Last4, row.SsnLast4);
        Assert.Equal("PR", row.DriverLicenseState);
        Assert.Equal(new DateOnly(2029, 6, 30), row.DriverLicenseExpiry);
        Assert.NotEqual("", row.EncryptionKeyId);
        foreach (var blob in new[] { row.SsnEncrypted!, row.DateOfBirthEncrypted!, row.DriverLicenseNumberEncrypted! })
        {
            Assert.Equal(-1, blob.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(SsnDigits)));
            Assert.Equal(-1, blob.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Dob)));
        }

        // Once the row exists, updates need its ETag.
        await ProblemAsync(await user.Client.SendAsync(Put(customerId, FullBody())), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await user.Client.SendAsync(Put(customerId, FullBody(), "\"AAAAAAAAB9E=\"")), HttpStatusCode.PreconditionFailed, PreconditionFailed);

        // Explicit nulls clear (merge semantics, ruling R17); absent properties would be kept.
        var replaced = await user.Client.SendAsync(Put(customerId,
            new { ssn = (string?)null, dateOfBirth = (string?)null, driverLicenseExpiry = (string?)null, driverLicenseNumber = License, driverLicenseState = "DC" }, etag));
        Assert.Equal(HttpStatusCode.NoContent, replaced.StatusCode);
        Assert.Equal("", await replaced.Content.ReadAsStringAsync());
        Assert.NotEqual(etag, replaced.Headers.ETag?.Tag);
        // The old ETag is stale now.
        await ProblemAsync(await user.Client.SendAsync(Put(customerId, FullBody(), etag)), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        var after = await RowAsync(tenantId, customerId);
        Assert.Null(after.SsnLast4);
        Assert.Null(after.SsnEncrypted);
        Assert.Null(after.DateOfBirthEncrypted);
        Assert.Null(after.DriverLicenseExpiry);
        Assert.Equal("DC", after.DriverLicenseState);
        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(License, view.GetProperty("driverLicenseNumber").GetString());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("ssn").ValueKind);

        // Invalid input: the fields are named, the values never echoed.
        var (problem, text) = await ProblemAsync(await user.Client.SendAsync(Put(customerId, new
        {
            ssn = "666-47-8352", dateOfBirth = "2099-01-01", driverLicenseNumber = License + "!!", driverLicenseState = "ZZ", driverLicenseExpiry = "2029-13-45",
        }, replaced.Headers.ETag?.Tag)), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal(["dateOfBirth", "driverLicenseExpiry", "driverLicenseNumber", "driverLicenseState", "ssn"],
            problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order());
        AssertNoValues(text);
        Assert.DoesNotContain("666-47", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ZZ", text, StringComparison.Ordinal);

        // Unknown properties are refused, so a typo can never clear a field by omission.
        var (unknown, _) = await ProblemAsync(await user.Client.SendAsync(Put(customerId, new { snn = Ssn }, replaced.Headers.ETag?.Tag)),
            HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(unknown.GetProperty("errors").TryGetProperty("snn", out _));
    }

    [Theory]
    [InlineData("000-47-8352")] // area 000
    [InlineData("666-47-8352")] // area 666
    [InlineData("900-47-8352")] // area 900-999
    [InlineData("999-47-8352")]
    [InlineData("219-00-8352")] // group 00
    [InlineData("219-47-0000")] // serial 0000
    [InlineData("21947835")] // 8 digits
    [InlineData("2194783521")] // 10 digits
    [InlineData("219-478-352")] // wrong grouping
    [InlineData("ABC-DE-FGHI")]
    [InlineData("２１９４７８３５２")] // full-width digits are not ASCII digits
    public async Task Invalid_ssn_rejected(string ssn)
    {
        var (user, tenantId, _) = await UserAsync(Writer);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Ivy", "Invalid");
        var (problem, text) = await ProblemAsync(await user.Client.SendAsync(Put(customerId, new { ssn })), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.Equal(["ssn"], problem.GetProperty("errors").EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain(ssn, text, StringComparison.Ordinal);
        await using var db = TenantScope.Create(Sql, tenantId);
        Assert.False(await db.Set<CustomerSensitive>().AnyAsync(s => s.CustomerId == customerId));
    }

    [Theory]
    [InlineData("219478352")]
    [InlineData("219-47-8352")]
    [InlineData("899-01-0001")]
    public void Valid_ssn_forms_are_normalised(string ssn)
    {
        var result = SensitiveDataService.Validate(new SensitiveDataInput(ssn, null, null, null, null), new DateOnly(2026, 12, 5));
        Assert.Empty(result.Errors);
        Assert.Equal(ssn.Replace("-", "", StringComparison.Ordinal), result.Values!.Ssn);
    }

    [Theory]
    [InlineData("2010-12-05", true)] // exactly 16 today
    [InlineData("2010-12-06", false)] // 16 tomorrow
    [InlineData("1906-12-06", true)] // 119, 120 tomorrow
    [InlineData("1906-12-05", true)] // exactly 120
    [InlineData("1905-12-04", false)] // 121
    [InlineData("2026-12-06", false)] // future
    [InlineData("1975-02-30", false)] // not a date
    [InlineData("14/03/1975", false)] // not ISO
    public void Date_of_birth_gives_age_16_to_120(string dob, bool valid)
    {
        var result = SensitiveDataService.Validate(new SensitiveDataInput(null, dob, null, null, null), new DateOnly(2026, 12, 5));
        Assert.Equal(valid, result.Errors.Count == 0);
    }

    [Theory]
    [InlineData("CA", true)]
    [InlineData("wy", true)]
    [InlineData("DC", true)]
    [InlineData("PR", true)]
    [InlineData("GU", true)]
    [InlineData("VI", true)]
    [InlineData("AS", true)]
    [InlineData("MP", true)]
    [InlineData("AE", false)] // military mail codes are not licensing jurisdictions
    [InlineData("XX", false)]
    [InlineData("C", false)]
    [InlineData("CAL", false)]
    public void State_is_a_usps_code(string state, bool valid)
    {
        var result = SensitiveDataService.Validate(new SensitiveDataInput(null, null, null, state, null), new DateOnly(2026, 12, 5));
        Assert.Equal(valid, result.Errors.Count == 0);
        Assert.Equal(56, SensitiveDataService.UsStateCodes.Count);
    }

    [Fact]
    public async Task Values_never_logged()
    {
        var (user, tenantId, _) = await UserAsync(WriterReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Lou", "Logless");
        var other = await CrmTestData.CustomerAsync(Sql, tenantId, "Mo", "Moved");

        var put = await user.Client.SendAsync(Put(customerId, FullBody()));
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}/sensitive"), HttpStatusCode.OK);
        await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}"), HttpStatusCode.OK);
        // An invalid write (validation path) and a ciphertext that fails to decrypt (error path).
        await ProblemAsync(await user.Client.SendAsync(Put(customerId, new { ssn = "666-47-8352", dateOfBirth = "2099-01-01" }, put.Headers.ETag?.Tag)),
            HttpStatusCode.BadRequest, ValidationFailed);
        var row = await RowAsync(tenantId, customerId);
        await JsonAsync(await user.Client.SendAsync(Put(other, new { driverLicenseState = "CA" })), HttpStatusCode.NoContent);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var moved = await db.Set<CustomerSensitive>().SingleAsync(s => s.CustomerId == other);
            moved.SsnEncrypted = row.SsnEncrypted;
            moved.EncryptionKeyId = row.EncryptionKeyId;
            await db.SaveChangesAsync();
        }

        await ProblemAsync(await user.Client.GetAsync($"/api/customers/{other}/sensitive"), HttpStatusCode.InternalServerError, ServerError);

        var logs = _api.Logs.Entries;
        Assert.NotEmpty(logs);
        // The undecryptable read was logged (without values), so operators can see it.
        Assert.Contains(logs, l => l.Category.Contains("Sensitive", StringComparison.Ordinal) && l.Message.Contains("could not be decrypted", StringComparison.Ordinal));
        var ciphertexts = new[] { row.SsnEncrypted!, row.DateOfBirthEncrypted!, row.DriverLicenseNumberEncrypted! }
            .SelectMany(b => new[] { Convert.ToBase64String(b), Convert.ToHexString(b), Convert.ToBase64String(b.AsSpan(13, 9)) })
            .ToList();
        foreach (var entry in logs)
        {
            var text = entry.AllText;
            foreach (var value in new[] { Ssn, SsnDigits, Dob, License, "666-47-8352", "666478352", "2099-01-01" }.Concat(ciphertexts))
                Assert.False(text.Contains(value, StringComparison.OrdinalIgnoreCase), $"log entry carries a sensitive value: {entry.Category}: {entry.Message}");
            AssertNoLast4(text);
        }
    }

    // ---- Fix round 1: merge semantics (ruling R17) and a request-level read audit (ruling R18) ----

    private static async Task<string> PutOkAsync(HttpClient client, Guid customerId, object body, string? etag = null)
    {
        var response = await client.SendAsync(Put(customerId, body, etag));
        await JsonAsync(response, HttpStatusCode.NoContent);
        return response.Headers.ETag!.Tag;
    }

    private async Task<List<AuditLog>> AuditAsync(Guid tenantId, Guid entityId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<AuditLog>().AsNoTracking().Where(l => l.EntityId == entityId).ToListAsync();
    }

    [Fact]
    public async Task Absent_fields_are_kept()
    {
        var (user, tenantId, _) = await UserAsync(WriterReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Kim", "Kept");
        var etag = await PutOkAsync(user.Client, customerId, FullBody());
        var before = await RowAsync(tenantId, customerId);

        await PutOkAsync(user.Client, customerId, new { driverLicenseExpiry = "2031-02-28" }, etag);

        var after = await RowAsync(tenantId, customerId);
        Assert.Equal(before.SsnEncrypted, after.SsnEncrypted); // same key: untouched ciphertext is left as it is
        Assert.Equal(before.EncryptionKeyId, after.EncryptionKeyId);
        Assert.Equal(Last4, after.SsnLast4);
        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(SsnDigits, view.GetProperty("ssn").GetString());
        Assert.Equal(Dob, view.GetProperty("dateOfBirth").GetString());
        Assert.Equal(License, view.GetProperty("driverLicenseNumber").GetString());
        Assert.Equal("PR", view.GetProperty("driverLicenseState").GetString());
        Assert.Equal("2031-02-28", view.GetProperty("driverLicenseExpiry").GetString());
    }

    [Fact]
    public async Task SsnLast4_never_written_to_audit()
    {
        var (user, tenantId, _) = await UserAsync(WriterReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Audie", "Trail");

        // Set, change, clear.
        var etag = await PutOkAsync(user.Client, customerId, new { ssn = Ssn });
        etag = await PutOkAsync(user.Client, customerId, new { ssn = "323-45-6789" }, etag);
        await PutOkAsync(user.Client, customerId, new { ssn = (string?)null }, etag);
        Assert.Null((await RowAsync(tenantId, customerId)).SsnLast4);

        var rowId = (await RowAsync(tenantId, customerId)).Id;
        var rows = (await AuditAsync(tenantId, rowId)).Where(l => l.EntityType == nameof(CustomerSensitive) && l.Action is "Insert" or "Update").ToList();
        Assert.Equal(3, rows.Count);
        var json = string.Concat(rows.Select(l => l.BeforeJson + l.AfterJson));
        foreach (var digits in new[] { Last4, "6789" })
            Assert.DoesNotContain(digits, json, StringComparison.Ordinal);

        string? Last4Of(string? doc) => doc is null ? null : JsonDocument.Parse(doc).RootElement.TryGetProperty("SsnLast4", out var v) ? v.GetString() : null;
        var ordered = rows.OrderBy(l => l.At).ThenBy(l => l.CreatedAt).ToList();
        Assert.Equal("<set>", Last4Of(ordered[0].AfterJson));
        Assert.Equal("<changed>", Last4Of(ordered[1].AfterJson));
        Assert.Equal("<cleared>", Last4Of(ordered[2].AfterJson));
        Assert.Equal("<changed>", Last4Of(ordered[1].BeforeJson));
        Assert.Equal("<cleared>", Last4Of(ordered[2].BeforeJson));
    }

    [Fact]
    public async Task Explicit_null_clears_field()
    {
        var (user, tenantId, _) = await UserAsync(WriterReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Nell", "Nulled");
        var etag = await PutOkAsync(user.Client, customerId, FullBody());

        etag = await PutOkAsync(user.Client, customerId, new { ssn = (string?)null, driverLicenseState = (string?)null }, etag);
        var row = await RowAsync(tenantId, customerId);
        Assert.Null(row.SsnEncrypted);
        Assert.Null(row.SsnLast4);
        Assert.Null(row.DriverLicenseState);
        Assert.NotNull(row.DateOfBirthEncrypted);
        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("ssn").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("ssnLast4").ValueKind);
        Assert.Equal(Dob, view.GetProperty("dateOfBirth").GetString());

        // Replacing the SSN updates the last four with it.
        await PutOkAsync(user.Client, customerId, new { ssn = "323-45-6789" }, etag);
        Assert.Equal("6789", (await RowAsync(tenantId, customerId)).SsnLast4);
    }

    [Fact]
    public async Task Blind_writer_cannot_erase_unseen_fields()
    {
        var (writer, tenantId, rooftop) = await UserAsync(Writer);
        var (reader, _, _) = await UserAsync(WriterReader, tenantId, rooftop);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Bea", "Blind");
        await PutOkAsync(reader.Client, customerId, FullBody());
        var before = await RowAsync(tenantId, customerId);

        // The writer cannot read the values; it takes the version from the 360 and sends an empty update.
        var profile = await JsonAsync(await writer.Client.GetAsync($"/api/customers/{customerId}"), HttpStatusCode.OK);
        var etag = "\"" + profile.GetProperty("sensitiveRowVersion").GetString() + "\"";
        etag = await PutOkAsync(writer.Client, customerId, new { }, etag);
        await PutOkAsync(writer.Client, customerId, new { driverLicenseExpiry = "2032-01-31" }, etag);

        var after = await RowAsync(tenantId, customerId);
        Assert.Equal(before.SsnEncrypted, after.SsnEncrypted);
        Assert.Equal(before.DateOfBirthEncrypted, after.DateOfBirthEncrypted);
        Assert.Equal(before.DriverLicenseNumberEncrypted, after.DriverLicenseNumberEncrypted);
        Assert.Equal(before.SsnLast4, after.SsnLast4);
        var view = await JsonAsync(await reader.Client.GetAsync($"/api/customers/{customerId}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(SsnDigits, view.GetProperty("ssn").GetString());
        Assert.Equal(Dob, view.GetProperty("dateOfBirth").GetString());
        Assert.Equal(License, view.GetProperty("driverLicenseNumber").GetString());
        Assert.Equal("2032-01-31", view.GetProperty("driverLicenseExpiry").GetString());
    }

    [Fact]
    public async Task Kept_fields_reencrypted_under_new_key()
    {
        var (user, tenantId, _) = await UserAsync(WriterReader);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Rory", "Rotated");
        var etag = await PutOkAsync(user.Client, customerId, FullBody());
        var oldKey = (await RowAsync(tenantId, customerId)).EncryptionKeyId;

        var newKey = await _api.Services.GetRequiredService<DataKeyStore>().RotateAsync(tenantId, default);
        Assert.NotEqual(oldKey, newKey);

        // A plain-column change needs no key: the row stays wholly under the (retired, still decryptable) old key.
        etag = await PutOkAsync(user.Client, customerId, new { driverLicenseState = "TX" }, etag);
        var plainOnly = await RowAsync(tenantId, customerId);
        Assert.Equal(oldKey, plainOnly.EncryptionKeyId);
        Assert.DoesNotContain(await AuditAsync(tenantId, plainOnly.Id), l => l.Action == "Reencrypt");

        // A new licence number is encrypted under the new key, so the kept SSN and DOB are re-encrypted with it.
        await PutOkAsync(user.Client, customerId, new { driverLicenseNumber = "NEW-123" }, etag);
        var row = await RowAsync(tenantId, customerId);
        Assert.Equal(newKey, row.EncryptionKeyId);
        Assert.NotEqual(plainOnly.SsnEncrypted, row.SsnEncrypted);
        var encryptor = _api.Services.GetRequiredService<IFieldEncryptor>();
        Assert.Equal(SsnDigits, await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, customerId, new EncryptedValue(row.SsnEncrypted!, newKey), default));
        Assert.Equal(Dob, await encryptor.DecryptAsync(tenantId, Purposes.CustomerDateOfBirth, customerId, new EncryptedValue(row.DateOfBirthEncrypted!, newKey), default));
        Assert.Equal("NEW-123", await encryptor.DecryptAsync(tenantId, Purposes.CustomerDriverLicenseNumber, customerId, new EncryptedValue(row.DriverLicenseNumberEncrypted!, newKey), default));

        // The internal decrypt is audited as Reencrypt (no values), and is not a Read.
        var audit = await AuditAsync(tenantId, row.Id);
        var reencrypt = Assert.Single(audit, l => l.Action == "Reencrypt");
        Assert.Equal(nameof(CustomerSensitive), reencrypt.EntityType);
        Assert.Equal(user.UserId, reencrypt.UserId);
        Assert.Null(reencrypt.AfterJson);
        Assert.DoesNotContain(audit, l => l.Action.StartsWith("Read:", StringComparison.Ordinal));

        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(SsnDigits, view.GetProperty("ssn").GetString());
        Assert.Equal("NEW-123", view.GetProperty("driverLicenseNumber").GetString());
    }

    [Fact]
    public async Task Every_sensitive_get_is_audited_even_without_encrypted_fields()
    {
        var (reader, tenantId, _) = await UserAsync(WriterReader);
        var plainOnly = await CrmTestData.CustomerAsync(Sql, tenantId, "Tex", "Plain");
        await PutOkAsync(reader.Client, plainOnly, new { driverLicenseState = "TX", driverLicenseExpiry = "2030-01-01" });
        var row = await RowAsync(tenantId, plainOnly);

        var view = await JsonAsync(await reader.Client.GetAsync($"/api/customers/{plainOnly}/sensitive"), HttpStatusCode.OK);
        Assert.Equal("TX", view.GetProperty("driverLicenseState").GetString());
        var record = Assert.Single(await AuditAsync(tenantId, row.Id), l => l.Action.StartsWith("Read:", StringComparison.Ordinal));
        Assert.Equal("Read:Record", record.Action);
        Assert.Equal(nameof(CustomerSensitive), record.EntityType);
        Assert.Equal(reader.UserId, record.UserId);
        Assert.Null(record.AfterJson);

        // No row at all: still one request-level row, on the customer.
        var nothing = await CrmTestData.CustomerAsync(Sql, tenantId, "Nil", "Stored");
        await JsonAsync(await reader.Client.GetAsync($"/api/customers/{nothing}/sensitive"), HttpStatusCode.OK);
        var onCustomer = Assert.Single(await AuditAsync(tenantId, nothing), l => l.Action.StartsWith("Read:", StringComparison.Ordinal));
        Assert.Equal("Read:Record", onCustomer.Action);
        Assert.Equal(nameof(Customer), onCustomer.EntityType);
        Assert.Equal(reader.UserId, onCustomer.UserId);

        // A second GET is a second request: a second row.
        await JsonAsync(await reader.Client.GetAsync($"/api/customers/{plainOnly}/sensitive"), HttpStatusCode.OK);
        Assert.Equal(2, (await AuditAsync(tenantId, row.Id)).Count(l => l.Action == "Read:Record"));
    }
}

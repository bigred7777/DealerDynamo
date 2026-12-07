using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Tests.Messaging.Providers;

/// <summary>
/// Plan 4 Task 5 (spec 7.3): provider connections and their envelope-encrypted, write-only secrets. The secret is accepted by the ops PUT and
/// never returned by any endpoint, written to the audit trail or logged; <c>integration.ProviderConnectionSecret</c> is ProcOnly; ciphertext is
/// bound to its row; a rotated-out secret stays readable for webhook verification for 24 h; <see cref="ConnectionSecretReader"/> caches per
/// (connection, version) and audits <c>Read:Credentials</c> once per cache load.
/// </summary>
[Collection("platform")]
public sealed class ConnectionSecretTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string Conflict = "https://dealer-platform/errors/conflict";

    // Obviously fake credentials (the repo is public): distinctive, so a search of bodies, logs and audit rows cannot match by accident.
    private const string TwilioToken = "fake-twilio-token-0000";
    private const string TwilioToken2 = "fake-twilio-token-rotated-1111";
    private const string ApiKeySid = "fake-api-key-sid-2222";
    private const string ApiKeySecret = "fake-api-key-secret-3333";
    private const string SendGridKey = "fake-sendgrid-key-4444";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private ConnectionSecretReader Reader => _api.Services.GetRequiredService<ConnectionSecretReader>();

    private ProviderConnectionService Connections => _api.Services.GetRequiredService<ProviderConnectionService>();

    private static ProviderCredentials Twilio(string token = TwilioToken) => new(token, ApiKeySid, ApiKeySecret, null);

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync() => await CrmTestData.TenantAsync(Sql, "Conn");

    /// <summary>A Draft connection, created through the service on a dp_app context.</summary>
    private async Task<Guid> ConnectionAsync(Guid tenantId, ProviderKind provider = ProviderKind.Twilio, Guid? rooftopId = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var channel = provider == ProviderKind.SendGrid ? ProviderChannel.Email : ProviderChannel.Sms;
        var config = JsonDocument.Parse("""{"subaccountSid":"fake-subaccount","region":"Us1"}""").RootElement;
        var result = await Connections.CreateAsync(db, tenantId, rooftopId, provider, channel, config, default);
        return Assert.IsType<ConnectionWriteResult.Ok>(result).ConnectionId;
    }

    private async Task<int> PutSecretAsync(Guid tenantId, Guid connectionId, ProviderCredentials credentials)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var result = await Connections.PutSecretAsync(db, tenantId, connectionId, credentials, "test-setup", default);
        return Assert.IsType<ConnectionWriteResult.Ok>(result).SecretVersion;
    }

    /// <summary>The admin login as the tenant (RLS applies to it too).</summary>
    private Task<SqlConnection> AdminAsync(Guid tenantId) => Db.OpenAsync(Sql.AdminConnectionString, tenantId);

    private async Task<List<object?[]>> AdminQueryAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await AdminAsync(tenantId);
        return await Db.QueryAsync(admin, sql, args);
    }

    private async Task AdminExecAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await AdminAsync(tenantId);
        await Db.ExecAsync(admin, sql, args);
    }

    private async Task<int> ReadAuditCountAsync(Guid tenantId, Guid connectionId) =>
        (int)(await AdminQueryAsync(tenantId,
            "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND EntityId = @c AND Action = N'Read:Credentials'",
            ("@t", tenantId), ("@c", connectionId)))[0][0]!;

    private static HttpRequestMessage Request(HttpMethod method, string path, object? body = null, string? ifMatch = null, Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        return request;
    }

    /// <summary>Sends, records the whole response (status, headers and body) in <paramref name="seen"/>, and checks the status.</summary>
    private static async Task<(HttpResponseMessage Response, string Body)> SendAsync(
        HttpClient client, HttpRequestMessage request, HttpStatusCode expected, List<string> seen, string? problemType = null)
    {
        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        seen.Add($"{(int)response.StatusCode} {response.Headers} {response.Content.Headers} {body}");
        Assert.True(expected == response.StatusCode, $"{request.Method} {request.RequestUri}: expected {(int)expected}, got {(int)response.StatusCode}: {body}");
        if (problemType is not null)
            Assert.Equal(problemType, JsonDocument.Parse(body).RootElement.GetProperty("type").GetString());
        return (response, body);
    }

    private static string ETag(HttpResponseMessage response) => response.Headers.ETag?.Tag ?? throw new InvalidOperationException("no ETag");

    private static void AssertNoSecrets(string text)
    {
        foreach (var secret in new[] { TwilioToken, TwilioToken2, ApiKeySid, ApiKeySecret, SendGridKey, "fake-twilio-token", "fake-api-key-secret" })
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Secret_never_returned_by_any_endpoint()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var seen = new List<string>();
        var basePath = $"/ops/tenants/{tenantId}/connections";

        // Create (Draft), set the secret, rotate it, activate, list: every response recorded.
        var (created, createdBody) = await SendAsync(op.Client, Request(HttpMethod.Post, basePath,
            new { rooftopId = rooftopA, provider = "Twilio", channel = "Sms", config = new { subaccountSid = "fake-subaccount", region = "Us1" } }),
            HttpStatusCode.Created, seen);
        var connection = JsonDocument.Parse(createdBody).RootElement;
        var cid = connection.GetProperty("id").GetGuid();
        Assert.Equal("Draft", connection.GetProperty("status").GetString());
        Assert.Equal(0, connection.GetProperty("secretVersion").GetInt32());
        var etag = ETag(created);

        var (put1, _) = await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{cid}/secret",
            new { credentials = new { twilioAuthToken = TwilioToken, twilioApiKeySid = ApiKeySid, twilioApiKeySecret = ApiKeySecret } }, etag),
            HttpStatusCode.NoContent, seen);
        var (put2, _) = await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{cid}/secret",
            new { credentials = new { twilioAuthToken = TwilioToken2 } }, ETag(put1)), HttpStatusCode.NoContent, seen);
        var (activated, _) = await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/{cid}/status",
            new { status = "Active", reason = "Onboarding complete" }, ETag(put2)), HttpStatusCode.NoContent, seen);

        var (_, listBody) = await SendAsync(op.Client, Request(HttpMethod.Get, basePath), HttpStatusCode.OK, seen);
        var listed = Assert.Single(JsonDocument.Parse(listBody).RootElement.EnumerateArray());
        Assert.Equal(cid, listed.GetProperty("id").GetGuid());
        Assert.Equal("Active", listed.GetProperty("status").GetString());
        Assert.Equal(2, listed.GetProperty("secretVersion").GetInt32());
        Assert.Equal("1111", listed.GetProperty("secretHint").GetString());
        Assert.Equal(JsonValueKind.String, listed.GetProperty("secretSetAt").ValueKind);
        Assert.Equal("fake-subaccount", listed.GetProperty("config").GetProperty("subaccountSid").GetString());
        Assert.Equal(IfMatchOf(listed), ETag(activated));

        // Failures echo nothing either: a stale If-Match, a wrong-provider field, an impersonating operator, a tenant user.
        await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{cid}/secret", new { credentials = new { twilioAuthToken = TwilioToken } }, etag),
            HttpStatusCode.PreconditionFailed, seen, PreconditionFailed);
        await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{cid}/secret",
            new { credentials = new { twilioAuthToken = TwilioToken, sendGridApiKey = SendGridKey } }, ETag(activated)), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{cid}/secret", new { credentials = new { twilioAuthToken = TwilioToken } },
            ETag(activated), impersonate: tenantId), HttpStatusCode.Forbidden, seen, Forbidden);
        await SendAsync(op.Client, Request(HttpMethod.Get, basePath, impersonate: tenantId), HttpStatusCode.Forbidden, seen, Forbidden);
        var dealer = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await SendAsync(dealer.Client, Request(HttpMethod.Get, basePath), HttpStatusCode.Forbidden, seen, Forbidden);

        Assert.All(seen, AssertNoSecrets);
        AssertNoSecrets(string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)));

        // The secret was stored: the reader decrypts the current version.
        var current = await Reader.GetAsync(tenantId, cid, 2, default);
        Assert.Equal(TwilioToken2, current.TwilioAuthToken);
        Assert.Null(current.TwilioApiKeySid);
    }

    private static string IfMatchOf(JsonElement view) => "\"" + view.GetProperty("rowVersion").GetString() + "\"";

    [Fact]
    public async Task Secret_change_audits_hint_and_version_only()
    {
        var (tenantId, _, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var seen = new List<string>();
        var basePath = $"/ops/tenants/{tenantId}/connections";
        var (created, createdBody) = await SendAsync(op.Client, Request(HttpMethod.Post, basePath,
            new { provider = "SendGrid", channel = "Email", config = new { subuser = "fake-subuser" } }), HttpStatusCode.Created, seen);
        var cid = JsonDocument.Parse(createdBody).RootElement.GetProperty("id").GetGuid();
        var (put1, _) = await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{cid}/secret",
            new { credentials = new { sendGridApiKey = SendGridKey } }, ETag(created)), HttpStatusCode.NoContent, seen);
        // A short secret (8 characters or fewer) gets no last four: the hint is ****.
        await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{cid}/secret",
            new { credentials = new { sendGridApiKey = "fake-key" } }, ETag(put1)), HttpStatusCode.NoContent, seen);

        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var all = await Db.QueryAsync(admin, "SELECT EntityType, Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N''), ActorTier FROM platform.AuditLog WHERE TenantId = @t",
            ("@t", tenantId));
        var trail = string.Join("\n", all.Select(r => string.Join(" | ", r)));
        AssertNoSecrets(trail);
        Assert.DoesNotContain("fake-key\"", trail, StringComparison.Ordinal);
        Assert.DoesNotContain("Ciphertext", trail, StringComparison.Ordinal);
        Assert.DoesNotContain(all, r => (string)r[0]! == nameof(ProviderConnectionSecret));

        // The entity rows: the version and hint changes (operator tier), nothing else secret-related.
        var updates = all.Where(r => (string)r[0]! == nameof(ProviderConnection) && (string)r[1]! == "Update").ToList();
        Assert.Equal(2, updates.Count);
        var after = updates.Select(r => JsonDocument.Parse((string)r[3]!).RootElement).ToList();
        Assert.Contains(after, a => a.GetProperty("SecretVersion").GetInt32() == 1 && a.GetProperty("SecretHint").GetString() == "4444");
        Assert.Contains(after, a => a.GetProperty("SecretVersion").GetInt32() == 2 && a.GetProperty("SecretHint").GetString() == "****");
        // Only changed columns are listed (the second write is by the same operator, so SecretSetBy may not appear twice).
        string[] allowed = ["SecretHint", "SecretSetAt", "SecretSetBy", "SecretVersion"];
        Assert.All(after, a => Assert.Subset(allowed.ToHashSet(), a.EnumerateObject().Select(p => p.Name).ToHashSet()));
        Assert.All(updates, r => Assert.Equal("Operator", (string?)r[4]));

        // The Ops: rows name the operator and carry only the version and hint.
        var ops = all.Where(r => (string)r[1]! == "Ops:PutConnectionSecret").Select(r => JsonDocument.Parse((string)r[3]!).RootElement).ToList();
        Assert.Equal(2, ops.Count);
        Assert.All(ops, o => Assert.Equal(["Hint", "Operator", "Version"], o.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray()));
        Assert.All(ops, o => Assert.Equal(op.AccountId.ToString(), o.GetProperty("Operator").GetString(), ignoreCase: true));
    }

    [Fact]
    public async Task Dp_app_cannot_select_secret_table()
    {
        var (tenantId, _, _) = await TenantAsync();
        var cid = await ConnectionAsync(tenantId);
        await PutSecretAsync(tenantId, cid, Twilio());

        foreach (var login in new[] { Sql.AppConnectionString, Sql.PlatformConnectionString })
        {
            await using var conn = await Db.OpenAsync(login, tenantId);
            foreach (var statement in new[]
                     {
                         "SELECT COUNT(*) FROM integration.ProviderConnectionSecret",
                         "SELECT TOP (1) Ciphertext FROM integration.ProviderConnectionSecret WHERE TenantId = @t",
                         "UPDATE integration.ProviderConnectionSecret SET RetiredAt = NULL WHERE TenantId = @t",
                         "DELETE FROM integration.ProviderConnectionSecret WHERE TenantId = @t",
                         "INSERT integration.ProviderConnectionSecret (Id, TenantId, ConnectionId, Version, Ciphertext, EncryptionKeyId, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, NEWID(), 9, 0x00, N'k', SYSUTCDATETIME(), SYSUTCDATETIME())",
                     })
            {
                var e = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(conn, statement, ("@t", tenantId)));
                Assert.True(Db.IsPermissionDenied(e), $"{statement}: expected permission denied, got {e.Number}: {e.Message}");
            }
        }

        // dp_app reads through the procedure, inside its own tenant only.
        await using (var app = await Db.OpenAsync(Sql.AppConnectionString, tenantId))
            Assert.Single(await Db.QueryAsync(app, "EXEC integration.usp_GetProviderConnectionSecret @ConnectionId = @c", ("@c", cid)));
        var (other, _, _) = await TenantAsync();
        await using (var app = await Db.OpenAsync(Sql.AppConnectionString, other))
            Assert.Empty(await Db.QueryAsync(app, "EXEC integration.usp_GetProviderConnectionSecret @ConnectionId = @c", ("@c", cid)));

        // The operator login never decrypts: it may write a secret (the ops PUT) but not read one back.
        await using (var platformConn = await Db.OpenAsync(Sql.PlatformConnectionString, tenantId))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() =>
                Db.QueryAsync(platformConn, "EXEC integration.usp_GetProviderConnectionSecret @ConnectionId = @c", ("@c", cid)));
            Assert.True(Db.IsPermissionDenied(e), $"expected permission denied, got {e.Number}: {e.Message}");
        }

        // Another tenant cannot write a secret onto this tenant's connection.
        await using (var db = TenantScope.Create(Sql, other))
        {
            var result = await Connections.PutSecretAsync(db, other, cid, Twilio(), "attacker", default);
            Assert.IsType<ConnectionWriteResult.NotFound>(result);
        }
        await using (var app = await Db.OpenAsync(Sql.AppConnectionString, other))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.QueryAsync(app,
                "EXEC integration.usp_PutProviderConnectionSecret @SecretId = @s, @ConnectionId = @c, @Ciphertext = 0x01, @EncryptionKeyId = N'k'",
                ("@s", Guid.NewGuid()), ("@c", cid)));
            Assert.Equal(50041, e.Number);
        }
    }

    [Fact]
    public async Task Rotation_keeps_previous_for_verification_24h()
    {
        var (tenantId, _, _) = await TenantAsync();
        var cid = await ConnectionAsync(tenantId);
        Assert.Equal(1, await PutSecretAsync(tenantId, cid, Twilio()));
        Assert.Equal([TwilioToken], (await Reader.GetVerificationSetAsync(tenantId, cid, default)).Select(c => c.TwilioAuthToken!).ToArray());

        Assert.Equal(2, await PutSecretAsync(tenantId, cid, Twilio(TwilioToken2)));
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var row = await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == cid);
            Assert.Equal((2, "1111", "test-setup"), (row.SecretVersion, row.SecretHint, row.SecretSetBy));
        }

        // Current first, then the one retired less than 24 h ago.
        Assert.Equal([TwilioToken2, TwilioToken], (await Reader.GetVerificationSetAsync(tenantId, cid, default)).Select(c => c.TwilioAuthToken!).ToArray());

        // Exactly one version is current; the previous one is retired.
        var rows = await AdminQueryAsync(tenantId,
            "SELECT Version, RetiredAt FROM integration.ProviderConnectionSecret WHERE TenantId = @t AND ConnectionId = @c ORDER BY Version", ("@t", tenantId), ("@c", cid));
        Assert.Equal([(1, true), (2, false)], rows.Select(r => ((int)r[0]!, r[1] is DateTime)).ToArray());

        async Task RetireAsync(int hoursAgo) => await AdminExecAsync(tenantId,
            "UPDATE integration.ProviderConnectionSecret SET RetiredAt = DATEADD(HOUR, -@h, SYSUTCDATETIME()) WHERE TenantId = @t AND ConnectionId = @c AND Version = 1",
            ("@h", hoursAgo), ("@t", tenantId), ("@c", cid));

        await RetireAsync(23);
        Assert.Equal(2, (await Reader.GetVerificationSetAsync(tenantId, cid, default)).Count);
        await RetireAsync(25);
        Assert.Equal([TwilioToken2], (await Reader.GetVerificationSetAsync(tenantId, cid, default)).Select(c => c.TwilioAuthToken!).ToArray());
        // The procedure no longer returns it: a reader with a cold cache cannot load it (a warm cache may serve it for at most 5 minutes).
        using var cold = new MemoryCache(new MemoryCacheOptions());
        var coldReader = new ConnectionSecretReader(_api.Services.GetRequiredService<Func<Guid, PlatformDbContext>>(),
            _api.Services.GetRequiredService<IFieldEncryptor>(), cold, NullLogger<ConnectionSecretReader>.Instance);
        await Assert.ThrowsAsync<ConnectionSecretNotFoundException>(() => coldReader.GetAsync(tenantId, cid, 1, default));
        Assert.Equal(TwilioToken2, (await coldReader.GetAsync(tenantId, cid, 2, default)).TwilioAuthToken);
    }

    [Fact]
    public async Task Ciphertext_bound_to_row()
    {
        var (tenantId, _, _) = await TenantAsync();
        var a = await ConnectionAsync(tenantId);
        var b = await ConnectionAsync(tenantId, ProviderKind.SendGrid);
        await PutSecretAsync(tenantId, a, Twilio());
        await PutSecretAsync(tenantId, b, new ProviderCredentials(null, null, null, SendGridKey));

        var rows = (await AdminQueryAsync(tenantId,
                "SELECT ConnectionId, Id, Ciphertext, EncryptionKeyId FROM integration.ProviderConnectionSecret WHERE TenantId = @t", ("@t", tenantId)))
            .ToDictionary(r => (Guid)r[0]!, r => (Id: (Guid)r[1]!, Ciphertext: (byte[])r[2]!, KeyId: (string)r[3]!));
        Assert.Equal(rows[a].KeyId, rows[b].KeyId);

        // The encryptor itself: A's ciphertext decrypts only under A's secret row id.
        var encryptor = _api.Services.GetRequiredService<IFieldEncryptor>();
        var value = new EncryptedValue(rows[a].Ciphertext, rows[a].KeyId);
        Assert.Contains(TwilioToken, await encryptor.DecryptAsync(tenantId, Purposes.ProviderConnectionCredentials, rows[a].Id, value, default), StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => encryptor.DecryptAsync(tenantId, Purposes.ProviderConnectionCredentials, rows[b].Id, value, default));

        // Copied onto B's row (not yet cached), it fails to decrypt, and nothing is audited as read.
        await AdminExecAsync(tenantId, "UPDATE integration.ProviderConnectionSecret SET Ciphertext = @c WHERE TenantId = @t AND Id = @id",
            ("@c", rows[a].Ciphertext), ("@t", tenantId), ("@id", rows[b].Id));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => Reader.GetAsync(tenantId, b, 1, default));
        // Plan 4 Task 9: webhook verification skips a version that does not decrypt (logged) instead of failing outright.
        Assert.Empty(await Reader.GetVerificationSetAsync(tenantId, b, default));
        Assert.Equal(0, await ReadAuditCountAsync(tenantId, b));
        Assert.Equal(TwilioToken, (await Reader.GetAsync(tenantId, a, 1, default)).TwilioAuthToken);
    }

    [Fact]
    public async Task Cache_reloads_on_version_change()
    {
        var (tenantId, _, _) = await TenantAsync();
        var cid = await ConnectionAsync(tenantId);
        await PutSecretAsync(tenantId, cid, Twilio());

        Assert.Equal(TwilioToken, (await Reader.GetAsync(tenantId, cid, 1, default)).TwilioAuthToken);
        Assert.Equal(1, await ReadAuditCountAsync(tenantId, cid));

        // Cached: no second decrypt, no second audit row; the verification set reuses the cached version.
        Assert.Equal(TwilioToken, (await Reader.GetAsync(tenantId, cid, 1, default)).TwilioAuthToken);
        Assert.Single(await Reader.GetVerificationSetAsync(tenantId, cid, default));
        Assert.Equal(1, await ReadAuditCountAsync(tenantId, cid));

        // A rotation bumps the version: the new key misses the cache and loads (and audits) once.
        await PutSecretAsync(tenantId, cid, Twilio(TwilioToken2));
        Assert.Equal(TwilioToken2, (await Reader.GetAsync(tenantId, cid, 2, default)).TwilioAuthToken);
        Assert.Equal(TwilioToken2, (await Reader.GetAsync(tenantId, cid, 2, default)).TwilioAuthToken);
        Assert.Equal(2, await ReadAuditCountAsync(tenantId, cid));
        Assert.Equal(TwilioToken, (await Reader.GetAsync(tenantId, cid, 1, default)).TwilioAuthToken);
        Assert.Equal(2, await ReadAuditCountAsync(tenantId, cid));

        // Each caller gets its own instance: nothing it does reaches the cached copy.
        Assert.NotSame(await Reader.GetAsync(tenantId, cid, 2, default), await Reader.GetAsync(tenantId, cid, 2, default));

        // A version that was never written is not found, and a tenant cannot read another tenant's connection.
        await Assert.ThrowsAsync<ConnectionSecretNotFoundException>(() => Reader.GetAsync(tenantId, cid, 3, default));
        var (other, _, _) = await TenantAsync();
        await Assert.ThrowsAsync<ConnectionSecretNotFoundException>(() => Reader.GetAsync(other, cid, 2, default));
        Assert.Empty(await Reader.GetVerificationSetAsync(other, cid, default));
        Assert.True(ConnectionSecretReader.CacheLifetime <= TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Credentials_ToString_has_no_secret()
    {
        var full = new ProviderCredentials(TwilioToken, ApiKeySid, ApiKeySecret, SendGridKey);
        var text = full.ToString();
        AssertNoSecrets(text);
        Assert.Contains(nameof(ProviderCredentials.TwilioAuthToken), text, StringComparison.Ordinal);
        AssertNoSecrets(new ProviderCredentials(TwilioToken, null, null, null).ToString());
        AssertNoSecrets($"{full}");
        // Records compose their members' ToString: a containing record prints no secret either.
        AssertNoSecrets(new { Credentials = full }.ToString()!);
    }

    [Fact]
    public async Task Ops_connection_requests_are_validated()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var (other, otherRooftop, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var seen = new List<string>();
        var basePath = $"/ops/tenants/{tenantId}/connections";

        // Create: provider/channel pairing, the Logging provider, config shape and secret-looking keys, rooftop scope.
        foreach (var body in new object[]
                 {
                     new { provider = "Twilio", channel = "Email", config = new { } },
                     new { provider = "SendGrid", channel = "Sms", config = new { } },
                     new { provider = "Logging", channel = "Sms", config = new { } },
                     new { provider = "Twilio", channel = "Sms", config = (object)new[] { 1, 2 } },
                     new { provider = "Twilio", channel = "Sms", config = (object)new { authToken = "x" } },
                     new { provider = "Twilio", channel = "Sms", config = (object)new { nested = new { apiKey = "x" } } },
                     new { provider = "Twilio", channel = "Sms", config = (object)new { note = new string('x', 4100) } },
                 })
            await SendAsync(op.Client, Request(HttpMethod.Post, basePath, body), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, basePath, new { rooftopId = otherRooftop, provider = "Twilio", channel = "Sms", config = new { } }),
            HttpStatusCode.NotFound, seen, NotFound);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"/ops/tenants/{Guid.NewGuid()}/connections", new { provider = "Twilio", channel = "Sms" }),
            HttpStatusCode.NotFound, seen, NotFound);

        var (created, createdBody) = await SendAsync(op.Client, Request(HttpMethod.Post, basePath,
            new { rooftopId = rooftopA, provider = "Twilio", channel = "Sms" }), HttpStatusCode.Created, seen);
        var cid = JsonDocument.Parse(createdBody).RootElement.GetProperty("id").GetGuid();
        var etag = ETag(created);
        var secretPath = $"{basePath}/{cid}/secret";

        // Secret: If-Match required; credentials by provider; unknown connection or another tenant's connection: 404.
        await SendAsync(op.Client, Request(HttpMethod.Put, secretPath, new { credentials = new { twilioAuthToken = TwilioToken } }),
            HttpStatusCode.PreconditionRequired, seen, PreconditionRequired);
        foreach (var credentials in new object?[]
                 {
                     null,
                     new { },
                     new { twilioAuthToken = "   " },
                     new { twilioAuthToken = TwilioToken, sendGridApiKey = SendGridKey },
                     new { twilioAuthToken = TwilioToken, twilioApiKeySid = ApiKeySid },
                     new { sendGridApiKey = SendGridKey },
                 })
            await SendAsync(op.Client, Request(HttpMethod.Put, secretPath, new { credentials }, etag), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{Guid.NewGuid()}/secret", new { credentials = new { twilioAuthToken = TwilioToken } }, etag),
            HttpStatusCode.NotFound, seen, NotFound);
        await SendAsync(op.Client, Request(HttpMethod.Put, $"/ops/tenants/{other}/connections/{cid}/secret", new { credentials = new { twilioAuthToken = TwilioToken } }, etag),
            HttpStatusCode.NotFound, seen, NotFound);

        // Status: reason required; Active needs a secret; If-Match required; only Active / Disabled may be set by an operator.
        var statusPath = $"{basePath}/{cid}/status";
        await SendAsync(op.Client, Request(HttpMethod.Post, statusPath, new { status = "Active" }, etag), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, statusPath, new { status = "AuthFailed", reason = "x" }, etag), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, statusPath, new { status = "Active", reason = "Go live" }, etag), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, statusPath, new { status = "Disabled", reason = "x" }), HttpStatusCode.PreconditionRequired, seen, PreconditionRequired);

        var (put, _) = await SendAsync(op.Client, Request(HttpMethod.Put, secretPath, new { credentials = new { twilioAuthToken = TwilioToken } }, etag),
            HttpStatusCode.NoContent, seen);
        var (active, _) = await SendAsync(op.Client, Request(HttpMethod.Post, statusPath, new { status = "Active", reason = "Go live" }, ETag(put)), HttpStatusCode.NoContent, seen);

        // A second active SMS connection for the same rooftop conflicts; the tenant-level default may be active beside it.
        async Task<(Guid Id, string ETag)> ReadyAsync(Guid? rooftop)
        {
            var (c, b) = await SendAsync(op.Client, Request(HttpMethod.Post, basePath, new { rooftopId = rooftop, provider = "Twilio", channel = "Sms" }), HttpStatusCode.Created, seen);
            var id = JsonDocument.Parse(b).RootElement.GetProperty("id").GetGuid();
            var (p, _) = await SendAsync(op.Client, Request(HttpMethod.Put, $"{basePath}/{id}/secret", new { credentials = new { twilioAuthToken = TwilioToken } }, ETag(c)),
                HttpStatusCode.NoContent, seen);
            return (id, ETag(p));
        }
        var second = await ReadyAsync(rooftopA);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/{second.Id}/status", new { status = "Active", reason = "Go live" }, second.ETag),
            HttpStatusCode.Conflict, seen, Conflict);
        var tenantDefault = await ReadyAsync(null);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/{tenantDefault.Id}/status", new { status = "Active", reason = "Go live" }, tenantDefault.ETag),
            HttpStatusCode.NoContent, seen);

        // Disabled with a stale version: 412; with the current one: 204, audited with the reason.
        await SendAsync(op.Client, Request(HttpMethod.Post, statusPath, new { status = "Disabled", reason = "Paused" }, etag), HttpStatusCode.PreconditionFailed, seen, PreconditionFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, statusPath, new { status = "Disabled", reason = "Paused by dealer request" }, ETag(active)), HttpStatusCode.NoContent, seen);
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
        {
            var rows = await Db.QueryAsync(admin,
                "SELECT Action, ActorTier, Reason FROM platform.AuditLog WHERE TenantId = @t AND EntityId = @c AND Reason = N'Paused by dealer request' ORDER BY Action",
                ("@t", tenantId), ("@c", cid));
            Assert.Equal([("Ops:SetConnectionStatus", "Operator"), ("Update", "Operator")], rows.Select(r => ((string)r[0]!, (string?)r[1])).ToArray());
        }

        Assert.All(seen, AssertNoSecrets);
    }
}

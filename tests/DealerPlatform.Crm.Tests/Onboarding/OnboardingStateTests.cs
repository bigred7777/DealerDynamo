using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Onboarding;

/// <summary>
/// Plan 4 Task 10 (spec 7.7): the messaging onboarding state machine. Step rows are lazy (missing = NotStarted); Done needs every earlier
/// step of the same track and unit Done (409 <c>onboarding-out-of-order</c>); <see cref="IChannelLiveStatus"/> computes SMS and email
/// liveness from the rows; the business profile's EIN and contact are encrypted (purpose <c>integration.MessagingOnboarding.BusinessProfile</c>)
/// and never returned, audited or logged.
/// </summary>
[Collection("platform")]
public sealed class OnboardingStateTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string NotFound = "https://dealer-platform/errors/not-found";
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string OutOfOrder = "https://dealer-platform/errors/onboarding-out-of-order";

    // Distinctive fake PII (the repo is public): a search of bodies, logs, audit rows and raw columns cannot match by accident.
    private const string Ein = "98-7654321";
    private const string EinDigits = "987654321";
    private const string FirstName = "Quillonora";
    private const string LastName = "Marrowfieldt";
    private const string Email = "Onboarding.Contact.7731@Example.test";
    private const string Phone = "(555) 010-4477";
    private const string PhoneE164 = "+15550104477";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private OnboardingService Service => _api.Services.GetRequiredService<OnboardingService>();

    private IChannelLiveStatus Live => _api.Services.GetRequiredService<IChannelLiveStatus>();

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync() => await CrmTestData.TenantAsync(Sql, "Onb");

    private async Task<OnboardingWriteResult> SetAsync(
        Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step, OnboardingStepStatus status, string? providerRef = null, string? lastError = null)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await Service.SetAsync(db, tenantId, track, rooftopId, step, status, providerRef, lastError, "test", default);
    }

    /// <summary>Sets every step of the unit Done in order, except the last <paramref name="skipLast"/>.</summary>
    private async Task CompleteAsync(Guid tenantId, OnboardingTrack track, Guid? rooftopId, int skipLast = 0)
    {
        var steps = OnboardingSteps.For(track);
        foreach (var step in steps.Take(steps.Count - skipLast))
            Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, track, rooftopId, step, OnboardingStepStatus.Done));
    }

    private async Task<bool> IsLiveAsync(Guid tenantId, Guid rooftopId, ContactChannel channel)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await Live.IsLiveAsync(db, tenantId, rooftopId, channel, default);
    }

    /// <summary>The admin login as the tenant (RLS applies to it too).</summary>
    private async Task<List<object?[]>> AdminQueryAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.QueryAsync(admin, sql, args);
    }

    private async Task<object?> AdminScalarAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.ScalarAsync(admin, sql, args);
    }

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

    private static object ProfileBody(Guid? rooftopId = null, string legalName = "Fake Motors Group LLC", string ein = Ein, string? email = Email) => new
    {
        rooftopId,
        legalName,
        ein,
        address = new { street = "1 Test Way", city = "Testville", state = "oh", postalCode = "43001" },
        contact = new { firstName = FirstName, lastName = LastName, email, phone = Phone },
        website = "https://example.test",
    };

    private static void AssertNoPii(string text)
    {
        foreach (var value in new[] { Ein, EinDigits, FirstName, LastName, Email, Email.ToLowerInvariant(), "5550104477", "010-4477" })
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement Unit(JsonElement overview, string track, Guid? rooftopId) =>
        overview.GetProperty("tracks").EnumerateArray().Single(t => t.GetProperty("track").GetString() == track)
            .GetProperty("units").EnumerateArray().Single(u => u.GetProperty("rooftopId").ValueKind == JsonValueKind.Null
                ? rooftopId is null
                : u.GetProperty("rooftopId").GetGuid() == rooftopId);

    private static JsonElement Step(JsonElement unit, string step) =>
        unit.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("step").GetString() == step);

    [Fact]
    public async Task Steps_must_complete_in_order()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();

        // Done on a later step while an earlier one is not Done: refused, naming the blocking step; nothing written.
        var refused = Assert.IsType<OnboardingWriteResult.OutOfOrder>(
            await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Brand, OnboardingStepStatus.Done));
        Assert.Equal(OnboardingSteps.BusinessProfile, refused.BlockingStep);

        // Any other status may be set on any step.
        foreach (var status in new[] { OnboardingStepStatus.InProgress, OnboardingStepStatus.WaitingOnProvider, OnboardingStepStatus.ActionRequired, OnboardingStepStatus.Failed })
            Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Campaign, status));

        // The earlier step Done, the next may be Done; the one after still needs its predecessor (campaign is Failed).
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.BusinessProfile, OnboardingStepStatus.Done));
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Brand, OnboardingStepStatus.Done));
        Assert.Equal(OnboardingSteps.Campaign, Assert.IsType<OnboardingWriteResult.OutOfOrder>(
            await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.MessagingService, OnboardingStepStatus.Done)).BlockingStep);

        // Order is per track and unit: rooftop A's number track does not see the brand track; its own first step gates the rest.
        Assert.Equal(OnboardingSteps.Number, Assert.IsType<OnboardingWriteResult.OutOfOrder>(
            await SetAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.Live, OnboardingStepStatus.Done)).BlockingStep);
        await CompleteAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA);

        // Unknown step, another track's step, wrong rooftop shape: invalid.
        Assert.IsType<OnboardingWriteResult.Invalid>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, "nope", OnboardingStepStatus.InProgress));
        Assert.IsType<OnboardingWriteResult.Invalid>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.Number, OnboardingStepStatus.InProgress));
        Assert.IsType<OnboardingWriteResult.Invalid>(await SetAsync(tenantId, OnboardingTrack.SmsRooftop, null, OnboardingSteps.Number, OnboardingStepStatus.InProgress));
        Assert.IsType<OnboardingWriteResult.Invalid>(await SetAsync(tenantId, OnboardingTrack.EmailGroup, rooftopA, OnboardingSteps.Subuser, OnboardingStepStatus.InProgress));
        Assert.IsType<OnboardingWriteResult.Invalid>(await SetAsync(tenantId, OnboardingTrack.EmailRooftopDomain, null, OnboardingSteps.DomainRequested, OnboardingStepStatus.InProgress));
        Assert.IsType<OnboardingWriteResult.RooftopNotFound>(await SetAsync(tenantId, OnboardingTrack.SmsRooftop, Guid.NewGuid(), OnboardingSteps.Number, OnboardingStepStatus.InProgress));

        // LastError is truncated to 500; ProviderRef over 200 is refused.
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser,
            OnboardingStepStatus.ActionRequired, "fake-ref-1", new string('x', 900)));
        Assert.IsType<OnboardingWriteResult.Invalid>(await SetAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser,
            OnboardingStepStatus.ActionRequired, new string('r', 201)));
        var stored = (await AdminQueryAsync(tenantId,
            "SELECT LEN(LastError), ProviderRef, UpdatedByName FROM integration.MessagingOnboarding WHERE TenantId = @t AND Track = N'EmailGroup' AND Step = N'subuser'",
            ("@t", tenantId))).Single();
        Assert.Equal(500, stored[0]);
        Assert.Equal("fake-ref-1", stored[1]);
        Assert.Equal("test", stored[2]);

        // Over the ops endpoint: 409 with the onboarding-out-of-order problem type.
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var seen = new List<string>();
        await SendAsync(op.Client, Request(HttpMethod.Post, $"/ops/tenants/{tenantId}/onboarding/EmailGroup/live",
            new { status = "Done", reason = "Verified by hand" }), HttpStatusCode.Conflict, seen, OutOfOrder);
    }

    [Fact]
    public async Task Sms_live_requires_rooftop_live_and_brand_carrier_optout()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));

        await CompleteAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA);
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));

        await CompleteAsync(tenantId, OnboardingTrack.SmsBrand, null, skipLast: 1);
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));

        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.CarrierOptOut, OnboardingStepStatus.Done));
        Assert.True(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));
        Assert.False(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Sms));
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Email));
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Call));

        // Computed, not cached: a regressed step takes the channel down at once.
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.Live, OnboardingStepStatus.Failed));
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA, OnboardingSteps.Live, OnboardingStepStatus.Done));
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.CarrierOptOut, OnboardingStepStatus.ActionRequired));
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));

        // Another tenant's rows never count.
        var (other, otherA, _) = await TenantAsync();
        Assert.False(await IsLiveAsync(other, otherA, ContactChannel.Sms));
    }

    [Fact]
    public async Task Separate_ein_rooftop_uses_own_brand_unit()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        await CompleteAsync(tenantId, OnboardingTrack.SmsBrand, null);
        await CompleteAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopA);
        await CompleteAsync(tenantId, OnboardingTrack.SmsRooftop, rooftopB);
        Assert.True(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));
        Assert.True(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Sms));

        // B gets its own brand unit (its own EIN): from its first SmsBrand row on, the group's brand no longer counts for B.
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.BusinessProfile, OnboardingStepStatus.InProgress));
        Assert.False(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Sms));
        Assert.True(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));

        // B's brand unit has its own order: the group's Done steps do not satisfy it.
        Assert.Equal(OnboardingSteps.BusinessProfile, Assert.IsType<OnboardingWriteResult.OutOfOrder>(
            await SetAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.Brand, OnboardingStepStatus.Done)).BlockingStep);

        await CompleteAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, skipLast: 1);
        Assert.False(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Sms));
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, rooftopB, OnboardingSteps.CarrierOptOut, OnboardingStepStatus.Done));
        Assert.True(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Sms));

        // The group's carrier opt-out regressing takes A down, not B.
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.SmsBrand, null, OnboardingSteps.CarrierOptOut, OnboardingStepStatus.Failed));
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Sms));
        Assert.True(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Sms));
    }

    [Fact]
    public async Task Email_live_via_group_or_own_domain()
    {
        var (tenantId, rooftopA, rooftopB) = await TenantAsync();
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Email));

        await CompleteAsync(tenantId, OnboardingTrack.EmailRooftopDomain, rooftopB);
        Assert.True(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Email));
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Email));
        Assert.False(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Sms));

        await CompleteAsync(tenantId, OnboardingTrack.EmailGroup, null, skipLast: 1);
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Email));
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Live, OnboardingStepStatus.Done));
        Assert.True(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Email));
        Assert.True(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Email));

        // Either route suffices: B's own domain keeps B live when the group's subdomain is withdrawn.
        Assert.IsType<OnboardingWriteResult.Ok>(await SetAsync(tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Live, OnboardingStepStatus.Failed));
        Assert.False(await IsLiveAsync(tenantId, rooftopA, ContactChannel.Email));
        Assert.True(await IsLiveAsync(tenantId, rooftopB, ContactChannel.Email));
    }

    [Fact]
    public async Task Business_profile_pii_encrypted_and_not_logged()
    {
        var (tenantId, _, rooftopB) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var seen = new List<string>();
        var path = $"/ops/tenants/{tenantId}/onboarding/business-profile";

        // Validation failures never echo the value.
        await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(ein: "98-765432")), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(email: "not-an-email")), HttpStatusCode.BadRequest, seen, ValidationFailed);

        // Create (no If-Match), then update (If-Match required: 428 without, 412 stale).
        var (created, _) = await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody()), HttpStatusCode.OK, seen);
        var etag = ETag(created);
        await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(legalName: "Fake Motors Group II LLC")), HttpStatusCode.PreconditionRequired, seen, PreconditionRequired);
        var (updated, _) = await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(legalName: "Fake Motors Group II LLC"), etag), HttpStatusCode.OK, seen);
        await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(), etag), HttpStatusCode.PreconditionFailed, seen, PreconditionFailed);

        // A separate-EIN rooftop gets its own brand unit profile; an unknown rooftop is 404.
        await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(rooftopB)), HttpStatusCode.OK, seen);
        await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(Guid.NewGuid())), HttpStatusCode.NotFound, seen, NotFound);
        await SendAsync(op.Client, Request(HttpMethod.Put, path, ProfileBody(), ETag(updated), impersonate: tenantId), HttpStatusCode.Forbidden, seen, Forbidden);

        // GET says hasProfile, with the profile's ETag, never the PII.
        var (_, overviewBody) = await SendAsync(op.Client, Request(HttpMethod.Get, $"/ops/tenants/{tenantId}/onboarding"), HttpStatusCode.OK, seen);
        var overview = JsonDocument.Parse(overviewBody).RootElement;
        var groupProfile = Step(Unit(overview, "SmsBrand", null), "business-profile");
        Assert.True(groupProfile.GetProperty("hasProfile").GetBoolean());
        Assert.Equal(ETag(updated), "\"" + groupProfile.GetProperty("profileRowVersion").GetString() + "\"");
        Assert.True(Step(Unit(overview, "SmsBrand", rooftopB), "business-profile").GetProperty("hasProfile").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Step(Unit(overview, "SmsBrand", null), "brand").GetProperty("hasProfile").ValueKind);

        Assert.All(seen, AssertNoPii);
        AssertNoPii(string.Join("\n", _api.Logs.Entries.Select(e => e.AllText)));

        // The audit trail: entity rows and Ops: rows, none with PII or ciphertext.
        var trail = string.Join("\n", (await AdminQueryAsync(tenantId,
                "SELECT EntityType, Action, ISNULL(BeforeJson, N''), ISNULL(AfterJson, N'') FROM platform.AuditLog WHERE TenantId = @t", ("@t", tenantId)))
            .Select(r => string.Join(" | ", r)));
        AssertNoPii(trail);
        Assert.DoesNotContain("PiiEncrypted", trail, StringComparison.Ordinal);
        Assert.Contains("Ops:PutBusinessProfile", trail, StringComparison.Ordinal);
        Assert.Contains("Fake Motors Group II LLC", trail, StringComparison.Ordinal);

        // Raw columns: the PII is only ciphertext; the plain columns hold only the non-PII business fields.
        var row = (await AdminQueryAsync(tenantId,
            """
            SELECT p.PiiEncrypted, p.OnboardingId, p.LegalName, p.State, o.RooftopId, p.Id, p.EncryptionKeyId
            FROM integration.MessagingBusinessProfile p JOIN integration.MessagingOnboarding o ON o.TenantId = p.TenantId AND o.Id = p.OnboardingId
            WHERE p.TenantId = @t AND o.RooftopId IS NULL
            """, ("@t", tenantId))).Single();
        var blob = (byte[])row[0]!;
        foreach (var value in new[] { EinDigits, FirstName, LastName, Email.ToLowerInvariant(), PhoneE164 })
        {
            Assert.Equal(-1, blob.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)));
            Assert.Equal(-1, blob.AsSpan().IndexOf(Encoding.Unicode.GetBytes(value)));
        }
        Assert.Equal("Fake Motors Group II LLC", row[2]);
        Assert.Equal("OH", row[3]);
        var columns = (await AdminQueryAsync(tenantId,
                "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'integration.MessagingBusinessProfile')"))
            .Select(r => (string)r[0]!).ToList();
        Assert.DoesNotContain(columns, c => c.Contains("Ein", StringComparison.Ordinal) || c.StartsWith("Contact", StringComparison.Ordinal));

        // The ciphertext is bound to the brand unit's onboarding row (purpose and AAD row id).
        var encryptor = _api.Services.GetRequiredService<IFieldEncryptor>();
        var value2 = new EncryptedValue(blob, (string)row[6]!);
        var json = await encryptor.DecryptAsync(tenantId, Purposes.MessagingOnboardingBusinessProfile, (Guid)row[1]!, value2, default);
        Assert.Contains(EinDigits, json, StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            encryptor.DecryptAsync(tenantId, Purposes.MessagingOnboardingBusinessProfile, (Guid)row[5]!, value2, default));

        // The service read decrypts the normalised values and audits Read:BusinessProfile first.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var profile = await Service.ReadProfileAsync(db, tenantId, null, default);
            Assert.NotNull(profile);
            Assert.Equal(EinDigits, profile.Ein);
            Assert.Equal(PhoneE164, profile.ContactPhone);
            Assert.Equal(Email.ToLowerInvariant(), profile.ContactEmail);
            Assert.Equal(FirstName, profile.ContactFirstName);
            Assert.Equal("https://example.test", profile.Website);
            Assert.Null(await Service.ReadProfileAsync(db, tenantId, Guid.NewGuid(), default));
        }
        Assert.Equal(1, await AdminScalarAsync(tenantId,
            "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'MessagingBusinessProfile' AND Action = N'Read:BusinessProfile'",
            ("@t", tenantId)));
    }

    [Fact]
    public async Task Ops_manual_step_audits_note_and_needs_if_match_once_started()
    {
        var (tenantId, rooftopA, _) = await TenantAsync();
        var (otherTenant, otherRooftop, _) = await TenantAsync();
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var seen = new List<string>();
        var basePath = $"/ops/tenants/{tenantId}/onboarding";

        // GET before anything: every track, lazily NotStarted; one SmsRooftop unit per rooftop.
        var (_, emptyBody) = await SendAsync(op.Client, Request(HttpMethod.Get, basePath), HttpStatusCode.OK, seen);
        var empty = JsonDocument.Parse(emptyBody).RootElement;
        Assert.Equal<string>(["SmsBrand", "SmsRooftop", "EmailGroup", "EmailRooftopDomain"],
            empty.GetProperty("tracks").EnumerateArray().Select(t => t.GetProperty("track").GetString()!).ToArray());
        var groupBrand = Unit(empty, "SmsBrand", null);
        Assert.Equal(OnboardingSteps.For(OnboardingTrack.SmsBrand), groupBrand.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("step").GetString()!).ToArray());
        Assert.All(groupBrand.GetProperty("steps").EnumerateArray(), s => Assert.Equal("NotStarted", s.GetProperty("status").GetString()));
        Assert.False(Step(groupBrand, "business-profile").GetProperty("hasProfile").GetBoolean());
        Assert.Equal("NotStarted", Step(Unit(empty, "SmsRooftop", rooftopA), "number").GetProperty("status").GetString());

        // Reason required; bad status, track or step: 400. Unknown tenant: 404. Another tenant's rooftop: 404. Impersonating: 403.
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsBrand/carrier-optout", new { status = "InProgress" }), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsBrand/carrier-optout", new { status = "NotStarted", reason = "r" }), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/Fax/carrier-optout", new { status = "InProgress", reason = "r" }), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsBrand/nope", new { status = "InProgress", reason = "r" }), HttpStatusCode.BadRequest, seen, ValidationFailed);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"/ops/tenants/{Guid.NewGuid()}/onboarding/SmsBrand/carrier-optout", new { status = "InProgress", reason = "r" }),
            HttpStatusCode.NotFound, seen, NotFound);
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsRooftop/number", new { rooftopId = otherRooftop, status = "InProgress", reason = "r" }),
            HttpStatusCode.NotFound, seen, NotFound);
        await SendAsync(op.Client, Request(HttpMethod.Get, basePath, impersonate: tenantId), HttpStatusCode.Forbidden, seen, Forbidden);

        // First write of a step: no If-Match needed (the row does not exist yet). Track names accept kebab case.
        var (first, firstBody) = await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/sms-rooftop/number",
            new { rooftopId = rooftopA, status = "WaitingOnProvider", providerRef = "fake-number-ref", note = "Ported number, ticket 42", reason = "Porting started" }),
            HttpStatusCode.OK, seen);
        var view = JsonDocument.Parse(firstBody).RootElement;
        Assert.Equal("WaitingOnProvider", view.GetProperty("status").GetString());
        Assert.Equal("fake-number-ref", view.GetProperty("providerRef").GetString());

        // From then on If-Match is required (428 without, 412 stale).
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsRooftop/number", new { rooftopId = rooftopA, status = "Done", reason = "Ported" }),
            HttpStatusCode.PreconditionRequired, seen, PreconditionRequired);
        var (done, doneBody) = await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsRooftop/number",
            new { rooftopId = rooftopA, status = "Done", reason = "Ported" }, ETag(first)), HttpStatusCode.OK, seen);
        Assert.Equal("fake-number-ref", JsonDocument.Parse(doneBody).RootElement.GetProperty("providerRef").GetString());
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsRooftop/number",
            new { rooftopId = rooftopA, status = "Failed", reason = "Oops" }, ETag(first)), HttpStatusCode.PreconditionFailed, seen, PreconditionFailed);
        // An If-Match for a step that has no row yet is stale.
        await SendAsync(op.Client, Request(HttpMethod.Post, $"{basePath}/SmsRooftop/test-send",
            new { rooftopId = rooftopA, status = "InProgress", reason = "r" }, ETag(done)), HttpStatusCode.PreconditionFailed, seen, PreconditionFailed);

        // GET reflects it, with the row's ETag.
        var (_, afterBody) = await SendAsync(op.Client, Request(HttpMethod.Get, basePath), HttpStatusCode.OK, seen);
        var number = Step(Unit(JsonDocument.Parse(afterBody).RootElement, "SmsRooftop", rooftopA), "number");
        Assert.Equal("Done", number.GetProperty("status").GetString());
        Assert.Equal(ETag(done), "\"" + number.GetProperty("rowVersion").GetString() + "\"");
        Assert.Equal(op.AccountId.ToString(), number.GetProperty("updatedBy").GetString(), ignoreCase: true);

        // The note lands only in the Ops: audit row (with the reason and the operator); the entity rows carry the operator tier.
        var rowId = view.GetProperty("id").GetGuid();
        var audit = await AdminQueryAsync(tenantId,
            "SELECT Action, ISNULL(AfterJson, N''), Reason, ActorTier, EntityType FROM platform.AuditLog WHERE TenantId = @t AND EntityId = @id ORDER BY At",
            ("@t", tenantId), ("@id", rowId));
        var ops = audit.Where(r => (string)r[0]! == "Ops:SetOnboardingStep").ToList();
        Assert.Equal(2, ops.Count);
        var firstOps = ops.Single(r => JsonDocument.Parse((string)r[1]!).RootElement.GetProperty("Status").GetString() == "WaitingOnProvider");
        var firstJson = JsonDocument.Parse((string)firstOps[1]!).RootElement;
        Assert.Equal("Ported number, ticket 42", firstJson.GetProperty("Note").GetString());
        Assert.Equal(op.AccountId.ToString(), firstJson.GetProperty("Operator").GetString(), ignoreCase: true);
        Assert.Equal("Porting started", firstOps[2]);
        var entityRows = audit.Where(r => (string)r[4]! == nameof(MessagingOnboarding) && !((string)r[0]!).StartsWith("Ops:", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(entityRows);
        Assert.All(entityRows, r => Assert.DoesNotContain("ticket 42", (string)r[1]!, StringComparison.Ordinal));
        Assert.All(entityRows, r => Assert.Equal("Operator", r[3]));

        // The other tenant saw nothing.
        Assert.Equal(0, await AdminScalarAsync(otherTenant,
            "SELECT COUNT(*) FROM integration.MessagingOnboarding WHERE TenantId = @t", ("@t", otherTenant)));
    }
}

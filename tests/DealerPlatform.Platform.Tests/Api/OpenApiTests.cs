using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 5 Task 12: the OpenAPI document of the console and admin API (<c>GET /openapi/v1.json</c>), which the admin console's typed client is
/// generated from. Served anonymously in Development and Test only; documents exactly the allow-listed prefixes (<see cref="OpenApiSetup.DocumentedPrefixes"/>),
/// each operation with a unique camelCase operation id (its endpoint name), typed request and success schemas, the shared problem schema for
/// errors, and the API's header conventions (antiforgery, If-Match/ETag, impersonation). The Platform test host maps every route of the API
/// (the CRM and admin routes included), so every assertion lives here.
/// </summary>
[Collection("platform")]
public sealed partial class OpenApiTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly string[] Methods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];
    private static readonly string[] UnsafeMethods = ["put", "post", "delete", "patch"];

    private readonly ApiFactory _api = new(platform);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(string Raw, JsonElement Root)> DocumentAsync()
    {
        using var client = _api.NewClient(); // anonymous: no sign-in
        using var response = await client.GetAsync("/openapi/v1.json");
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"expected 200, got {(int)response.StatusCode}: {raw}");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return (raw, JsonDocument.Parse(raw).RootElement.Clone());
    }

    private sealed record Operation(string Path, string Method, JsonElement Body)
    {
        public string? Id => Body.TryGetProperty("operationId", out var id) ? id.GetString() : null;

        public IEnumerable<JsonElement> Parameters => Body.TryGetProperty("parameters", out var p) ? p.EnumerateArray() : [];

        public JsonElement? Parameter(string name, string @in) =>
            Parameters.Where(p => p.GetProperty("name").GetString() == name && p.GetProperty("in").GetString() == @in).Select(p => (JsonElement?)p).FirstOrDefault();

        public IEnumerable<(string Status, JsonElement Response)> Responses =>
            Body.GetProperty("responses").EnumerateObject().Select(r => (r.Name, r.Value));
    }

    private static List<Operation> Operations(JsonElement root) =>
        root.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Where(m => Methods.Contains(m.Name)).Select(m => new Operation(path.Name, m.Name, m.Value)))
            .ToList();

    private static Operation Op(JsonElement root, string operationId) =>
        Operations(root).SingleOrDefault(o => o.Id == operationId) ?? throw new Xunit.Sdk.XunitException($"No operation '{operationId}'.");

    /// <summary>A <c>$ref</c>'d schema resolved against <c>components.schemas</c> (one level).</summary>
    private static JsonElement Resolve(JsonElement root, JsonElement schema) =>
        schema.TryGetProperty("$ref", out var reference)
            ? root.GetProperty("components").GetProperty("schemas").GetProperty(reference.GetString()!["#/components/schemas/".Length..])
            : schema;

    // ---------------------------------------------------------------- served, environments

    [Fact]
    public async Task Document_is_served_in_test_and_lists_admin_and_ops_routes()
    {
        var (_, root) = await DocumentAsync();

        Assert.StartsWith("3.", root.GetProperty("openapi").GetString(), StringComparison.Ordinal);
        var paths = root.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var expected in new[]
                 {
                     "/ops/me", "/ops/tenants", "/ops/tenants/{tenantId}", "/ops/tenants/{tenantId}/status", "/ops/tenants/{tenantId}/impersonation",
                     "/ops/tenants/{tenantId}/settings/{key}", "/ops/tenants/{tenantId}/connections/{connectionId}/secret",
                     "/ops/tenants/{tenantId}/onboarding/sms/adoption", "/ops/tenants/{tenantId}/third-party-consent-sources",
                     "/api/admin/overview", "/api/admin/connections/{connectionId}/secret", "/api/admin/history",
                     "/api/admin/usage/stores", "/api/settings", "/api/settings/{key}", "/api/me", "/api/account/login", "/api/account/antiforgery",
                 })
            Assert.Contains(expected, paths);
    }

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Test", true)]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("development", true)] // environment names compare case-insensitively
    public void Document_is_served_only_in_development_and_test(string environment, bool served) =>
        Assert.Equal(served, OpenApiSetup.IsServed(new Env(environment)));

    [Fact]
    public async Task Document_is_not_served_in_production()
    {
        // A Production host with the settings StartupValidation requires outside Development/Test (as KeyVaultKekTests starts one),
        // the run's local test KEK explicitly allowed.
        await using var api = new ApiFactory(platform);
        await using var production = api.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("Account:PasswordResetUrl", "https://app.dealer.example/account/reset-password");
            b.UseSetting("Account:InviteUrl", "https://app.dealer.example/account/accept-invite");
            b.UseSetting("Crm:Unsubscribe:PublicBaseUrl", "https://api.dealer.example");
            b.UseSetting("Security:Kek:Provider", "Local");
            b.UseSetting("Security:AllowLocalKek", "true");
        });
        HttpClient NewClient() => production.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        var (tenantId, _) = await TestData.SeedTenantAsync(platform.Sql, "OpenApi" + Guid.NewGuid().ToString("N")[..10]);
        var user = await TestSignIn.CreateAsync(platform.Sql, NewClient, tenantId, api.Time);

        using var response = await user.Client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        // No endpoint for it at all, not a 404 from a mapped document route.
        var routes = production.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        Assert.DoesNotContain(routes, e => e.RoutePattern.RawText?.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase) == true);
        // Anyone else gets exactly what a path that does not exist gets (anonymous: the fallback policy's 401; an operator: 403), revealing nothing.
        var op = await OperatorSignIn.CreateAsync(production.Services, NewClient, api.Time);
        using var anonymous = NewClient();
        foreach (var client in new[] { anonymous, op.Client })
        {
            using var unknown = await client.GetAsync("/no-such-path");
            using var document = await client.GetAsync("/openapi/v1.json");
            Assert.Equal(unknown.StatusCode, document.StatusCode);
            Assert.NotEqual(HttpStatusCode.OK, document.StatusCode);
        }
    }

    // ---------------------------------------------------------------- operations

    [Fact]
    public async Task Operation_ids_are_unique()
    {
        var (_, root) = await DocumentAsync();
        var operations = Operations(root);

        Assert.NotEmpty(operations);
        foreach (var op in operations)
            Assert.True(op.Id is { } id && CamelCase().IsMatch(id), $"{op.Method.ToUpperInvariant()} {op.Path}: operationId '{op.Id}' is missing or not camelCase.");
        var duplicates = operations.GroupBy(o => o.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(duplicates);

        // The operation id is the endpoint's name (WithName), so links by name and the generated client agree.
        var named = _api.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Select(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var op in operations)
            Assert.Contains(op.Id!, named);

        // A few the console's client is written against.
        Assert.Equal(("/ops/tenants", "get"), (Op(root, "listTenants").Path, Op(root, "listTenants").Method));
        Assert.Equal(("/ops/tenants/{tenantId}/status", "post"), (Op(root, "setTenantStatus").Path, Op(root, "setTenantStatus").Method));
        Assert.Equal(("/ops/tenants/{tenantId}/impersonation", "post"), (Op(root, "startImpersonation").Path, Op(root, "startImpersonation").Method));
        Assert.Equal(("/api/admin/overview", "get"), (Op(root, "adminGetOverview").Path, Op(root, "adminGetOverview").Method));
        Assert.Equal(("/api/settings/{key}", "put"), (Op(root, "putSetting").Path, Op(root, "putSetting").Method));
    }

    [Fact]
    public async Task Public_ingress_is_not_documented()
    {
        var (_, root) = await DocumentAsync();

        foreach (var path in root.GetProperty("paths").EnumerateObject().Select(p => p.Name))
            foreach (var excluded in new[] { "/intake", "/webhooks", "/u", "/health", "/hubs", "/openapi", "/test" })
                Assert.False(path.Equals(excluded, StringComparison.OrdinalIgnoreCase) || path.StartsWith(excluded + "/", StringComparison.OrdinalIgnoreCase),
                    $"{path} is documented");
    }

    [Fact]
    public async Task Only_allow_listed_prefixes_are_documented()
    {
        var (_, root) = await DocumentAsync();
        var documented = Operations(root).Select(o => (o.Method.ToUpperInvariant(), o.Path)).ToHashSet();

        foreach (var (_, path) in documented)
            Assert.True(OpenApiSetup.DocumentedPrefixes.Any(p => path == p || path.StartsWith(p + "/", StringComparison.Ordinal)), $"{path} is not allow-listed");

        // Every route of the app under an allow-listed prefix is documented, with every method it answers; nothing else is (the CRM routes,
        // for example, come in a later plan).
        var expected = new HashSet<(string, string)>();
        foreach (var endpoint in _api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var path = "/" + ConstraintPattern().Replace(endpoint.RoutePattern.RawText!.Trim('/'), "{$1}");
            var methods = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods ?? [];
            foreach (var method in methods)
                if (OpenApiSetup.IsDocumented(path))
                    expected.Add((method, path));
        }
        Assert.NotEmpty(expected);
        Assert.Empty(expected.Except(documented));
        Assert.Empty(documented.Except(expected));
        Assert.DoesNotContain(documented, d => d.Path.StartsWith("/api/leads", StringComparison.Ordinal) || d.Path.StartsWith("/api/customers", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/ops", true)]
    [InlineData("/ops/tenants/{tenantId}", true)]
    [InlineData("/api/admin/overview", true)]
    [InlineData("/api/me", true)]
    [InlineData("/api/account/login", true)]
    [InlineData("/api/settings/{key}", true)]
    [InlineData("/opsx", false)] // segment-aware: a prefix is a whole segment
    [InlineData("/api/meetings", false)]
    [InlineData("/api/administrators", false)]
    [InlineData("/api/leads", false)]
    [InlineData("/intake/adf/{token}", false)]
    [InlineData("/webhooks/twilio/{routeKey}/sms", false)]
    [InlineData("/u/{token}", false)]
    [InlineData("/health/live", false)]
    [InlineData("/hubs/notifications", false)]
    [InlineData("ops/tenants", true)] // ApiExplorer's relative path has no leading slash
    public void Allow_list_is_by_whole_segments(string path, bool documented) =>
        Assert.Equal(documented, OpenApiSetup.IsDocumented(path));

    // ---------------------------------------------------------------- schemas

    [Fact]
    public async Task Every_documented_success_response_has_a_schema()
    {
        var (_, root) = await DocumentAsync();

        foreach (var op in Operations(root))
        {
            var label = $"{op.Id} ({op.Method.ToUpperInvariant()} {op.Path})";
            var successes = op.Responses.Where(r => r.Status.StartsWith('2')).ToList();
            Assert.True(successes.Count > 0, $"{label} declares no success response");
            foreach (var (status, response) in successes)
            {
                if (status is "204" or "202")
                {
                    Assert.False(response.TryGetProperty("content", out _), $"{label} {status} declares a body");
                    continue;
                }
                Assert.True(response.TryGetProperty("content", out var content), $"{label} {status} has no content");
                var json = content.EnumerateObject().ToList();
                Assert.True(json is [{ Name: "application/json" }], $"{label} {status}: {string.Join(", ", json.Select(j => j.Name))}");
                Assert.True(json[0].Value.TryGetProperty("schema", out var schema), $"{label} {status} has no schema");
                var resolved = Resolve(root, schema);
                Assert.True(resolved.TryGetProperty("type", out _) || resolved.TryGetProperty("$ref", out _), $"{label} {status}: untyped schema {schema}");
            }

            if (op.Body.TryGetProperty("requestBody", out var body))
            {
                var content = body.GetProperty("content").EnumerateObject().ToList();
                Assert.True(content is [{ Name: "application/json" }], $"{label} request: {string.Join(", ", content.Select(c => c.Name))}");
                Assert.True(content[0].Value.TryGetProperty("schema", out var schema) && schema.TryGetProperty("$ref", out _), $"{label}: request schema is not a named type");
            }
        }

        // Typed request bodies on the writes the console calls.
        foreach (var (id, schema) in new[]
                 {
                     ("createTenant", "OpsCreateTenantRequest"), ("setTenantStatus", "OpsStatusRequest"), ("startImpersonation", "OpsStartImpersonationRequest"),
                     ("putSetting", "PutSettingRequest"), ("opsPutSetting", "OpsPutSettingRequest"), ("adminPutConnectionSecret", "AdminPutSecretRequest"),
                     ("opsPutConnectionSecret", "OpsPutConnectionSecretRequest"), ("login", "LoginRequest"),
                     // User management Task 3: the People writes with a body.
                     ("adminInvitePerson", "AdminInvitePersonRequest"), ("adminUpdatePerson", "AdminUpdatePersonRequest"),
                 })
            Assert.Equal("#/components/schemas/" + schema,
                Op(root, id).Body.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());

        // And typed responses, by name.
        foreach (var (id, status, schema) in new[]
                 {
                     ("listTenants", "200", "OpsTenantPage"), ("getTenant", "200", "OpsTenantDetail"), ("createTenant", "201", "OpsCreateTenantResponse"),
                     ("startImpersonation", "201", "OpsStartImpersonationResponse"), ("adminGetOverview", "200", "AdminOverviewView"), ("getMe", "200", "MeResponse"),
                     ("login", "200", "LoginResponse"), ("provisionSmsSubaccount", "200", "ProvisioningView"),
                 })
            Assert.Equal("#/components/schemas/" + schema,
                Op(root, id).Body.GetProperty("responses").GetProperty(status).GetProperty("content").GetProperty("application/json").GetProperty("schema")
                    .GetProperty("$ref").GetString());
        // Request bodies: a member that may be null may also be left out (System.Text.Json reads it as null; validation answers 400), while a
        // response always carries every member. A nullable body (T?) is an optional body of T.
        var schemas = root.GetProperty("components").GetProperty("schemas");
        Assert.False(schemas.GetProperty("LoginRequest").TryGetProperty("required", out _));
        Assert.False(schemas.GetProperty("ProviderCredentials").TryGetProperty("required", out _));
        Assert.Contains("trialEndsAt", schemas.GetProperty("OpsTenantSummary").GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        var optional = Op(root, "adoptEmailAccount").Body.GetProperty("requestBody");
        Assert.False(optional.TryGetProperty("required", out var bodyRequired) && bodyRequired.GetBoolean());
        Assert.True(Op(root, "createTenant").Body.GetProperty("requestBody").GetProperty("required").GetBoolean());

        var list = Op(root, "adminListConnections").Body.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.Equal("array", list.GetProperty("type").GetString());
        Assert.Equal("#/components/schemas/AdminConnectionView", list.GetProperty("items").GetProperty("$ref").GetString());
    }

    [Fact]
    public async Task Enums_are_described_as_strings()
    {
        var (_, root) = await DocumentAsync();

        // The API's JSON options have no string-enum converter, so a CLR enum in a request or response would travel as a number: none is
        // exposed (every enum-valued member is a string carrying the enum's exact name). Any enum the document lists must be of strings.
        var enums = new List<JsonElement>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Name == "enum")
                        enums.Add(p.Value);
                    Walk(p.Value);
                }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var item in e.EnumerateArray())
                    Walk(item);
        }
        Walk(root);
        // (A nullable member's list also carries null: final review A1.)
        foreach (var values in enums)
            Assert.All(values.EnumerateArray(), v => Assert.True(v.ValueKind is JsonValueKind.String or JsonValueKind.Null, v.ValueKind.ToString()));
        // Numbers are numbers (the web defaults also read them from strings, which the document does not advertise).
        var units = root.GetProperty("components").GetProperty("schemas").GetProperty("AdminUsageView").GetProperty("properties").GetProperty("units");
        Assert.Equal("integer", units.GetProperty("type").GetString());
        Assert.False(units.TryGetProperty("pattern", out _));
        Assert.Equal("string", Resolve(root, root.GetProperty("components").GetProperty("schemas").GetProperty("OpsTenantSummary"))
            .GetProperty("properties").GetProperty("status").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Status_like_members_list_their_values_and_required_query_parameters_say_so()
    {
        // Final review A1.
        var (_, root) = await DocumentAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        List<string?> Values(string schema, string member) =>
            Resolve(root, schemas.GetProperty(schema)).GetProperty("properties").GetProperty(member).GetProperty("enum").EnumerateArray()
                .Select(v => v.ValueKind == JsonValueKind.Null ? null : v.GetString()).ToList();

        Assert.Equal(["Trial", "Active", "Suspended", "Closed"], Values("AdminOverviewView", "status"));
        Assert.Equal(["Sms", "Email"], Values("AdminChannelView", "channel"));
        Assert.Equal(["Managed", "DealerOwned"], Values("AdminChannelView", "accountMode"));
        Assert.Equal(["NotStarted", "InProgress", "WaitingOnProvider", "ActionRequired", "Done", "Failed"], Values("AdminStepView", "status"));
        Assert.Equal(["Draft", "Active", "Disabled", "AuthFailed"], Values("OpsConnectionView", "status"));
        Assert.Equal(["Twilio", "SendGrid"], Values("OpsConnectionView", "provider"));
        Assert.Equal(["Managed", "Dealer"], Values("AdminConnectionView", "ownership")); // Plan 7 Task 1: what the dealer view sends
        Assert.Equal(["Platform", "Dealer"], Values("OpsConnectionView", "ownership"));
        Assert.Equal(["Setting", "ContractLimit", "Connection", "AccountStatus", "StaffView", "Person"], Values("AdminHistoryView", "what"));
        Assert.Equal(["Trial", "Active", "Suspended", "Closed"], Values("OpsTenantSummary", "status"));
        Assert.Contains("Active", Values("OpsSetConnectionStatusRequest", "status"));
        Assert.DoesNotContain("NotStarted", Values("OpsSetStepRequest", "status"));

        // removeThirdPartyConsentSource answers 400 without its reason: documented as required.
        Assert.True(Op(root, "removeThirdPartyConsentSource").Parameter("reason", "query") is { } reason && reason.GetProperty("required").GetBoolean());
        // Staff console Task 12: opsClearSetting answers 400 without its reason or rooftopId.
        Assert.True(Op(root, "opsClearSetting").Parameter("reason", "query") is { } clearReason && clearReason.GetProperty("required").GetBoolean());
        Assert.True(Op(root, "opsClearSetting").Parameter("rooftopId", "query") is { } clearRooftop && clearRooftop.GetProperty("required").GetBoolean());
        Assert.Equal(["Internet", "Phone", "WalkIn", "Referral", "Event", "Service", "Marketing"], Values("OpsLeadSourceView", "category"));
        // adminPutConnectionSecret refuses impersonation: no impersonation headers (putSetting, the one marked write, has them).
        Assert.Null(Op(root, "adminPutConnectionSecret").Parameter("X-Impersonate-Tenant", "header"));
        Assert.NotNull(Op(root, "putSetting").Parameter("X-Impersonate-Tenant", "header"));
        // Plan 7 Task 1: the dealer's clear needs its rooftopId and is never written under impersonation (no impersonation headers).
        Assert.True(Op(root, "clearSetting").Parameter("rooftopId", "query") is { } dealerClearRooftop && dealerClearRooftop.GetProperty("required").GetBoolean());
        Assert.Null(Op(root, "clearSetting").Parameter("X-Impersonate-Tenant", "header"));
        Assert.Null(Op(root, "clearSetting").Parameter("X-Impersonation-Session", "header"));
        Assert.NotNull(Op(root, "adminGetUsageByStore").Parameter("X-Impersonation-Session", "header"));
        Assert.Null(Op(root, "listImpersonationSessions").Parameter("X-Impersonate-Tenant", "header"));
    }

    [Fact]
    public async Task Every_documented_operation_declares_problem_json_errors()
    {
        var (_, root) = await DocumentAsync();

        var problem = root.GetProperty("components").GetProperty("schemas").GetProperty("Problem");
        var properties = problem.GetProperty("properties");
        foreach (var name in new[] { "type", "title", "status", "detail", "instance", "correlationId", "reasonCode", "errors", "personId" })
            Assert.True(properties.TryGetProperty(name, out _), $"Problem has no '{name}'");

        foreach (var op in Operations(root))
        {
            var errors = op.Responses.Where(r => r.Status == "default" || r.Status.StartsWith('4') || r.Status.StartsWith('5')).ToList();
            Assert.True(errors.Count > 0, $"{op.Id} declares no error response");
            Assert.Contains(errors, e => e.Status == "default");
            foreach (var (status, response) in errors)
            {
                var content = response.GetProperty("content").EnumerateObject().ToList();
                Assert.True(content is [{ Name: "application/problem+json" }], $"{op.Id} {status}: {string.Join(", ", content.Select(c => c.Name))}");
                Assert.Equal("#/components/schemas/Problem", content[0].Value.GetProperty("schema").GetProperty("$ref").GetString());
            }
        }

        // Statuses that follow from the conventions: authenticated routes 401/403, unsafe methods 400 (antiforgery), If-Match 412/428.
        Assert.Contains(Op(root, "listTenants").Responses, r => r.Status == "401");
        Assert.Contains(Op(root, "listTenants").Responses, r => r.Status == "403");
        Assert.Contains(Op(root, "createTenant").Responses, r => r.Status == "400");
        Assert.Contains(Op(root, "adminPutConnectionSecret").Responses, r => r.Status == "428");
        Assert.Contains(Op(root, "adminPutConnectionSecret").Responses, r => r.Status == "412");
        Assert.DoesNotContain(Op(root, "getAntiforgeryToken").Responses, r => r.Status == "401");
    }

    [Fact]
    public async Task Credential_schemas_are_write_only_and_have_no_examples()
    {
        var (raw, root) = await DocumentAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");

        var credentials = schemas.GetProperty("ProviderCredentials");
        var members = credentials.GetProperty("properties").EnumerateObject().ToList();
        Assert.Equal(["twilioAuthToken", "twilioApiKeySid", "twilioApiKeySecret", "sendGridApiKey"], members.Select(m => m.Name));
        foreach (var member in members)
        {
            Assert.True(member.Value.TryGetProperty("writeOnly", out var writeOnly) && writeOnly.GetBoolean(), $"{member.Name} is not write-only");
            Assert.False(member.Value.TryGetProperty("example", out _));
            Assert.False(member.Value.TryGetProperty("examples", out _));
            Assert.False(member.Value.TryGetProperty("default", out _));
        }
        foreach (var put in new[] { "AdminPutSecretRequest", "OpsPutConnectionSecretRequest" })
        {
            var credentialsProperty = schemas.GetProperty(put).GetProperty("properties").GetProperty("credentials");
            Assert.Contains("#/components/schemas/ProviderCredentials", credentialsProperty.ToString(), StringComparison.Ordinal);
        }

        // Passwords and one-time tokens sent to the account endpoints are write-only too.
        foreach (var (schema, property) in new[]
                 {
                     ("LoginRequest", "password"), ("AcceptInviteRequest", "password"), ("AcceptInviteRequest", "token"),
                     ("ResetPasswordRequest", "newPassword"), ("ResetPasswordRequest", "token"),
                 })
        {
            var member = schemas.GetProperty(schema).GetProperty("properties").GetProperty(property);
            Assert.True(member.TryGetProperty("writeOnly", out var writeOnly) && writeOnly.GetBoolean(), $"{schema}.{property} is not write-only");
        }

        // No example values anywhere in the document.
        Assert.DoesNotContain("\"example\"", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("\"examples\"", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Document_has_no_secret_looking_values()
    {
        var (raw, _) = await DocumentAsync();

        foreach (var known in new[] { ApiFactory.WebhookSigningKey, ApiFactory.UnsubscribeSigningKey, ApiFactory.SendGridParentApiKey, IdentityTestHost.Kek })
            Assert.DoesNotContain(known, raw, StringComparison.Ordinal);
        foreach (var pattern in new[]
                 {
                     @"\bfake-[a-z0-9-]*(token|key|secret)", @"test-only-[a-z0-9-]*key", @"SG\.[A-Za-z0-9_-]{6,}", @"\bAC[0-9a-f]{32}\b", @"\bSK[0-9a-f]{32}\b",
                     @"\bACtest", @"-----BEGIN", @"(?i)password=", @"(?i)user id=", @"(?i)\bdp_(app|platform|identity)(_test)?\b",
                 })
            Assert.False(Regex.IsMatch(raw, pattern), $"the document matches {pattern}");
        // No real or example hosts (the repo is public): only the problem type base and the OpenAPI spec's own URIs.
        foreach (Match url in Regex.Matches(raw, @"https?://[^""\s]+"))
            Assert.True(url.Value.StartsWith("https://dealer-platform/errors/", StringComparison.Ordinal), $"the document names {url.Value}");
    }

    // ---------------------------------------------------------------- conventions

    [Fact]
    public async Task Document_describes_cookie_auth_antiforgery_and_concurrency_headers()
    {
        var (_, root) = await DocumentAsync();

        var scheme = root.GetProperty("components").GetProperty("securitySchemes").GetProperty("cookie");
        Assert.Equal("apiKey", scheme.GetProperty("type").GetString());
        Assert.Equal("cookie", scheme.GetProperty("in").GetString());
        Assert.Equal("__Host-dp", scheme.GetProperty("name").GetString());

        foreach (var op in Operations(root))
        {
            // Antiforgery: required on every unsafe method, absent on safe ones.
            var csrf = op.Parameter("X-CSRF-TOKEN", "header");
            if (UnsafeMethods.Contains(op.Method))
                Assert.True(csrf is { } p && Required(p), $"{op.Id} has no required X-CSRF-TOKEN");
            else
                Assert.Null(csrf);

            // Cookie auth on every authenticated operation; anonymous ones say so with an empty requirement.
            var security = op.Body.GetProperty("security").EnumerateArray().ToList();
            if (op.Id is "getAntiforgeryToken" or "login" or "loginTwoFactor" or "loginRecovery" or "logout" or "acceptInvite" or "forgotPassword" or "resetPassword")
                Assert.Empty(security);
            else
                Assert.True(security is [var requirement] && requirement.TryGetProperty("cookie", out _), $"{op.Id}: {op.Body.GetProperty("security")}");

            // The impersonation headers: optional, on the tenant routes an operator may impersonate (never /ops, /api/account or /api/me), and
            // on those only for reads and the one write marked AllowImpersonatedWrite (final review A1: e.g. adminPutConnectionSecret refuses them).
            var impersonate = op.Parameter("X-Impersonate-Tenant", "header");
            var session = op.Parameter("X-Impersonation-Session", "header");
            var impersonable = (op.Path.StartsWith("/api/admin", StringComparison.Ordinal) || op.Path.StartsWith("/api/settings", StringComparison.Ordinal))
                               && (!UnsafeMethods.Contains(op.Method) || op.Id == "putSetting");
            Assert.Equal(impersonable, impersonate is not null);
            Assert.Equal(impersonable, session is not null);
            if (impersonable)
            {
                Assert.False(Required(impersonate!.Value));
                Assert.False(Required(session!.Value));
                Assert.Equal("uuid", impersonate.Value.GetProperty("schema").GetProperty("format").GetString());
            }
        }

        // If-Match: required where the endpoint answers 428 without it, optional on upserts; ETag on the responses that set it.
        foreach (var (id, required) in new[]
                 {
                     ("adminPutConnectionSecret", true), ("opsPutConnectionSecret", true), ("setConnectionStatus", true), ("removeThirdPartyConsentSource", true), ("opsClearSetting", true),
                     ("endEntitlement", true), ("replaceEntitlement", true), ("cancelScheduledEntitlement", true), ("setCampaignThroughput", true), ("putSetting", false), ("opsPutSetting", false), ("putBusinessProfile", false),
                     ("setOnboardingStep", false), ("revertBrandUnit", false), ("provisionSmsBusinessProfile", false),
                 })
        {
            var ifMatch = Op(root, id).Parameter("If-Match", "header");
            Assert.True(ifMatch is not null, $"{id} has no If-Match");
            Assert.Equal(required, Required(ifMatch!.Value));
        }
        Assert.Null(Op(root, "listTenants").Parameter("If-Match", "header"));
        Assert.Null(Op(root, "createTenant").Parameter("If-Match", "header"));

        foreach (var (id, status) in new[]
                 {
                     ("putSetting", "204"), ("opsPutSetting", "204"), ("adminPutConnectionSecret", "204"), ("grantEntitlement", "201"), ("replaceEntitlement", "201"), ("cancelScheduledEntitlement", "200"), ("createConnection", "201"),
                     ("addThirdPartyConsentSource", "201"), ("setOnboardingStep", "200"), ("putBusinessProfile", "200"), ("setCampaignThroughput", "200"),
                 })
            Assert.True(Op(root, id).Body.GetProperty("responses").GetProperty(status).TryGetProperty("headers", out var headers) && headers.TryGetProperty("ETag", out _),
                $"{id} {status} declares no ETag");
        Assert.False(Op(root, "listTenants").Body.GetProperty("responses").GetProperty("200").TryGetProperty("headers", out _));
    }

    [Fact]
    public async Task Document_route_is_anonymous_and_skips_tenant_resolution()
    {
        await DocumentAsync(); // builds the host
        var endpoint = _api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.StartsWith("/openapi", StringComparison.Ordinal) == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>());
        Assert.NotNull(endpoint.Metadata.GetMetadata<DealerPlatform.Api.Auth.SkipTenantResolutionMetadata>());
    }

    /// <summary>A parameter's <c>required</c> (omitted when false).</summary>
    private static bool Required(JsonElement parameter) => parameter.TryGetProperty("required", out var required) && required.GetBoolean();

    [GeneratedRegex("^[a-z][A-Za-z0-9]*$")]
    private static partial Regex CamelCase();

    /// <summary>A route parameter with its constraint (<c>{tenantId:guid}</c>) as the document writes it (<c>{tenantId}</c>).</summary>
    [GeneratedRegex(@"\{([A-Za-z0-9_]+)(:[^}]*)?\}")]
    private static partial Regex ConstraintPattern();

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

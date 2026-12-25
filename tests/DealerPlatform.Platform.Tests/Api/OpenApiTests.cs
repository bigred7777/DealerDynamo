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
/// generated from. Served anonymously in Development and Test only; documents exactly the allow-listed prefixes (<see cref="OpenApiSetup.DocumentedPrefixes"/>)
/// and the operations marked <c>Documented()</c> (CRM daily work Task 1: the CRM operations the screens use),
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

        // Every route of the app under an allow-listed prefix is documented, with every method it answers, and so is every route marked
        // Documented() (CRM daily work Task 1: the CRM operations the screens use, one by one); nothing else is.
        var expected = new HashSet<(string, string)>();
        var marked = new HashSet<(string, string)>();
        foreach (var endpoint in _api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var path = "/" + ConstraintPattern().Replace(endpoint.RoutePattern.RawText!.Trim('/'), "{$1}");
            var methods = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods ?? [];
            var documentedOperation = endpoint.Metadata.GetMetadata<DocumentedOperationMetadata>() is not null;
            foreach (var method in methods)
            {
                if (OpenApiSetup.IsDocumented(path) || documentedOperation)
                    expected.Add((method, path));
                if (documentedOperation)
                    marked.Add((method, path));
            }
        }
        Assert.NotEmpty(expected);
        Assert.NotEmpty(marked);
        Assert.Empty(expected.Except(documented));
        Assert.Empty(documented.Except(expected));
        foreach (var (method, path) in documented)
            Assert.True(OpenApiSetup.DocumentedPrefixes.Any(p => path == p || path.StartsWith(p + "/", StringComparison.Ordinal)) || marked.Contains((method, path)),
                $"{method} {path} is neither allow-listed nor marked Documented()");
        Assert.DoesNotContain(documented, d => d.Path == "/api/leads/raw/{rawId}/reprocess");
        Assert.DoesNotContain(documented, d => d.Path == "/api/customers/{id}/sensitive");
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
                if (status == "204")
                {
                    Assert.False(response.TryGetProperty("content", out _), $"{label} {status} declares a body");
                    continue;
                }
                // CRM daily work Task 1: a 202 may carry a body (sendCustomerMessage answers {messageId, conversationId}); when it does, it is typed.
                if (status == "202" && !response.TryGetProperty("content", out _))
                    continue;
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
                Assert.True(content[0].Value.TryGetProperty("schema", out var schema), $"{label}: request has no schema");
                // CRM daily work Task 1: the customer merge patch is read as raw JSON (absent and null differ), so its body is an open object.
                if (op.Id == "updateCustomer")
                    AssertOpenObject(schema, label);
                else
                    Assert.True(schema.TryGetProperty("$ref", out _), $"{label}: request schema is not a named type");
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

    // ---------------------------------------------------------------- CRM (CRM daily work Task 1)

    /// <summary>
    /// One CRM operation the screens use: its route, operation id, its one success status and body schema (null: no body), whether it requires
    /// If-Match, the statuses whose response carries an ETag, and the problem statuses it declares beyond the conventions. A schema ending in
    /// <c>[]</c> is a JSON array of that schema (CRM daily work Task 4: the look-ups answer plain arrays).
    /// </summary>
    private sealed record CrmOperation(string Method, string Path, string Id, int Success, string? Schema, bool IfMatch, int[] ETag, int[] Problems)
    {
        public string Label => $"{Method} {Path} {Id}";
    }

    /// <summary>The route prefixes of the CRM API, documented or not.</summary>
    private static readonly string[] CrmPrefixes = ["/api/leads", "/api/opportunities", "/api/customers", "/api/activities", "/api/tasks", "/api/appointments", "/api/crm", "/api/showroom"];

    /// <summary>
    /// Every CRM operation the document describes, and nothing else under <see cref="CrmPrefixes"/>. A task that documents another CRM operation
    /// (<c>Documented()</c>) adds it here.
    /// </summary>
    private static readonly CrmOperation[] CrmOperations =
    [
        new("GET", "/api/leads", "listLeads", 200, "PagedResultOfLeadListItem", false, [], [404]),
        new("GET", "/api/leads/{id}", "getLead", 200, "LeadDetail", false, [200], []),
        new("POST", "/api/leads", "createLead", 201, "LeadManualLeadResponse", false, [], [404]),
        new("POST", "/api/leads/{id}/assign", "assignLead", 200, "LeadAssignResponse", true, [200], []),
        new("POST", "/api/leads/{id}/status", "changeLeadStatus", 204, null, true, [204], [409]),
        new("GET", "/api/opportunities/{id}", "getOpportunity", 200, "OpportunityDetail", false, [200], []),
        new("POST", "/api/opportunities/{id}/stage", "changeOpportunityStage", 204, null, true, [204], [409]),
        new("GET", "/api/customers", "searchCustomers", 200, "PagedResultOfCustomerListItem", false, [], []),
        new("POST", "/api/customers", "createCustomer", 201, "CustomerCreatedResponse", false, [], [404, 409]),
        new("GET", "/api/customers/{id}", "getCustomer", 200, "Customer360", false, [200], []),
        new("PATCH", "/api/customers/{id}", "updateCustomer", 204, null, true, [204], []),
        new("POST", "/api/customers/{id}/emails", "addCustomerEmail", 201, "CustomerCreatedResponse", false, [], [409]),
        new("POST", "/api/customers/{id}/phones", "addCustomerPhone", 201, "CustomerCreatedResponse", false, [], [409]),
        new("DELETE", "/api/customers/{id}/emails/{pointId}", "removeCustomerEmail", 204, null, false, [], [409]),
        new("DELETE", "/api/customers/{id}/phones/{pointId}", "removeCustomerPhone", 204, null, false, [], [409]),
        new("DELETE", "/api/customers/{id}/emails/{pointId}/undeliverable", "clearEmailUndeliverable", 204, null, false, [], [409]),
        new("POST", "/api/customers/{id}/consents", "recordConsent", 201, "CustomerCreatedResponse", false, [], [409]),
        new("POST", "/api/activities", "logActivity", 201, "ActivityCreatedResponse", false, [], [404]),
        new("GET", "/api/customers/{id}/timeline", "getCustomerTimeline", 200, "ActivityTimelineResponse", false, [], []),
        new("GET", "/api/tasks", "listTasks", 200, "PagedResultOfTaskItem", false, [], []),
        new("GET", "/api/tasks/{id}", "getTask", 200, "TaskItem", false, [200], []),
        new("POST", "/api/tasks", "createTask", 201, "ActivityCreatedResponse", false, [201], [404]),
        new("POST", "/api/tasks/{id}/complete", "completeTask", 204, null, true, [204], [409]),
        new("POST", "/api/tasks/{id}/cancel", "cancelTask", 204, null, true, [204], [409]),
        new("POST", "/api/tasks/{id}/assign", "assignTask", 204, null, true, [204], [409]),
        new("POST", "/api/appointments", "createAppointment", 201, "AppointmentCreateResponse", false, [201], [404, 409]),
        new("GET", "/api/appointments", "listAppointments", 200, "PagedResultOfAppointmentItem", false, [], [404]),
        new("GET", "/api/appointments/{id}", "getAppointment", 200, "AppointmentItem", false, [200], []),
        new("PATCH", "/api/appointments/{id}", "updateAppointment", 204, null, true, [204], [409]),
        new("POST", "/api/appointments/{id}/status", "changeAppointmentStatus", 204, null, true, [204], [409]),
        new("POST", "/api/customers/{id}/messages", "sendCustomerMessage", 202, "MessageQueuedResponse", false, [], [409, 503]),
        new("GET", "/api/crm/dashboard", "getCrmDashboard", 200, "CrmDashboard", false, [], [404, 503]),
        // CRM daily work Task 4: the look-ups.
        new("GET", "/api/crm/assignable-people", "listAssignablePeople", 200, "AssignablePerson[]", false, [], [404]),
        new("GET", "/api/crm/lead-sources", "listLeadSources", 200, "LeadSourceOption[]", false, [], []),
        new("GET", "/api/crm/sending-templates", "listSendingTemplates", 200, "SendingTemplate[]", false, [], [404]),
        // CRM daily work Task 6: My day.
        new("GET", "/api/crm/my-day", "getMyDay", 200, "MyDay", false, [], [404]),
        // CRM showroom Task 3: the up queue and the visits. 503 where the answer names people; the two visit writes name nobody.
        new("GET", "/api/showroom/{rooftop}/up-queue", "getUpQueue", 200, "UpQueueEntry[]", false, [], [503]),
        new("POST", "/api/showroom/{rooftop}/up-queue/join", "joinUpQueue", 200, "UpQueueEntry[]", false, [], [409, 503]),
        new("POST", "/api/showroom/{rooftop}/up-queue/leave", "leaveUpQueue", 200, "UpQueueEntry[]", false, [], [409, 503]),
        new("POST", "/api/showroom/{rooftop}/up-queue/away", "stepAwayFromUpQueue", 200, "UpQueueEntry[]", false, [], [409, 503]),
        new("POST", "/api/showroom/{rooftop}/up-queue/back", "returnToUpQueue", 200, "UpQueueEntry[]", false, [], [409, 503]),
        new("POST", "/api/showroom/{rooftop}/up-queue/reorder", "reorderUpQueue", 200, "UpQueueEntry[]", false, [], [503]),
        new("POST", "/api/showroom/{rooftop}/up-queue/move", "moveInUpQueue", 200, "UpQueueEntry[]", false, [], [409, 503]),
        new("DELETE", "/api/showroom/{rooftop}/up-queue/{userId}", "removeFromUpQueue", 200, "UpQueueEntry[]", false, [], [503]),
        new("POST", "/api/showroom/visits", "startShowroomVisit", 201, "ShowroomStartVisitResponse", false, [], [404, 409]),
        new("POST", "/api/showroom/visits/{id}/depart", "endShowroomVisit", 200, "ShowroomDepartResponse", false, [], [409]),
        new("POST", "/api/showroom/visits/{id}/call", "callShowroomVisitSalesperson", 200, "ShowroomCallResponse", false, [], [409]),
        new("POST", "/api/showroom/visits/{id}/handover", "handOverShowroomVisit", 200, "ShowroomHandOverResponse", false, [], [409]),
        new("GET", "/api/showroom/{rooftop}/board", "getShowroomBoard", 200, "BoardVisit[]", false, [], [409, 503]),
        new("GET", "/api/showroom/{rooftop}/open-visits", "getOpenShowroomVisits", 200, "OpenVisits", false, [], [503]),
    ];

    private static bool IsCrmPath(string path) => CrmPrefixes.Any(p => path == p || path.StartsWith(p + "/", StringComparison.Ordinal));

    private static List<Operation> CrmDocumented(JsonElement root) => Operations(root).Where(o => IsCrmPath(o.Path)).ToList();

    [Fact]
    public async Task Crm_operations_the_screens_use_are_documented_and_nothing_else()
    {
        var (_, root) = await DocumentAsync();
        var crm = CrmDocumented(root);

        Assert.Equal(CrmOperations.Select(o => o.Label).Order(StringComparer.Ordinal),
            crm.Select(o => $"{o.Method.ToUpperInvariant()} {o.Path} {o.Id}").Order(StringComparer.Ordinal));

        // Task 1 review M1: every route marked Documented(), under any prefix, is one of these operations (a campaign or intake route
        // marked by mistake fails here, not only in the snapshot diff).
        var marked = new List<string>();
        foreach (var endpoint in _api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            if (endpoint.Metadata.GetMetadata<DocumentedOperationMetadata>() is null)
                continue;
            var path = "/" + ConstraintPattern().Replace(endpoint.RoutePattern.RawText!.Trim('/'), "{$1}");
            marked.AddRange((endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {path}"));
        }
        Assert.Equal(CrmOperations.Select(o => $"{o.Method} {o.Path}").Order(StringComparer.Ordinal), marked.Order(StringComparer.Ordinal));

        // Sensitive data, reprocessing, enrolment, templates, possible revocations and the opt-out button are not for these screens.
        var paths = root.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var absent in new[]
                 {
                     "/api/customers/{id}/sensitive", "/api/leads/raw/{rawId}/reprocess", "/api/leads/{id}/enroll", "/api/crm/templates",
                     "/api/crm/possible-revocations", "/api/customers/{id}/opt-out", "/api/opportunities",
                 })
            Assert.DoesNotContain(absent, paths);

        foreach (var op in crm)
            Assert.True(op.Body.TryGetProperty("tags", out var tags) && tags.EnumerateArray().Select(t => t.GetString()).SequenceEqual(["Crm"]),
                $"{op.Id} is not tagged Crm");
    }

    [Fact]
    public async Task Crm_operations_declare_their_success_concurrency_and_conflicts()
    {
        var (_, root) = await DocumentAsync();

        foreach (var expected in CrmOperations)
        {
            var op = Op(root, expected.Id);
            var successes = op.Responses.Where(r => r.Status.StartsWith('2')).ToList();
            Assert.Equal([expected.Success.ToString(System.Globalization.CultureInfo.InvariantCulture)], successes.Select(s => s.Status));
            var success = successes[0].Response;
            if (expected.Schema is null)
                Assert.False(success.TryGetProperty("content", out _), $"{expected.Id} declares a body");
            else
            {
                var schema = success.GetProperty("content").GetProperty("application/json").GetProperty("schema");
                if (expected.Schema.EndsWith("[]", StringComparison.Ordinal))
                {
                    Assert.Equal("array", schema.GetProperty("type").GetString());
                    schema = schema.GetProperty("items");
                }

                Assert.Equal("#/components/schemas/" + expected.Schema.TrimEnd('[', ']'), schema.GetProperty("$ref").GetString());
            }

            var ifMatch = op.Parameter("If-Match", "header");
            if (expected.IfMatch)
                Assert.True(ifMatch is { } p && Required(p), $"{expected.Id} does not require If-Match");
            else
                Assert.Null(ifMatch);

            foreach (var (status, response) in op.Responses)
                Assert.True(expected.ETag.Select(s => s.ToString(System.Globalization.CultureInfo.InvariantCulture)).Contains(status)
                            == (response.TryGetProperty("headers", out var headers) && headers.TryGetProperty("ETag", out _)),
                    $"{expected.Id} {status}: ETag declared or missing");

            foreach (var problem in expected.Problems)
                Assert.True(op.Responses.Any(r => r.Status == problem.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    $"{expected.Id} does not declare {problem}");

            // Task 1 review M4: and nothing else: the error statuses are exactly the conventions (OpenApiSetup) plus the listed problems.
            var conventions = new SortedSet<int> { 401, 403 };
            if (expected.Method != "GET" || op.Body.TryGetProperty("parameters", out var parameters)
                && parameters.EnumerateArray().Any(p => p.GetProperty("in").GetString() == "query"))
                conventions.Add(400);
            if (expected.Path.Contains('{', StringComparison.Ordinal))
                conventions.Add(404);
            if (expected.IfMatch)
                conventions.UnionWith([412, 428]);
            Assert.Equal(conventions.Union(expected.Problems).Order(),
                op.Responses.Where(r => r.Status != "default" && !r.Status.StartsWith('2'))
                    .Select(r => int.Parse(r.Status, System.Globalization.CultureInfo.InvariantCulture)).Order());
        }
    }

    [Fact]
    public async Task Crm_schema_ids_are_prefixed_by_their_endpoint_class()
    {
        var (_, root) = await DocumentAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");

        // The CRM endpoint classes reuse StatusRequest, ConsentRequest and CreatedResponse: each is prefixed by its class's stem.
        foreach (var id in new[]
                 {
                     "LeadStatusRequest", "AppointmentStatusRequest", "CustomerCreatedResponse", "ActivityCreatedResponse", "LeadConsentRequest",
                     "CustomerConsentRequest", "CustomerConsentView", "CustomerLeadView", "CustomerOpportunityView", "ActivityTimelineResponse",
                     // Names that already start with their stem, and types outside the endpoint classes, keep their names.
                     "LeadListItem", "LeadDetail", "TaskItem", "AppointmentItem", "Customer360", "CustomerListItem", "OpportunityDetail",
                     "TimelineItem", "CustomerVehicleView", "CrmDashboard", "AssignablePerson", "LeadSourceOption", "SendingTemplate",
                     "MyDay", "MyDayLead", "MyDayReply",
                     "ShowroomStartVisitRequest", "ShowroomNewCustomerRequest", "ShowroomStartVisitResponse", "ShowroomDepartRequest",
                     "ShowroomDepartResponse", "ShowroomCallResponse", "ShowroomHandOverRequest", "ShowroomHandOverResponse", "ShowroomReorderRequest", "ShowroomMoveRequest", "UpQueueEntry", "BoardVisit", "OpenVisits",
                     // A closed generic page is named by its item type, never prefixed.
                     "PagedResultOfLeadListItem", "PagedResultOfCustomerListItem", "PagedResultOfTaskItem", "PagedResultOfAppointmentItem",
                     "MyDayListOfMyDayLead", "MyDayListOfMyDayReply", "MyDayListOfTaskItem", "MyDayListOfAppointmentItem",
                 })
            Assert.True(schemas.TryGetProperty(id, out _), $"no schema '{id}'");
        foreach (var bare in new[] { "StatusRequest", "CreatedResponse", "ConsentRequest", "CustomerCustomer360", "LeadLeadListItem", "RevocationCreatedResponse" })
            Assert.False(schemas.TryGetProperty(bare, out _), $"schema '{bare}' exists");
        Assert.DoesNotContain(schemas.EnumerateObject(), s => s.Name.StartsWith("LeadPagedResult", StringComparison.Ordinal)
                                                             || s.Name.StartsWith("CustomerPagedResult", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Send_message_documents_its_refusals()
    {
        var (_, root) = await DocumentAsync();

        var send = Op(root, "sendCustomerMessage");
        var conflict = send.Responses.Single(r => r.Status == "409").Response;
        Assert.Equal("#/components/schemas/Problem",
            conflict.GetProperty("content").GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString());
        foreach (var slug in new[] { "no-sender-address", "quiet-hours", "notBefore", "reason" })
            Assert.Contains(slug, conflict.GetProperty("description").GetString(), StringComparison.Ordinal);

        var problem = root.GetProperty("components").GetProperty("schemas").GetProperty("Problem").GetProperty("properties");
        Assert.Equal("string", problem.GetProperty("notBefore").GetProperty("type").GetString());
        Assert.Equal("date-time", problem.GetProperty("notBefore").GetProperty("format").GetString());
        Assert.Equal("string", problem.GetProperty("reason").GetProperty("type").GetString());
        Assert.Equal("DealerDynamo console, admin and CRM API", root.GetProperty("info").GetProperty("title").GetString());
    }

    [Fact]
    public async Task No_crm_operation_documents_the_impersonation_headers()
    {
        var (_, root) = await DocumentAsync();

        var crm = CrmDocumented(root);
        Assert.NotEmpty(crm);
        foreach (var op in crm)
        {
            Assert.Null(op.Parameter("X-Impersonate-Tenant", "header"));
            Assert.Null(op.Parameter("X-Impersonation-Session", "header"));
        }
    }

    [Fact]
    public async Task Crm_status_like_members_list_their_values()
    {
        var (_, root) = await DocumentAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        List<string?> Values(string schema, string member) =>
            schemas.GetProperty(schema).GetProperty("properties").GetProperty(member).GetProperty("enum").EnumerateArray()
                .Select(v => v.ValueKind == JsonValueKind.Null ? null : v.GetString()).ToList();

        // Answers list the whole enumeration; requests list what the handler accepts (a nullable member also lists null).
        Assert.Equal(["New", "Working", "Converted", "Duplicate", "Bad", "Lost"], Values("LeadListItem", "status"));
        Assert.Equal(["Sales", "Service", "Parts", "Finance"], Values("LeadDetail", "type"));
        Assert.Equal(["Created", "Duplicate", "AlreadyProcessed"], Values("LeadManualLeadResponse", "outcome"));
        Assert.Equal(["Internet", "Phone", "WalkIn", "Referral", "Event", "Service", "Marketing", null], Values("LeadManualLeadRequest", "category"));
        Assert.Equal(["Low", "Normal", "High"], Values("TaskItem", "priority"));
        Assert.Equal(["Open", "Completed", "Cancelled"], Values("TaskItem", "status"));
        Assert.Equal(["Call", "Email", "Sms", "Note", "Visit", null], Values("ActivityRequest", "kind"));
        Assert.Equal(["Call", "Email", "Sms", "Note", "Visit", "TaskCompleted", null], Values("TimelineItem", "kind"));
        Assert.Equal(["Activity", "Message"], Values("TimelineItem", "type"));
        Assert.Equal(["Queued", "Sent", "Delivered", "Failed", "Received", "Sending", null], Values("TimelineItem", "deliveryStatus"));
        Assert.Equal(["Sms", "Email", null], Values("MessageSendRequest", "channel"));
        Assert.Equal(["Call", "Sms", "Email", null], Values("Customer360", "preferredContactMethod"));
        Assert.Equal(["Prospect", "Customer", "Lost"], Values("Customer360", "lifecycleStage"));
        Assert.Equal(["Written", "Verbal", "InboundInitiated"], Values("CustomerConsentView", "basis"));
        Assert.Equal(["Owner", "Driver", "Previous"], Values("CustomerVehicleView", "relationship"));
        Assert.Equal(["Quote", "Pending", "Contracted", "Booked", "Unwound"], Values("CustomerDealView", "status"));
        Assert.Equal(["Buyer", "CoBuyer", "Guarantor"], Values("CustomerDealView", "role"));
        Assert.Equal(["Open", "WorkInProgress", "WaitingParts", "Ready", "Closed", "Void"], Values("CustomerRepairOrderView", "status"));
        Assert.Equal(["Scheduled", "Confirmed", "Showed", "NoShow", "Cancelled"], Values("AppointmentItem", "status"));
        Assert.Equal(["New", "Contacted", "AppointmentSet", "Showed", "Demo", "WriteUp", "Sold", "Lost", null], Values("OpportunityStageRequest", "stage"));
        // CRM daily work Task 4: the look-ups.
        Assert.Equal(["Internet", "Phone", "WalkIn", "Referral", "Event", "Service", "Marketing"], Values("LeadSourceOption", "category"));
        Assert.Equal(["Sms", "Email"], Values("SendingTemplate", "channel"));
        // CRM daily work Task 6: My day.
        Assert.Equal(["Sales", "Service", "Parts", "Finance"], Values("MyDayLead", "type"));
        Assert.Equal(["Sms", "Email"], Values("MyDayReply", "channel"));
        // CRM showroom Task 3.
        Assert.Equal(["Available", "WithCustomer", "Away"], Values("UpQueueEntry", "status"));
        Assert.Equal(["Fresh", "BeBack", "Appointment"], Values("BoardVisit", "upType"));
        Assert.Equal(["Fresh", "BeBack", "Appointment", null], Values("ShowroomStartVisitRequest", "upType"));
        Assert.Equal(["up", "down", null], Values("ShowroomMoveRequest", "direction"));
        Assert.Equal(["next", "me", null], Values("ShowroomHandOverRequest", "to"));

        // Every string member of the customer page's vehicle, deal and repair-order rows that carries a fixed set lists it.
        foreach (var (schema, member) in new[]
                 {
                     ("CustomerVehicleView", "relationship"), ("CustomerDealView", "type"), ("CustomerDealView", "status"), ("CustomerDealView", "role"),
                     ("CustomerRepairOrderView", "status"),
                 })
            Assert.Equal("string", schemas.GetProperty(schema).GetProperty("properties").GetProperty(member).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Crm_dashboard_requires_its_rooftop_and_dates()
    {
        var (_, root) = await DocumentAsync();

        foreach (var name in new[] { "rooftopId", "from", "to" })
            Assert.True(Op(root, "getCrmDashboard").Parameter(name, "query") is { } parameter && Required(parameter), $"{name} is not required");
        Assert.False(Op(root, "listLeads").Parameter("rooftopId", "query") is { } optional && Required(optional));
    }

    /// <summary>
    /// CRM daily work Task 4: the look-ups that answer 400 without their store (and channel) say so, so the typed client requires them; the new
    /// list filters are optional ids.
    /// </summary>
    [Fact]
    public async Task Crm_lookups_require_their_store_and_lists_take_record_filters()
    {
        var (_, root) = await DocumentAsync();

        Assert.True(Op(root, "listAssignablePeople").Parameter("rooftopId", "query") is { } people && Required(people));
        Assert.True(Op(root, "getMyDay").Parameter("rooftopId", "query") is { } myDay && Required(myDay));
        foreach (var name in new[] { "rooftopId", "channel" })
            Assert.True(Op(root, "listSendingTemplates").Parameter(name, "query") is { } parameter && Required(parameter), $"{name} is not required");
        Assert.False(Op(root, "listLeadSources").Body.TryGetProperty("parameters", out var sourceParameters)
                     && sourceParameters.EnumerateArray().Any(p => p.GetProperty("in").GetString() == "query"));
        foreach (var (id, name) in new[] { ("listTasks", "customerId"), ("listTasks", "leadId"), ("listAppointments", "customerId") })
        {
            var parameter = Op(root, id).Parameter(name, "query");
            Assert.True(parameter is { } p && !Required(p) && p.GetProperty("schema").GetProperty("format").GetString() == "uuid", $"{id} {name}");
        }
    }

    [Fact]
    public async Task Update_customer_takes_an_open_object()
    {
        var (_, root) = await DocumentAsync();

        var body = Op(root, "updateCustomer").Body.GetProperty("requestBody");
        Assert.True(body.GetProperty("required").GetBoolean());
        AssertOpenObject(body.GetProperty("content").GetProperty("application/json").GetProperty("schema"), "updateCustomer");
    }

    /// <summary>
    /// CRM daily work Task 3: list and detail rows carry names, so the screens never read one per row. Each name is a required member: a
    /// string for a lead's source, a nullable string for every other (no person, no customer name, or a person not of the dealership).
    /// </summary>
    [Fact]
    public async Task Crm_rows_document_their_names()
    {
        var (_, root) = await DocumentAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        (string Schema, string Member, bool Nullable)[] names =
        [
            ("LeadListItem", "customerDisplayName", true), ("LeadListItem", "leadSourceName", false), ("LeadListItem", "assignedUserDisplayName", true),
            ("LeadDetail", "customerDisplayName", true), ("LeadDetail", "leadSourceName", false), ("LeadDetail", "assignedUserDisplayName", true),
            ("TaskItem", "customerDisplayName", true), ("TaskItem", "assignedUserDisplayName", true),
            ("AppointmentItem", "customerDisplayName", true), ("AppointmentItem", "userDisplayName", true),
            ("TimelineItem", "userDisplayName", true),
            ("CustomerLeadView", "assignedUserDisplayName", true), ("CustomerOpportunityView", "salespersonDisplayName", true),
        ];
        foreach (var (schemaId, member, nullable) in names)
        {
            var schema = schemas.GetProperty(schemaId);
            Assert.True(schema.GetProperty("properties").TryGetProperty(member, out var property), $"{schemaId}.{member} is not documented");
            Assert.Contains(member, schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
            var type = property.GetProperty("type");
            string[] types = type.ValueKind == JsonValueKind.Array ? [.. type.EnumerateArray().Select(t => t.GetString()!)] : [type.GetString()!];
            Assert.Equal(nullable ? ["null", "string"] : ["string"], types.Order(StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// CRM daily work Task 6: My day says which lists may be null and why (no store time zone; no lead.assign), and what a reply's lead is, so
    /// the screen can show a note rather than an empty list.
    /// </summary>
    [Fact]
    public async Task My_day_documents_what_may_be_null()
    {
        var (_, root) = await DocumentAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var myDay = schemas.GetProperty("MyDay");
        var properties = myDay.GetProperty("properties");
        Assert.Equal(["appointments", "newLeads", "tasks", "today", "unowned", "waiting"],
            myDay.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Order(StringComparer.Ordinal));
        bool Nullable(JsonElement p) =>
            (p.TryGetProperty("oneOf", out var oneOf) && oneOf.EnumerateArray().Any(o => o.TryGetProperty("type", out var t) && t.GetString() == "null"))
            || (p.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array && type.EnumerateArray().Any(t => t.GetString() == "null"));
        foreach (var member in new[] { "today", "tasks", "appointments", "unowned" })
            Assert.True(Nullable(properties.GetProperty(member)), $"MyDay.{member} is not nullable");
        foreach (var member in new[] { "newLeads", "waiting" })
            Assert.False(Nullable(properties.GetProperty(member)), $"MyDay.{member} is nullable");
        var description = myDay.GetProperty("description").GetString()!;
        foreach (var words in new[] { "no time zone", "lead.assign", "at most 10" })
            Assert.Contains(words, description, StringComparison.Ordinal);
        Assert.Contains("newest open lead", schemas.GetProperty("MyDayReply").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Equal(["items", "total"], schemas.GetProperty("MyDayListOfTaskItem").GetProperty("required").EnumerateArray()
            .Select(r => r.GetString()).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// CRM showroom Task 3: each refusal names its problem type (and what it means where <c>conflict</c> has several causes), the flags the
    /// screens decide on are always there, and the two answers that need a word of explanation have one.
    /// </summary>
    [Fact]
    public async Task Showroom_operations_document_their_refusals_and_flags()
    {
        var (_, root) = await DocumentAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");

        foreach (var (id, status, words) in new (string, string, string[])[]
                 {
                     ("joinUpQueue", "409", ["conflict", "already in"]), ("leaveUpQueue", "409", ["conflict", "not in"]),
                     ("stepAwayFromUpQueue", "409", ["conflict", "not in"]), ("returnToUpQueue", "409", ["conflict", "not in"]),
                     ("moveInUpQueue", "409", ["conflict", "passingUserId", "nothing changed"]), ("moveInUpQueue", "404", ["not-found", "member"]),
                     ("removeFromUpQueue", "404", ["not-found", "member"]), ("startShowroomVisit", "404", ["not-found"]),
                     ("startShowroomVisit", "409", ["no-salesperson-available", "customer-already-in-showroom", "conflict", "clientKey"]), ("endShowroomVisit", "409", ["visit-already-ended"]),
                     ("callShowroomVisitSalesperson", "409", ["visit-already-ended"]),
                     ("handOverShowroomVisit", "400", ["validation-failed", "antiforgery", "You cannot take customers at this store."]),
                     ("handOverShowroomVisit", "409", ["no-salesperson-available", "conflict", "expectedSalespersonId"]),
                     ("getShowroomBoard", "409", ["no-time-zone"]), ("getUpQueue", "503", ["service-unavailable"]),
                     ("getOpenShowroomVisits", "503", ["service-unavailable"]),
                 })
        {
            var description = Op(root, id).Responses.Single(r => r.Status == status).Response.GetProperty("description").GetString()!;
            foreach (var word in words)
                Assert.True(description.Contains(word, StringComparison.Ordinal), $"{id} {status} does not say '{word}': {description}");
        }

        foreach (var (schema, member) in new[] { ("UpQueueEntry", "canTakeCustomers"), ("OpenVisits", "more"), ("ShowroomStartVisitResponse", "customerCreated"),
                     ("ShowroomStartVisitResponse", "replayed"), ("ShowroomCallResponse", "called") })
        {
            Assert.Equal("boolean", schemas.GetProperty(schema).GetProperty("properties").GetProperty(member).GetProperty("type").GetString());
            Assert.Contains(member, schemas.GetProperty(schema).GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        }
        Assert.Contains("canTakeCustomers", schemas.GetProperty("UpQueueEntry").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("200 newest", schemas.GetProperty("OpenVisits").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.False(Op(root, "getShowroomBoard").Parameter("date", "query") is { } date && Required(date)); // default: today at the store
    }

    /// <summary>An object schema with no declared members that allows any member (the customer merge patch).</summary>
    private static void AssertOpenObject(JsonElement schema, string label)
    {
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.TryGetProperty("properties", out _), $"{label}: the open object declares members");
        Assert.True(schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object
                                                                                         && !additional.EnumerateObject().Any(),
            $"{label}: additionalProperties is not an unconstrained schema: {schema}");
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

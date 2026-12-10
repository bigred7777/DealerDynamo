using System.Net;
using System.Text.Json;
using DealerPlatform.Data.Crm;
using DealerPlatform.Testing;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>Staff console Task 12: <c>GET /ops/tenants/{id}/lead-sources</c>, the dealer's lead sources an operator can approve.</summary>
[Collection("platform")]
public sealed class OpsLeadSourceTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string NotFound = "https://dealer-platform/errors/not-found";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<Guid> TenantAsync(params (string Name, LeadSourceCategory Category, string? Provider, bool Deleted)[] sources)
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, "LeadSources " + Guid.NewGuid().ToString("N")[..10]);
        await using var db = TenantScope.Create(Sql, tenantId, connectionString: Sql.AdminConnectionString);
        foreach (var (name, category, provider, deleted) in sources)
            db.Add(new LeadSource { TenantId = tenantId, Name = name, Category = category, Provider = provider, IsDeleted = deleted });
        await db.SaveChangesAsync();
        return tenantId;
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string path, HttpStatusCode status, string? type = null, Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        var root = JsonDocument.Parse(body).RootElement.Clone();
        if (type is not null)
            Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    [Fact]
    public async Task Lists_the_dealers_live_lead_sources_by_name()
    {
        var tenantId = await TenantAsync(
            ("Zeta Autos Web", LeadSourceCategory.Internet, "Zeta Leads", false),
            ("Alpha Referrals", LeadSourceCategory.Referral, null, false),
            ("Retired Source", LeadSourceCategory.Marketing, "Old Vendor", true));
        var otherTenant = await TenantAsync(("Other Dealer Source", LeadSourceCategory.Phone, null, false));
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

        var list = await SendAsync(op.Client, $"/ops/tenants/{tenantId}/lead-sources", HttpStatusCode.OK);
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Alpha Referrals", "Zeta Autos Web"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(("Referral", JsonValueKind.Null), (items[0].GetProperty("category").GetString(), items[0].GetProperty("provider").ValueKind));
        Assert.Equal(("Internet", "Zeta Leads"), (items[1].GetProperty("category").GetString(), items[1].GetProperty("provider").GetString()));
        Assert.True(Guid.TryParse(items[0].GetProperty("id").GetString(), out _));
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.False(list.GetProperty("truncated").GetBoolean());

        // The other tenant sees only its own.
        var other = await SendAsync(op.Client, $"/ops/tenants/{otherTenant}/lead-sources", HttpStatusCode.OK);
        Assert.Equal(["Other Dealer Source"], other.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));

        // A tenant with none: an empty list.
        var empty = await TenantAsync();
        var none = await SendAsync(op.Client, $"/ops/tenants/{empty}/lead-sources", HttpStatusCode.OK);
        Assert.Empty(none.GetProperty("items").EnumerateArray());
        Assert.Equal(0, none.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Caps_the_list_and_says_so()
    {
        var sources = Enumerable.Range(0, 502).Select(i => ($"Source {i:D3}", LeadSourceCategory.Internet, (string?)null, false)).ToArray();
        var tenantId = await TenantAsync(sources);
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

        var list = await SendAsync(op.Client, $"/ops/tenants/{tenantId}/lead-sources", HttpStatusCode.OK);
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(500, items.Count);
        Assert.Equal("Source 000", items[0].GetProperty("name").GetString());
        Assert.Equal("Source 499", items[^1].GetProperty("name").GetString());
        Assert.Equal(502, list.GetProperty("total").GetInt32());
        Assert.True(list.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Unknown_tenant_impersonation_and_non_operators_are_refused()
    {
        var tenantId = await TenantAsync(("Alpha Referrals", LeadSourceCategory.Referral, null, false));
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

        await SendAsync(op.Client, $"/ops/tenants/{Guid.NewGuid()}/lead-sources", HttpStatusCode.NotFound, NotFound);
        await SendAsync(op.Client, $"/ops/tenants/{tenantId}/lead-sources", HttpStatusCode.Forbidden, Forbidden, impersonate: tenantId);
        var anonymous = await _api.NewClient().GetAsync($"/ops/tenants/{tenantId}/lead-sources");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var dealer = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        var refused = await dealer.Client.GetAsync($"/ops/tenants/{tenantId}/lead-sources");
        Assert.True(refused.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"got {(int)refused.StatusCode}");
    }
}

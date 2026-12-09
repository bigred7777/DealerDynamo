using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 5 Task 11 (ruling R11): the staff dealer list, <c>GET /ops/tenants?search=&amp;status=&amp;includeClosed=&amp;skip=&amp;take=</c> →
/// <c>{total, items}</c>. Search, status filter, the include-closed rule, ordering, paging and the total are done in one SQL query over
/// <c>platform.Tenant</c> on the platform login with no tenant in SESSION_CONTEXT. The per-channel figures of each row are covered in
/// <c>DealerPlatform.Crm.Tests/Api/OpsTenantSummaryTests.cs</c> (they need the Crm test helpers). The database is shared by the collection,
/// so every test searches for its own unique name prefix.
/// </summary>
[Collection("platform")]
public sealed class OpsTenantListTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static string Prefix() => "List" + Guid.NewGuid().ToString("N")[..10];

    private async Task<Guid> TenantAsync(string name, TenantStatus status = TenantStatus.Active)
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, name);
        if (status != TenantStatus.Active)
        {
            await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
            Assert.Equal(1, await Db.ExecAsync(admin, "UPDATE platform.Tenant SET Status = @s WHERE Id = @t", ("@s", status.ToString()), ("@t", tenantId)));
        }
        return tenantId;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<(int Total, List<JsonElement> Items)> ListAsync(Operator op, string query)
    {
        var page = await JsonAsync(await op.Client.GetAsync("/ops/tenants?" + query));
        return (page.GetProperty("total").GetInt32(), page.GetProperty("items").EnumerateArray().ToList());
    }

    private static List<Guid> Ids(IEnumerable<JsonElement> items) => items.Select(i => i.GetProperty("id").GetGuid()).ToList();

    [Fact]
    public async Task List_hides_closed_unless_asked()
    {
        var prefix = Prefix();
        var active = await TenantAsync(prefix + " Active");
        var suspended = await TenantAsync(prefix + " Suspended", TenantStatus.Suspended);
        var closed = await TenantAsync(prefix + " Closed", TenantStatus.Closed);
        var op = await OperatorAsync();

        var (total, items) = await ListAsync(op, $"search={prefix}");
        Assert.Equal(2, total);
        Assert.Equal([active, suspended], Ids(items)); // by name: "… Active" < "… Suspended"

        (total, items) = await ListAsync(op, $"search={prefix}&includeClosed=true");
        Assert.Equal(3, total);
        Assert.Equal([active, closed, suspended], Ids(items));

        (total, items) = await ListAsync(op, $"search={prefix}&status=Closed");
        Assert.Equal(1, total);
        Assert.Equal([closed], Ids(items));
        var row = Assert.Single(items);
        Assert.Equal("Closed", row.GetProperty("status").GetString());
        Assert.Equal(prefix + " Closed", row.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("trialEndsAt").ValueKind);
        Assert.Equal(JsonValueKind.String, row.GetProperty("createdAt").ValueKind);
    }

    [Fact]
    public async Task List_filters_by_status_and_search_and_pages()
    {
        var prefix = Prefix();
        // 7 tenants share the prefix; 3 of them are Trial and named "… Match …".
        var matches = new List<Guid>();
        for (var i = 0; i < 3; i++)
            matches.Add(await TenantAsync($"{prefix} Match {i}", TenantStatus.Trial));
        await TenantAsync($"{prefix} Match active");
        await TenantAsync($"{prefix} Other trial", TenantStatus.Trial);
        await TenantAsync($"{prefix} Other active");
        await TenantAsync($"{prefix} Match suspended", TenantStatus.Suspended);
        var op = await OperatorAsync();

        Assert.Equal(7, (await ListAsync(op, $"search={prefix}")).Total);

        var (total, items) = await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " Match")}&status=Trial");
        Assert.Equal(3, total);
        Assert.Equal(matches, Ids(items));
        Assert.All(items, i => Assert.Equal("Trial", i.GetProperty("status").GetString()));

        // Paging: take=2 returns 2 with the full total; skip=2 returns the rest; past the end, no items but still the total.
        (total, items) = await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " Match")}&status=Trial&take=2");
        Assert.Equal(3, total);
        Assert.Equal(matches.Take(2), Ids(items));
        (total, items) = await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " Match")}&status=Trial&take=2&skip=2");
        Assert.Equal(3, total);
        Assert.Equal(matches.Skip(2), Ids(items));
        (total, items) = await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " Match")}&status=Trial&skip=50");
        Assert.Equal(3, total);
        Assert.Empty(items);

        // The search is case-insensitive (the column's collation) and matches anywhere in the name.
        Assert.Equal(5, (await ListAsync(op, $"search={Uri.EscapeDataString(prefix.ToUpperInvariant() + " match")}")).Total);
        Assert.Equal(1, (await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " Match")}&status=Suspended")).Total);

        // take is clamped to 1..100 and skip to 0 or more; an unknown status is a validation error.
        Assert.Single((await ListAsync(op, $"search={prefix}&take=0")).Items);
        Assert.Equal(7, (await ListAsync(op, $"search={prefix}&take=1000")).Items.Count);
        Assert.Equal(7, (await ListAsync(op, $"search={prefix}&skip=-5")).Items.Count);
        var bad = await JsonAsync(await op.Client.GetAsync($"/ops/tenants?search={prefix}&status=Sleeping"), HttpStatusCode.BadRequest);
        Assert.Equal("https://dealer-platform/errors/validation-failed", bad.GetProperty("type").GetString());
        await JsonAsync(await op.Client.GetAsync($"/ops/tenants?search={new string('x', 101)}"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Search_treats_wildcards_literally()
    {
        var prefix = Prefix();
        var percent = await TenantAsync(prefix + " 100% Motors");
        var underscore = await TenantAsync(prefix + " A_B Motors");
        var bracket = await TenantAsync(prefix + " [X] Motors");
        await TenantAsync(prefix + " AxB Motors");
        await TenantAsync(prefix + " X Motors");
        var op = await OperatorAsync();

        Assert.Equal(5, (await ListAsync(op, $"search={prefix}")).Total);
        Assert.Equal([percent], Ids((await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " 100%")}")).Items));
        Assert.Equal([underscore], Ids((await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " A_B")}")).Items));
        Assert.Equal([bracket], Ids((await ListAsync(op, $"search={Uri.EscapeDataString(prefix + " [X]")}")).Items));
        // A quote in the search is data, not SQL.
        Assert.Equal(0, (await ListAsync(op, $"search={Uri.EscapeDataString(prefix + "' OR 1=1 --")}")).Total);
    }

    [Fact]
    public async Task Search_for_percent_matches_only_names_containing_percent()
    {
        var prefix = Prefix();
        var percent = await TenantAsync(prefix + " 50%");
        await TenantAsync(prefix + " fifty");
        var op = await OperatorAsync();

        // Every row returned for "%" contains a literal '%'; ours with it is there, ours without is not.
        var (_, items) = await ListAsync(op, "search=%25&take=100&includeClosed=true");
        Assert.All(items, i => Assert.Contains('%', i.GetProperty("name").GetString()!));
        Assert.Contains(percent, Ids(items));
    }

    [Fact]
    public async Task Detail_is_not_found_for_unknown_tenant_and_refuses_impersonation()
    {
        var prefix = Prefix();
        var t = await TenantAsync(prefix + " Detail");
        var op = await OperatorAsync();

        var detail = await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{t}"));
        Assert.Equal(t, detail.GetProperty("id").GetGuid());
        Assert.Single(detail.GetProperty("rooftops").EnumerateArray());
        await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{Guid.NewGuid()}"), HttpStatusCode.NotFound);
        await JsonAsync(await op.Client.GetAsync($"/ops/tenants/{Guid.NewGuid()}/usage"), HttpStatusCode.NotFound);

        foreach (var path in new[] { $"/ops/tenants/{t}", $"/ops/tenants/{t}/usage" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
            var refused = await JsonAsync(await op.Client.SendAsync(request), HttpStatusCode.Forbidden);
            Assert.Equal(Forbidden, refused.GetProperty("type").GetString());
        }

        // A tenant user cannot reach them.
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync($"/ops/tenants/{t}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync($"/ops/tenants/{t}/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync("/ops/tenants")).StatusCode);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Sales;
using DealerPlatform.Data.Service;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Api;

[Collection("platform")]
public sealed class CustomerApiTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ValidationFailed = "https://dealer-platform/errors/validation-failed";
    private const string PreconditionFailed = "https://dealer-platform/errors/precondition-failed";
    private const string PreconditionRequired = "https://dealer-platform/errors/precondition-required";
    private const string NotFound = "https://dealer-platform/errors/not-found";

    private static readonly string[] ReadWrite = ["customer.read", "customer.write", "lead.read", "deal.read", "ro.read"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(SignedInUser User, Guid TenantId, Guid RooftopA, Guid RooftopB)> UserAtAAsync(string[]? permissions = null)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions ?? ReadWrite, a);
        return (user, tenantId, a, b);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var root = await JsonAsync(response, status);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    private static async Task<Guid> CreateAsync(HttpClient client, object body)
    {
        var created = await JsonAsync(await client.PostAsJsonAsync("/api/customers", body), HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private static HttpRequestMessage Patch(Guid id, object body, string? etag)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/customers/{id}") { Content = JsonContent.Create(body) };
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        return request;
    }

    [Fact]
    public async Task Create_and_read_normalises_contact_points()
    {
        var (user, _, a, _) = await UserAtAAsync();
        var id = await CreateAsync(user.Client, new
        {
            type = "Individual", firstName = "Bob", lastName = "Builder",
            emails = new[] { new { address = " Bob@X.com ", label = "Home", isPrimary = true } },
            phones = new[] { new { number = "(555) 123-4567", label = "Mobile", isPrimary = true }, new { number = "555 765 4321", label = "Work", isPrimary = false } },
            primaryRooftopId = a,
        });

        var response = await user.Client.GetAsync($"/api/customers/{id}");
        var view = await JsonAsync(response, HttpStatusCode.OK);
        Assert.Equal("Bob", view.GetProperty("firstName").GetString());
        Assert.Equal("Individual", view.GetProperty("type").GetString());
        Assert.False(view.GetProperty("possibleDuplicate").GetBoolean());
        Assert.Equal(a, view.GetProperty("primaryRooftopId").GetGuid());
        var email = Assert.Single(view.GetProperty("emails").EnumerateArray());
        Assert.Equal("bob@x.com", email.GetProperty("address").GetString());
        Assert.True(email.GetProperty("isPrimary").GetBoolean());
        Assert.Equal(["+15551234567", "+15557654321"], view.GetProperty("phones").EnumerateArray().Select(p => p.GetProperty("number").GetString()).Order());
        Assert.NotNull(response.Headers.ETag);
    }

    [Fact]
    public async Task Create_with_invalid_contact_points_lists_fields()
    {
        var (user, _, _, b) = await UserAtAAsync();
        var response = await user.Client.PostAsJsonAsync("/api/customers", new
        {
            type = "Individual", lastName = "Nobody",
            emails = new[] { new { address = "ok@x.com", label = "Home", isPrimary = true }, new { address = "not-an-email", label = "Home", isPrimary = false } },
            phones = new[] { new { number = "123", label = "Mobile", isPrimary = false } },
        });
        var problem = await ProblemAsync(response, HttpStatusCode.BadRequest, ValidationFailed);
        var fields = problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order().ToList();
        Assert.Equal(["emails[1].address", "phones[0].number"], fields);
        // The submitted values are never echoed back.
        Assert.DoesNotContain("not-an-email", await response.Content.ReadAsStringAsync());

        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/customers", new { type = "Spaceship", lastName = "X" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/customers", new { type = "Business" }), HttpStatusCode.BadRequest, ValidationFailed);

        // A primary rooftop outside the user's scope is 404, as if it did not exist.
        await ProblemAsync(await user.Client.PostAsJsonAsync("/api/customers", new { type = "Individual", lastName = "Elsewhere", primaryRooftopId = b }),
            HttpStatusCode.NotFound, NotFound);
    }

    [Fact]
    public async Task Customer_360_hides_other_rooftops_leads()
    {
        var (user, tenantId, a, b) = await UserAtAAsync();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Dana", "Scully", emails: ["dana@x.com"]);

        Guid leadA, leadB, oppA, roA, dealA, vehicleId;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var source = new LeadSource { TenantId = tenantId, Name = "Web", Category = LeadSourceCategory.Internet };
            db.Add(source);
            var la = new Lead { TenantId = tenantId, RooftopId = a, CustomerId = customerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New, ReceivedAt = DateTime.UtcNow };
            var lb = new Lead { TenantId = tenantId, RooftopId = b, CustomerId = customerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New, ReceivedAt = DateTime.UtcNow };
            db.AddRange(la, lb);
            var oa = new Opportunity { TenantId = tenantId, RooftopId = a, CustomerId = customerId, LeadId = la.Id, Stage = OpportunityStage.New };
            var ob = new Opportunity { TenantId = tenantId, RooftopId = b, CustomerId = customerId, LeadId = lb.Id, Stage = OpportunityStage.New };
            db.AddRange(oa, ob);
            db.Add(new Activity { TenantId = tenantId, CustomerId = customerId, Kind = ActivityKind.Note, Body = "customer note", OccurredAt = DateTime.UtcNow });
            db.Add(new Activity { TenantId = tenantId, CustomerId = customerId, LeadId = la.Id, Kind = ActivityKind.Note, Body = "note on A", OccurredAt = DateTime.UtcNow });
            db.Add(new Activity { TenantId = tenantId, CustomerId = customerId, LeadId = lb.Id, Kind = ActivityKind.Note, Body = "secret note on B", OccurredAt = DateTime.UtcNow });
            db.Add(new Activity { TenantId = tenantId, CustomerId = customerId, OpportunityId = ob.Id, Kind = ActivityKind.Call, Body = "secret call on B", OccurredAt = DateTime.UtcNow });

            var vehicle = new Vehicle { TenantId = tenantId, Vin = "1HGCM82633A" + Random.Shared.Next(100000, 999999), Year = 2020, Make = "Honda", Model = "Accord" };
            db.Add(vehicle);
            db.Add(new CustomerVehicle { TenantId = tenantId, CustomerId = customerId, VehicleId = vehicle.Id, Relationship = VehicleRelationship.Owner });
            var ra = new RepairOrder { TenantId = tenantId, RooftopId = a, RONumber = "RA-1", CustomerId = customerId, VehicleId = vehicle.Id, OpenedAt = DateTime.UtcNow, Status = RoStatus.Open };
            var rb = new RepairOrder { TenantId = tenantId, RooftopId = b, RONumber = "RB-1", CustomerId = customerId, VehicleId = vehicle.Id, OpenedAt = DateTime.UtcNow, Status = RoStatus.Open };
            db.AddRange(ra, rb);
            var da = new Deal { TenantId = tenantId, RooftopId = a, DealNumber = "DA-1", Type = DealType.Retail, Status = DealStatus.Quote };
            var dbb = new Deal { TenantId = tenantId, RooftopId = b, DealNumber = "DB-1", Type = DealType.Retail, Status = DealStatus.Quote };
            db.AddRange(da, dbb);
            db.Add(new DealBuyer { TenantId = tenantId, RooftopId = a, DealId = da.Id, CustomerId = customerId, Role = BuyerRole.Buyer });
            db.Add(new DealBuyer { TenantId = tenantId, RooftopId = b, DealId = dbb.Id, CustomerId = customerId, Role = BuyerRole.Buyer });
            await db.SaveChangesAsync();
            (leadA, leadB, oppA, roA, dealA, vehicleId) = (la.Id, lb.Id, oa.Id, ra.Id, da.Id, vehicle.Id);
        }

        var response = await user.Client.GetAsync($"/api/customers/{customerId}");
        var body = await response.Content.ReadAsStringAsync();
        var view = await JsonAsync(response, HttpStatusCode.OK);

        Assert.Equal([leadA], view.GetProperty("leads").EnumerateArray().Select(l => l.GetProperty("id").GetGuid()));
        Assert.Equal([oppA], view.GetProperty("opportunities").EnumerateArray().Select(o => o.GetProperty("id").GetGuid()));
        Assert.Equal([roA], view.GetProperty("repairOrders").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal([dealA], view.GetProperty("deals").EnumerateArray().Select(d => d.GetProperty("id").GetGuid()));
        Assert.Equal([vehicleId], view.GetProperty("vehicles").EnumerateArray().Select(v => v.GetProperty("vehicleId").GetGuid()));
        Assert.Equal(["customer note", "note on A"], view.GetProperty("activities").EnumerateArray().Select(x => x.GetProperty("body").GetString()).Order());
        Assert.DoesNotContain(leadB.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(b.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// CRM daily work Task 10 review (I2): the customer page carries the last four of the SSN and every phone and address, so the browser
    /// must never store it (as the sensitive read already says); the ETag is still sent for the next change.
    /// </summary>
    [Fact]
    public async Task Customer360_tells_the_browser_never_to_store_it()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample", emails: ["jordan.sample@example.com"]);

        var response = await user.Client.GetAsync($"/api/customers/{customerId}");

        await JsonAsync(response, HttpStatusCode.OK);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
        Assert.NotNull(response.Headers.ETag);
    }

    /// <summary>CRM daily work Task 1 (design 6.10): the customer page's vehicles, deals and repair orders send their enumerations as names, like every other CRM answer.</summary>
    [Fact]
    public async Task Customer360_sends_vehicle_deal_and_repair_order_enums_as_names()
    {
        var (user, tenantId, a, _) = await UserAtAAsync();
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Jordan", "Sample", emails: ["jordan.sample@example.com"]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var vehicle = new Vehicle { TenantId = tenantId, Vin = "1HGCM82633A" + Random.Shared.Next(100000, 999999), Year = 2021, Make = "Honda", Model = "Civic" };
            db.Add(vehicle);
            db.Add(new CustomerVehicle { TenantId = tenantId, CustomerId = customerId, VehicleId = vehicle.Id, Relationship = VehicleRelationship.Owner });
            db.Add(new RepairOrder { TenantId = tenantId, RooftopId = a, RONumber = "RO-1", CustomerId = customerId, VehicleId = vehicle.Id, OpenedAt = DateTime.UtcNow, Status = RoStatus.WaitingParts });
            var deal = new Deal { TenantId = tenantId, RooftopId = a, DealNumber = "D-1", Type = DealType.Lease, Status = DealStatus.Contracted };
            db.Add(deal);
            db.Add(new DealBuyer { TenantId = tenantId, RooftopId = a, DealId = deal.Id, CustomerId = customerId, Role = BuyerRole.CoBuyer });
            await db.SaveChangesAsync();
        }

        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}"), HttpStatusCode.OK);

        static string? Name(JsonElement row, string member)
        {
            var value = row.GetProperty(member);
            Assert.True(value.ValueKind == JsonValueKind.String, $"{member} is sent as {value.ValueKind}");
            return value.GetString();
        }
        var vehicleRow = Assert.Single(view.GetProperty("vehicles").EnumerateArray());
        Assert.Equal("Owner", Name(vehicleRow, "relationship"));
        var dealRow = Assert.Single(view.GetProperty("deals").EnumerateArray());
        Assert.Equal("Lease", Name(dealRow, "type"));
        Assert.Equal("Contracted", Name(dealRow, "status"));
        Assert.Equal("CoBuyer", Name(dealRow, "role"));
        var repairOrder = Assert.Single(view.GetProperty("repairOrders").EnumerateArray());
        Assert.Equal("WaitingParts", Name(repairOrder, "status"));
    }

    [Fact]
    public async Task Customer_360_sections_follow_their_own_permissions()
    {
        // customer.read alone: the profile, but no leads, deals or repair orders anywhere.
        var (user, tenantId, a, _) = await UserAtAAsync(["customer.read"]);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Fox", "Mulder");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var source = new LeadSource { TenantId = tenantId, Name = "Phone", Category = LeadSourceCategory.Phone };
            db.Add(source);
            db.Add(new Lead { TenantId = tenantId, RooftopId = a, CustomerId = customerId, LeadSourceId = source.Id, Type = LeadType.Sales, Status = LeadStatus.New, ReceivedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{customerId}"), HttpStatusCode.OK);
        Assert.Empty(view.GetProperty("leads").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await user.Client.GetAsync($"/api/customers/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Consents_are_append_only()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var id = await CreateAsync(user.Client, new
        {
            type = "Individual", lastName = "Consent",
            emails = new[] { new { address = "c@x.com", label = "Home", isPrimary = true } },
            phones = new[] { new { number = "555-111-2222", label = "Mobile", isPrimary = true } },
        });

        var optIn = await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Sms", contactPoint = "(555) 111-2222", status = "OptIn", source = "web-form", evidenceRef = "form:1" }), HttpStatusCode.Created);
        var consentId = optIn.GetProperty("id").GetGuid();
        _api.Time.Advance(TimeSpan.FromSeconds(5));
        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Sms", contactPoint = "+15551112222", status = "OptOut", source = "sms-keyword", evidenceRef = (string?)null }), HttpStatusCode.Created);
        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Email", contactPoint = " C@X.com", status = "OptIn", source = "web-form", evidenceRef = (string?)null }), HttpStatusCode.Created);

        // The 360 shows the latest consent per channel on each contact point.
        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
        var phone = Assert.Single(view.GetProperty("phones").EnumerateArray());
        var sms = Assert.Single(phone.GetProperty("consents").EnumerateArray());
        Assert.Equal("Sms", sms.GetProperty("channel").GetString());
        Assert.Equal("OptOut", sms.GetProperty("status").GetString());
        var email = Assert.Single(view.GetProperty("emails").EnumerateArray());
        Assert.Equal("OptIn", Assert.Single(email.GetProperty("consents").EnumerateArray()).GetProperty("status").GetString());

        // No update or delete route.
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            var response = await user.Client.SendAsync(new HttpRequestMessage(method, $"/api/customers/{id}/consents/{consentId}") { Content = JsonContent.Create(new { status = "OptIn" }) });
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{method}: {(int)response.StatusCode}");
        }

        // And the database refuses dp_app any UPDATE or DELETE.
        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        var update = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE crm.ContactConsent SET Status = N'OptIn' WHERE Id = @id", ("@id", consentId)));
        Assert.True(Db.IsPermissionDenied(update), update.Message);
        var delete = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "DELETE crm.ContactConsent WHERE Id = @id", ("@id", consentId)));
        Assert.True(Db.IsPermissionDenied(delete), delete.Message);
        Assert.Equal(3, await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM crm.ContactConsent"));
    }

    [Fact]
    public async Task Staff_recorded_consent_is_verbal_and_a_caller_cannot_set_the_basis_or_source()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var id = await CreateAsync(user.Client, new { type = "Individual", lastName = "Basis", phones = new[] { new { number = "555-333-4444", label = "Mobile", isPrimary = true } } });

        // The caller claims Written and a source of its own choosing: both are ignored.
        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Sms", contactPoint = "+15553334444", status = "OptIn", source = "web-form", basis = "Written", consentBasis = "Written" }), HttpStatusCode.Created);

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var row = await db.Set<ContactConsent>().AsNoTracking().SingleAsync(c => c.CustomerId == id);
            Assert.Equal(ConsentBasis.Verbal, row.Basis);
            Assert.Equal($"staff:{user.UserId:N}", row.Source);
        }

        // An opt-out is recorded by staff as Verbal too; the 360 shows the latest consent's basis.
        _api.Time.Advance(TimeSpan.FromSeconds(5));
        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Sms", contactPoint = "+15553334444", status = "OptOut" }), HttpStatusCode.Created);
        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
        var consent = Assert.Single(Assert.Single(view.GetProperty("phones").EnumerateArray()).GetProperty("consents").EnumerateArray());
        Assert.Equal("OptOut", consent.GetProperty("status").GetString());
        Assert.Equal("Verbal", consent.GetProperty("basis").GetString());
    }

    [Fact]
    public async Task Consent_needs_a_contact_point_of_the_customer()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var other = await CrmTestData.CustomerAsync(Sql, tenantId, "Other", "Person", emails: ["other@x.com"]);
        var id = await CreateAsync(user.Client, new { type = "Individual", lastName = "Mine", emails = new[] { new { address = "mine@x.com", label = "Home", isPrimary = true } } });

        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Email", contactPoint = "other@x.com", status = "OptIn", source = "web" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Sms", contactPoint = "mine@x.com", status = "OptIn", source = "web" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Email", contactPoint = "mine@x.com", status = "Maybe", source = "web" }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/customers/{other}/consents",
            new { channel = "Email", contactPoint = "mine@x.com", status = "OptIn", source = "web" }), HttpStatusCode.BadRequest, ValidationFailed);
        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Email", contactPoint = "MINE@x.com", status = "OptIn", source = "web" }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task Stale_if_match_returns_412()
    {
        var (user, _, _, _) = await UserAtAAsync();
        var id = await CreateAsync(user.Client, new { type = "Individual", firstName = "Old", lastName = "Name" });

        var first = await user.Client.GetAsync($"/api/customers/{id}");
        await JsonAsync(first, HttpStatusCode.OK);
        var etag = first.Headers.ETag!.Tag;
        Assert.Matches("^\"[A-Za-z0-9+/=]+\"$", etag);

        var ok = await user.Client.SendAsync(Patch(id, new { firstName = "New", possibleDuplicate = false }, etag));
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        Assert.NotEqual(etag, ok.Headers.ETag!.Tag);

        // The ETag the client still holds is stale now.
        await ProblemAsync(await user.Client.SendAsync(Patch(id, new { firstName = "Lost update" }, etag)), HttpStatusCode.PreconditionFailed, PreconditionFailed);
        await ProblemAsync(await user.Client.SendAsync(Patch(id, new { firstName = "No header" }, null)), HttpStatusCode.PreconditionRequired, PreconditionRequired);
        await ProblemAsync(await user.Client.SendAsync(Patch(id, new { firstName = "Garbage" }, "\"not base64!\"")), HttpStatusCode.PreconditionFailed, PreconditionFailed);

        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
        Assert.Equal("New", view.GetProperty("firstName").GetString());
        Assert.Equal("Name", view.GetProperty("lastName").GetString());

        // Merge-patch: an explicit null clears an optional field; a required one cannot be cleared.
        var current = (await user.Client.GetAsync($"/api/customers/{id}")).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.SendAsync(Patch(id, new { firstName = (string?)null }, current))).StatusCode);
        current = (await user.Client.GetAsync($"/api/customers/{id}")).Headers.ETag!.Tag;
        await ProblemAsync(await user.Client.SendAsync(Patch(id, new { lastName = (string?)null }, current)), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.SendAsync(Patch(Guid.NewGuid(), new { firstName = "X" }, current)), HttpStatusCode.NotFound, NotFound);
    }

    [Fact]
    public async Task Search_matches_normalised_email_phone_and_name_prefix_with_paging()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var bob = await CrmTestData.CustomerAsync(Sql, tenantId, "Bob", "Zimmerman", emails: ["bob@x.com"], phones: ["+15551234567"]);
        var bea = await CrmTestData.CustomerAsync(Sql, tenantId, "Bea", "Zimmer", emails: ["bea@x.com"]);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new Customer { TenantId = tenantId, Type = CustomerType.Business, CompanyName = "Zimco Fleet" });
            db.Add(new Customer { TenantId = tenantId, Type = CustomerType.Individual, LastName = "100%_Literal" });
            await db.SaveChangesAsync();
        }

        async Task<JsonElement> SearchAsync(string query) =>
            await JsonAsync(await user.Client.GetAsync("/api/customers" + query), HttpStatusCode.OK);
        static List<Guid> Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];

        Assert.Equal([bob], Ids(await SearchAsync("?q=" + Uri.EscapeDataString(" BOB@x.com"))));
        Assert.Equal([bob], Ids(await SearchAsync("?q=" + Uri.EscapeDataString("(555) 123-4567"))));
        Assert.Empty(Ids(await SearchAsync("?q=bo"))); // a first name is not searched

        var prefix = await SearchAsync("?q=zim&pageSize=2&page=1");
        Assert.Equal(3, prefix.GetProperty("total").GetInt32());
        Assert.Equal(2, prefix.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, prefix.GetProperty("page").GetInt32());
        Assert.Equal(2, Ids(prefix).Count);
        var second = await SearchAsync("?q=zim&pageSize=2&page=2");
        Assert.Single(Ids(second));
        Assert.Empty(Ids(prefix).Intersect(Ids(second)));
        Assert.Contains(bea, Ids(prefix).Concat(Ids(second)));

        // LIKE wildcards in q are literal.
        Assert.Single(Ids(await SearchAsync("?q=" + Uri.EscapeDataString("100%_"))));
        Assert.Empty(Ids(await SearchAsync("?q=" + Uri.EscapeDataString("%%"))));

        var all = await SearchAsync("");
        Assert.Equal(4, all.GetProperty("total").GetInt32());
        Assert.Equal(25, all.GetProperty("pageSize").GetInt32());

        await ProblemAsync(await user.Client.GetAsync("/api/customers?q=z"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync("/api/customers?pageSize=101"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.GetAsync("/api/customers?page=0"), HttpStatusCode.BadRequest, ValidationFailed);
    }

    [Fact]
    public async Task Contact_points_are_added_and_soft_deleted()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var id = await CreateAsync(user.Client, new { type = "Individual", lastName = "Points", emails = new[] { new { address = "one@x.com", label = "Home", isPrimary = true } } });

        var email = await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/emails", new { address = "Two@X.com", label = "Work", isPrimary = true }), HttpStatusCode.Created);
        var emailId = email.GetProperty("id").GetGuid();
        var phone = await JsonAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/phones", new { number = "555 333 4444", label = "Mobile", isPrimary = false }), HttpStatusCode.Created);
        var phoneId = phone.GetProperty("id").GetGuid();
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/phones", new { number = "12", label = "Mobile", isPrimary = false }), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await user.Client.PostAsJsonAsync($"/api/customers/{id}/emails", new { address = "ONE@x.com", label = "Home", isPrimary = false }), HttpStatusCode.Conflict, "https://dealer-platform/errors/conflict");

        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
        var emails = view.GetProperty("emails").EnumerateArray().ToList();
        Assert.Equal(2, emails.Count);
        // One primary per kind: the new primary demoted the old one.
        Assert.Equal(["two@x.com"], emails.Where(e => e.GetProperty("isPrimary").GetBoolean()).Select(e => e.GetProperty("address").GetString()));

        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.DeleteAsync($"/api/customers/{id}/emails/{emailId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.DeleteAsync($"/api/customers/{id}/phones/{phoneId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.Client.DeleteAsync($"/api/customers/{id}/phones/{phoneId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.Client.DeleteAsync($"/api/customers/{Guid.NewGuid()}/emails/{emailId}")).StatusCode);

        view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
        Assert.Equal(["one@x.com"], view.GetProperty("emails").EnumerateArray().Select(e => e.GetProperty("address").GetString()));
        Assert.Empty(view.GetProperty("phones").EnumerateArray());

        // Soft delete: the rows are still there, flagged.
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        Assert.Equal(true, await Db.ScalarAsync(conn, "SELECT IsDeleted FROM crm.CustomerEmail WHERE Id = @id", ("@id", emailId)));
        Assert.Equal(true, await Db.ScalarAsync(conn, "SELECT IsDeleted FROM crm.CustomerPhone WHERE Id = @id", ("@id", phoneId)));
    }

    [Fact]
    public async Task Concurrent_adds_of_same_email_yield_one_row()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var id = await CreateAsync(user.Client, new { type = "Individual", lastName = "Race" });

        // The same address, differently formatted, posted at once: one 201, every other request 409, one row.
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            user.Client.PostAsJsonAsync($"/api/customers/{id}/emails", new { address = i % 2 == 0 ? "race@x.com" : " RACE@X.com ", label = "Home", isPrimary = false })));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        foreach (var conflict in responses.Where(r => r.StatusCode != HttpStatusCode.Created))
            await ProblemAsync(conflict, HttpStatusCode.Conflict, "https://dealer-platform/errors/conflict");

        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        Assert.Equal(1, await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM crm.CustomerEmail WHERE CustomerId = @c AND IsDeleted = 0", ("@c", id)));
    }

    [Fact]
    public async Task Only_one_primary_per_customer()
    {
        var (user, tenantId, _, _) = await UserAtAAsync();
        var id = await CreateAsync(user.Client, new
        {
            type = "Individual", lastName = "Primary",
            emails = new[] { new { address = "p1@x.com", label = "Home", isPrimary = true } },
            phones = new[] { new { number = "555-010-2030", label = "Mobile", isPrimary = true } },
        });

        // The database refuses a second primary (and a second live copy of an address) whoever writes it.
        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId))
        {
            foreach (var sql in new[]
                     {
                         "INSERT crm.CustomerEmail (Id, TenantId, CustomerId, Label, IsPrimary, Address, IsDeleted, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @c, N'Home', 1, N'p2@x.com', 0, SYSUTCDATETIME(), SYSUTCDATETIME())",
                         "INSERT crm.CustomerPhone (Id, TenantId, CustomerId, Label, IsPrimary, Number, IsDeleted, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @c, N'Home', 1, N'+15550102031', 0, SYSUTCDATETIME(), SYSUTCDATETIME())",
                         "INSERT crm.CustomerEmail (Id, TenantId, CustomerId, Label, IsPrimary, Address, IsDeleted, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @c, N'Home', 0, N'p1@x.com', 0, SYSUTCDATETIME(), SYSUTCDATETIME())",
                     })
            {
                var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, sql, ("@t", tenantId), ("@c", id)));
                Assert.True(e.Number is 2601 or 2627, e.Message);
            }

            // A soft-deleted copy does not count.
            await Db.ExecAsync(conn, "INSERT crm.CustomerEmail (Id, TenantId, CustomerId, Label, IsPrimary, Address, IsDeleted, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @c, N'Home', 1, N'p1@x.com', 1, SYSUTCDATETIME(), SYSUTCDATETIME())",
                ("@t", tenantId), ("@c", id));
        }

        // Through the API: new primaries demote the old one, also when several arrive at once.
        Assert.Equal(HttpStatusCode.Created, (await user.Client.PostAsJsonAsync($"/api/customers/{id}/emails", new { address = "p2@x.com", label = "Work", isPrimary = true })).StatusCode);
        var racing = await Task.WhenAll(Enumerable.Range(3, 4).Select(i =>
            user.Client.PostAsJsonAsync($"/api/customers/{id}/phones", new { number = $"555-010-20{i}0", label = "Mobile", isPrimary = true })));
        Assert.All(racing, r => Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict, r.StatusCode.ToString()));

        var view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
        Assert.Equal(["p2@x.com"], view.GetProperty("emails").EnumerateArray().Where(e => e.GetProperty("isPrimary").GetBoolean()).Select(e => e.GetProperty("address").GetString()));
        Assert.Single(view.GetProperty("phones").EnumerateArray(), p => p.GetProperty("isPrimary").GetBoolean());

        // Deleting the primary promotes another one, never leaving two.
        var primaryEmail = view.GetProperty("emails").EnumerateArray().Single(e => e.GetProperty("isPrimary").GetBoolean()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.DeleteAsync($"/api/customers/{id}/emails/{primaryEmail}")).StatusCode);
        view = await JsonAsync(await user.Client.GetAsync($"/api/customers/{id}"), HttpStatusCode.OK);
        Assert.Equal(["p1@x.com"], view.GetProperty("emails").EnumerateArray().Where(e => e.GetProperty("isPrimary").GetBoolean()).Select(e => e.GetProperty("address").GetString()));
    }

    [Fact]
    public async Task Writes_need_customer_write()
    {
        var (user, tenantId, _, _) = await UserAtAAsync(["customer.read"]);
        var id = await CrmTestData.CustomerAsync(Sql, tenantId, "Read", "Only", emails: ["ro@x.com"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.PostAsJsonAsync("/api/customers", new { type = "Individual", lastName = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.PostAsJsonAsync($"/api/customers/{id}/emails", new { address = "a@x.com", label = "Home", isPrimary = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.PostAsJsonAsync($"/api/customers/{id}/consents",
            new { channel = "Email", contactPoint = "ro@x.com", status = "OptIn", source = "web" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.SendAsync(Patch(id, new { firstName = "X" }, "\"AAAAAAAAAAA=\""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync($"/api/customers/{id}")).StatusCode);
    }

    [Fact]
    public async Task Customers_of_another_tenant_are_not_found()
    {
        var (user, _, _, _) = await UserAtAAsync();
        var (otherTenant, _, _) = await CrmTestData.TenantAsync(Sql);
        var foreign = await CrmTestData.CustomerAsync(Sql, otherTenant, "Far", "Away", emails: ["far@x.com"]);
        Assert.Equal(HttpStatusCode.NotFound, (await user.Client.GetAsync($"/api/customers/{foreign}")).StatusCode);
        Assert.Empty((await JsonAsync(await user.Client.GetAsync("/api/customers?q=far@x.com"), HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
    }
}

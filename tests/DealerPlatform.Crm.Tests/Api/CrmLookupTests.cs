using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Endpoints.Crm;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// CRM daily work Task 4 (design 6.4, 6.5, 6.8, 6.9): the people a lead at a store can be assigned to, the lead sources, the templates usable
/// for sending at a store and channel, and the list filters (tasks by customer or lead, appointments by customer, leads by "unassigned"). A
/// store outside the caller's stores is 404, never 403, and no filter widens what a caller sees. Made-up people, example.com addresses.
/// </summary>
[Collection("platform")]
public sealed class CrmLookupTests : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string Unavailable = "Name unavailable";
    private static readonly string[] Salesperson = ["lead.read", "lead.write", "customer.read"];
    private static readonly string[] LeadWriter = ["lead.read", "lead.write"];
    private static readonly string[] Manager = ["lead.read", "lead.write", "lead.assign", "customer.read"];

    private readonly PlatformFixture _platform;
    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private readonly CountingNames _names = new();
    private readonly ApiFactory _api;

    public CrmLookupTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IKeyEncryptionKeyProvider>(_kek);
                services.AddSingleton<ICrmPeopleNames>(sp => _names.Wrap(
                    new CrmPeopleNames(sp.GetRequiredService<PeopleDirectory>(), sp.GetRequiredService<ILogger<CrmPeopleNames>>())));
            },
        };
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---- People a lead can be assigned to ----

    [Fact]
    public async Task Assignable_people_are_the_store_s_active_lead_writers_by_name()
    {
        var s = await PeopleAsync("Assignable");

        var atA = await PeopleListAsync(s.Riley.Client, s.A);
        // Invariant order ignoring case ("avery" before "Casey"); Jordan holds lead.write through two roles and is listed once.
        Assert.Equal(["avery Sample", "Casey Placeholder", "Jordan Example", "Riley Example"], atA.Select(p => p.Name));
        Assert.Equal([s.Avery, s.Casey, s.Jordan, s.Riley.UserId], atA.Select(p => p.Id));
        // Deactivated, invited, lead.read only, customer.read only and another store's writer are absent.
        foreach (var absent in new[] { s.Dana, s.Robin, s.Quinn, s.Taylor, s.Morgan })
            Assert.DoesNotContain(absent, atA.Select(p => p.Id));

        // Store B, where the caller reads leads but does not write them: B's writers only.
        Assert.Equal([(s.Morgan, "Morgan Sample")], await PeopleListAsync(s.Riley.Client, s.B));

        // Names only: no address in the answer.
        var raw = await GetTextAsync(s.Riley.Client, $"/api/crm/assignable-people?rooftopId={s.A}");
        foreach (var row in JsonDocument.Parse(raw).RootElement.EnumerateArray())
            Assert.Equal(["displayName", "userId"], row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        foreach (var (_, email, _) in s.People)
            Assert.DoesNotContain(email, raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Assignable_people_are_exactly_who_lead_assign_accepts()
    {
        var s = await PeopleAsync("AssignableRule");
        // Task 4 review m3: the assign operation itself, over HTTP. A manager assigns at both stores.
        var manager = await SignInAsync(s.TenantId, "Avery Example", Manager, s.A);
        await CrmTestData.GrantAsync(Sql, s.TenantId, manager.UserId, Manager, s.B);
        Guid source;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            source = AddSource(db, s.TenantId, "Website", LeadSourceCategory.Internet, false);
            await db.SaveChangesAsync();
        }

        foreach (var store in new[] { s.A, s.B })
        {
            var label = store == s.A ? "A" : "B";
            var listed = (await PeopleListAsync(s.Riley.Client, store)).Select(p => p.Id).ToHashSet();
            Guid lead;
            await using (var db = TenantScope.Create(Sql, s.TenantId))
            {
                foreach (var (id, _, name) in s.People)
                    Assert.True(listed.Contains(id) == await LeadRouter.IsEligibleAsync(db, id, store, default), $"{name} at {label}");
                var customer = AddCustomer(db, s.TenantId, "Jordan", "Sample");
                lead = AddLead(db, s.TenantId, store, customer, source, null, null, LeadStatus.New, DateTime.UtcNow.AddHours(-1));
                await db.SaveChangesAsync();
            }

            Assert.NotEmpty(listed);
            foreach (var (id, _, name) in s.People)
            {
                var etag = await LeadETagAsync(manager.Client, lead);
                var response = await manager.Client.SendAsync(AssignRequest(lead, id, etag));
                var body = await response.Content.ReadAsStringAsync();
                if (listed.Contains(id))
                    Assert.True(response.StatusCode == HttpStatusCode.OK, $"{name} at {label}: {(int)response.StatusCode} {body}");
                else
                    Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{name} at {label}: {(int)response.StatusCode} {body}");
            }
        }
    }

    [Fact]
    public async Task Staff_viewing_as_the_dealership_get_people_and_sources_but_not_templates()
    {
        // Task 4 review m2: "view as" holds every read permission and no lead.write.
        var s = await PeopleAsync("LookupsViewAs");
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            AddSource(db, s.TenantId, "Website", LeadSourceCategory.Internet, false);
            AddTemplate(db, s.TenantId, null, ContactChannel.Sms, "Appointment follow-up", null, "Thanks for visiting today.");
            await db.SaveChangesAsync();
        }

        var own = await PeopleListAsync(s.Riley.Client, s.A);
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

        var people = await ViewAsAsync(op.Client, s.TenantId, $"/api/crm/assignable-people?rooftopId={s.A}");
        Assert.Equal(HttpStatusCode.OK, people.Status);
        var rows = JsonDocument.Parse(people.Body).RootElement.EnumerateArray().ToList();
        Assert.Equal(own, rows.Select(p => (p.GetProperty("userId").GetGuid(), p.GetProperty("displayName").GetString()!)));
        Assert.All(rows, r => Assert.Equal(["displayName", "userId"], r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        foreach (var (_, email, _) in s.People)
            Assert.DoesNotContain(email, people.Body, StringComparison.OrdinalIgnoreCase);

        var sources = await ViewAsAsync(op.Client, s.TenantId, "/api/crm/lead-sources");
        Assert.Equal(HttpStatusCode.OK, sources.Status);
        Assert.Equal(["Website"], JsonDocument.Parse(sources.Body).RootElement.EnumerateArray().Select(r => r.GetProperty("name").GetString()));

        var templates = await ViewAsAsync(op.Client, s.TenantId, $"/api/crm/sending-templates?rooftopId={s.A}&channel=Sms");
        Assert.Equal(HttpStatusCode.Forbidden, templates.Status);
        Assert.DoesNotContain("Thanks for visiting", templates.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Assignable_people_at_a_store_outside_scope_is_404()
    {
        var s = await PeopleAsync("AssignableScope");
        var (_, x, _) = await CrmTestData.TenantAsync(Sql, "AssignableOther");

        await ProblemAsync(await s.Riley.Client.GetAsync($"/api/crm/assignable-people?rooftopId={x}"), HttpStatusCode.NotFound, "not-found");
        await ProblemAsync(await s.Riley.Client.GetAsync($"/api/crm/assignable-people?rooftopId={Guid.NewGuid()}"), HttpStatusCode.NotFound, "not-found");
        // A store of the dealership where the caller holds no lead.read.
        var onlyB = await SignInAsync(s.TenantId, "Sam Example", ["lead.read"], s.B);
        await ProblemAsync(await onlyB.Client.GetAsync($"/api/crm/assignable-people?rooftopId={s.A}"), HttpStatusCode.NotFound, "not-found");
        Assert.Equal([(s.Morgan, "Morgan Sample")], await PeopleListAsync(onlyB.Client, s.B));

        foreach (var query in new[] { "", "?rooftopId=", "?rooftopId=abc" })
        {
            var problem = await ProblemAsync(await s.Riley.Client.GetAsync("/api/crm/assignable-people" + query), HttpStatusCode.BadRequest, "validation-failed");
            Assert.True(problem.GetProperty("errors").TryGetProperty("rooftopId", out _));
        }

        // No lead.read anywhere: the permission filter answers 403 (no store is named by the refusal).
        var customersOnly = await SignInAsync(s.TenantId, "Taylor Sample", ["customer.read"], s.A);
        await ProblemAsync(await customersOnly.Client.GetAsync($"/api/crm/assignable-people?rooftopId={s.A}"), HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task Assignable_people_answer_Name_unavailable_when_the_key_is_unreachable()
    {
        var s = await PeopleAsync("AssignableKek");
        var expected = (await PeopleListAsync(s.Riley.Client, s.A)).Select(p => p.Id).Order().ToList();
        foreach (var (id, email, name) in s.People)
            await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, s.TenantId, id, email, name);
        _kek.Unavailable = true;
        var before = _api.Logs.Entries.Count;
        try
        {
            var during = await PeopleListAsync(s.Riley.Client, s.A);
            Assert.Equal(expected, during.Select(p => p.Id).Order());
            Assert.All(during, p => Assert.Equal(Unavailable, p.Name));
            Assert.Single(_api.Logs.Entries.Skip(before), e => e.Category == typeof(CrmPeopleNames).FullName && e.Level == LogLevel.Warning);
        }
        finally
        {
            _kek.Unavailable = false;
        }
    }

    [Fact]
    public async Task Assignable_people_read_names_once()
    {
        var s = await PeopleAsync("AssignableOnce");
        _names.Reset();
        await PeopleListAsync(s.Riley.Client, s.A);
        var call = Assert.Single(_names.Calls);
        Assert.Equal(new[] { s.Avery, s.Casey, s.Jordan, s.Riley.UserId }.Order(), call.Order());
    }

    // ---- Lead sources ----

    [Fact]
    public async Task Lead_sources_are_listed_by_name_for_lead_readers()
    {
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "Sources");
        var (other, _, _) = await CrmTestData.TenantAsync(Sql, "SourcesOther");
        Guid website, billboard, zillow;
        await using (var db = TenantScope.Create(Sql, t))
        {
            website = AddSource(db, t, "Website", LeadSourceCategory.Internet, false);
            billboard = AddSource(db, t, "Billboard", LeadSourceCategory.Marketing, false);
            zillow = AddSource(db, t, "Zillow Feed", LeadSourceCategory.Internet, false);
            AddSource(db, t, "Old Radio", LeadSourceCategory.Marketing, true);
            await db.SaveChangesAsync();
        }

        await using (var db = TenantScope.Create(Sql, other))
        {
            AddSource(db, other, "Another Dealer Source", LeadSourceCategory.Phone, false);
            await db.SaveChangesAsync();
        }

        var reader = await SignInAsync(t, "Riley Example", ["lead.read"], a);
        var body = JsonDocument.Parse(await GetTextAsync(reader.Client, "/api/crm/lead-sources")).RootElement;
        var rows = body.EnumerateArray().ToList();
        Assert.Equal([billboard, website, zillow], rows.Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal(["Billboard", "Website", "Zillow Feed"], rows.Select(r => r.GetProperty("name").GetString()));
        Assert.Equal(["Marketing", "Internet", "Internet"], rows.Select(r => r.GetProperty("category").GetString()));
        Assert.All(rows, r => Assert.Equal(["category", "id", "name"], r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));

        var customersOnly = await SignInAsync(t, "Taylor Sample", ["customer.read"], a);
        await ProblemAsync(await customersOnly.Client.GetAsync("/api/crm/lead-sources"), HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task Lead_sources_are_capped_after_ordering_by_name()
    {
        // Task 4 review m1: one more source than the cap; the one left out is the last by name.
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "SourcesCap");
        var names = Enumerable.Range(0, CrmLookupEndpoints.MaxLeadSources + 1).Select(i => $"Source {i:D3}").ToList();
        await using (var db = TenantScope.Create(Sql, t))
        {
            // Added in reverse so neither insertion order nor id order matches the name order.
            foreach (var name in Enumerable.Reverse(names))
                AddSource(db, t, name, LeadSourceCategory.Internet, false);
            await db.SaveChangesAsync();
        }

        var reader = await SignInAsync(t, "Riley Example", ["lead.read"], a);
        var listed = JsonDocument.Parse(await GetTextAsync(reader.Client, "/api/crm/lead-sources")).RootElement.EnumerateArray()
            .Select(r => r.GetProperty("name").GetString()).ToList();
        Assert.Equal(names.Take(CrmLookupEndpoints.MaxLeadSources), listed);
        Assert.DoesNotContain(names[^1], listed);
    }

    // ---- Templates for sending ----

    [Fact]
    public async Task Sending_templates_are_capped_after_ordering_by_name()
    {
        // Task 4 review m1: one more usable template than the cap (dealership-wide and the store's); the one left out is the last by name.
        var (t, a, _) = await CrmTestData.TenantAsync(Sql, "TemplatesCap");
        var names = Enumerable.Range(0, CrmLookupEndpoints.MaxTemplates + 1).Select(i => $"Template {i:D3}").ToList();
        var riley = await SignInAsync(t, "Riley Example", Salesperson, a);
        await using (var db = TenantScope.Create(Sql, t))
        {
            var i = 0;
            foreach (var name in Enumerable.Reverse(names))
                AddTemplate(db, t, i++ % 2 == 0 ? null : a, ContactChannel.Sms, name, null, "Hello.");
            await db.SaveChangesAsync();
        }

        var listed = (await TemplateListAsync(riley.Client, a, "Sms")).Select(r => r.GetProperty("name").GetString()).ToList();
        Assert.Equal(names.Take(CrmLookupEndpoints.MaxTemplates), listed);
        Assert.DoesNotContain(names[^1], listed);
    }

    [Fact]
    public async Task Sending_templates_are_the_channel_s_dealership_and_store_templates()
    {
        var s = await TemplatesAsync("Templates");
        var (_, x, _) = await CrmTestData.TenantAsync(Sql, "TemplatesOther");

        var sms = await TemplateListAsync(s.Riley.Client, s.A, "Sms");
        Assert.Equal([s.DealershipSms, s.StoreASms], sms.Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal(["Appointment follow-up", "Brochure"], sms.Select(r => r.GetProperty("name").GetString()));
        Assert.All(sms, r => Assert.Equal("Sms", r.GetProperty("channel").GetString()));
        Assert.Equal("Thanks for visiting today.", sms[0].GetProperty("body").GetString());
        Assert.Equal(JsonValueKind.Null, sms[0].GetProperty("subject").ValueKind);
        Assert.All(sms, r => Assert.Equal(["body", "channel", "id", "name", "subject"], r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));

        var email = await TemplateListAsync(s.Riley.Client, s.A, "email");
        Assert.Equal([s.StoreAEmail, s.DealershipEmail], email.Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal(["Service visit", "Welcome"], email.Select(r => r.GetProperty("subject").GetString()));

        // Store B: the caller reads leads there but may not send.
        await ProblemAsync(await s.Riley.Client.GetAsync($"/api/crm/sending-templates?rooftopId={s.B}&channel=Sms"), HttpStatusCode.NotFound, "not-found");
        await ProblemAsync(await s.Riley.Client.GetAsync($"/api/crm/sending-templates?rooftopId={x}&channel=Sms"), HttpStatusCode.NotFound, "not-found");

        foreach (var (query, field) in new[]
                 {
                     ($"?rooftopId={s.A}&channel=Call", "channel"), ($"?rooftopId={s.A}", "channel"), ("?channel=Sms", "rooftopId"),
                     ("?rooftopId=abc&channel=Sms", "rooftopId"),
                 })
        {
            var problem = await ProblemAsync(await s.Riley.Client.GetAsync("/api/crm/sending-templates" + query), HttpStatusCode.BadRequest, "validation-failed");
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), query);
        }

        var invalid = await ProblemAsync(await s.Riley.Client.GetAsync($"/api/crm/sending-templates?rooftopId={s.A}&channel=Call"),
            HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal("Must be Sms or Email.", invalid.GetProperty("errors").GetProperty("channel").GetString());

        // A store B sender gets B's templates and the dealership's, not A's.
        var bSender = await SignInAsync(s.TenantId, "Morgan Sample", LeadWriter, s.B);
        Assert.Equal([s.DealershipSms, s.StoreBSms], (await TemplateListAsync(bSender.Client, s.B, "Sms")).Select(r => r.GetProperty("id").GetGuid()));

        // No lead.write anywhere: refused by the permission filter.
        var readOnly = await SignInAsync(s.TenantId, "Quinn Placeholder", ["lead.read"], s.A);
        await ProblemAsync(await readOnly.Client.GetAsync($"/api/crm/sending-templates?rooftopId={s.A}&channel=Sms"), HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task Sending_templates_are_the_ones_the_send_path_accepts()
    {
        var s = await TemplatesAsync("TemplatesSend");
        await Routing.AssignInboundAddressAsync(Sql, s.TenantId, s.A, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        var address = $"jordan{Guid.NewGuid():N}@example.com";
        var customer = await CrmTestData.CustomerAsync(Sql, s.TenantId, "Jordan", "Sample", emails: [address]);

        var listed = await TemplateListAsync(s.Riley.Client, s.A, "Email");
        Assert.Equal(2, listed.Count);
        foreach (var template in listed)
            await JsonAsync(await s.Riley.Client.PostAsJsonAsync($"/api/customers/{customer}/messages",
                new { channel = "Email", contactPoint = address, rooftopId = s.A, templateId = template.GetProperty("id").GetGuid() }), HttpStatusCode.Accepted);

        // What the list leaves out, the send path refuses: another store's template, the other channel's, a deleted one.
        foreach (var refused in new[] { s.StoreBEmail, s.StoreASms, s.DeletedEmail })
        {
            var problem = await ProblemAsync(await s.Riley.Client.PostAsJsonAsync($"/api/customers/{customer}/messages",
                new { channel = "Email", contactPoint = address, rooftopId = s.A, templateId = refused }), HttpStatusCode.BadRequest, "validation-failed");
            Assert.True(problem.GetProperty("errors").TryGetProperty("templateId", out _));
        }
    }

    // ---- Filters ----

    [Fact]
    public async Task Tasks_filter_by_customer_and_lead()
    {
        var s = await RecordsAsync("TaskFilters");
        var me = s.Riley.Client;
        var manager = s.Manager.Client;

        Assert.Equal(Set(s.TaskRileyL, s.TaskRileyLB), await TaskIdsAsync(me, $"?customerId={s.Jordan}"));
        Assert.Equal(Set(s.TaskRileyL), await TaskIdsAsync(me, $"?leadId={s.LeadA}"));
        Assert.Equal(Set(s.TaskRileyL, s.TaskRileyLB), await TaskIdsAsync(me, $"?customerId={s.Jordan}&assignedTo=me"));
        await ProblemAsync(await me.GetAsync($"/api/tasks?customerId={s.Jordan}&assignedTo={s.Casey}"), HttpStatusCode.Forbidden, "forbidden");
        // No record filter and no assignedTo: still the caller's own tasks.
        Assert.Equal(Set(s.TaskRileyL, s.TaskRileyLB, s.TaskRileyOther), await TaskIdsAsync(me, ""));

        // A manager (lead.assign at A only) sees everyone's tasks for the record there, and customer-only ones; not store B's.
        Assert.Equal(Set(s.TaskRileyL, s.TaskCaseyL, s.TaskCaseyCustomer), await TaskIdsAsync(manager, $"?customerId={s.Jordan}"));
        Assert.Equal(Set(s.TaskRileyL, s.TaskCaseyL), await TaskIdsAsync(manager, $"?leadId={s.LeadA}"));
        Assert.Equal(Set(s.TaskRileyL, s.TaskCaseyL), await TaskIdsAsync(manager, $"?customerId={s.Jordan}&leadId={s.LeadA}"));
        Assert.Equal(Set(s.TaskCaseyL, s.TaskCaseyCustomer), await TaskIdsAsync(manager, $"?customerId={s.Jordan}&assignedTo={s.Casey}"));
        Assert.Empty(await TaskIdsAsync(manager, $"?customerId={s.Jordan}&assignedTo=me"));
        Assert.Empty(await TaskIdsAsync(manager, $"?leadId={s.LeadB}"));
        Assert.Equal(Set(s.TaskCaseyL), await TaskIdsAsync(manager, $"?leadId={s.LeadA}&assignedTo={s.Casey}&status=Open"));

        await ProblemAsync(await me.GetAsync("/api/tasks?customerId=abc"), HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Appointments_filter_by_customer()
    {
        var s = await RecordsAsync("AppointmentFilters");

        Assert.Equal(Set(s.AppointmentJordanA, s.AppointmentJordanB), await AppointmentIdsAsync(s.Riley.Client, $"?customerId={s.Jordan}"));
        Assert.Equal(Set(s.AppointmentJordanA), await AppointmentIdsAsync(s.Riley.Client, $"?customerId={s.Jordan}&rooftopId={s.A}"));
        Assert.Equal(Set(s.AppointmentJordanB), await AppointmentIdsAsync(s.Riley.Client, $"?customerId={s.Jordan}&userId={s.Morgan}"));
        Assert.Equal(Set(s.AppointmentPatA), await AppointmentIdsAsync(s.Riley.Client, $"?customerId={s.Pat}"));
        // A caller who reads leads at A only does not get the store B appointment.
        Assert.Equal(Set(s.AppointmentJordanA), await AppointmentIdsAsync(s.Manager.Client, $"?customerId={s.Jordan}"));
        Assert.Empty(await AppointmentIdsAsync(s.Manager.Client, $"?customerId={Guid.NewGuid()}"));
    }

    [Fact]
    public async Task Leads_filter_unassigned()
    {
        var s = await RecordsAsync("LeadFilters");

        // Unassigned means no salesperson: a lead with only a BDC user counts; store B's unassigned lead is outside the manager's stores.
        Assert.Equal(Set(s.LeadUnassigned, s.LeadBdcOnly), await LeadIdsAsync(s.Manager.Client, "?assignedTo=unassigned"));
        Assert.Equal(Set(s.LeadUnassigned, s.LeadBdcOnly), await LeadIdsAsync(s.Manager.Client, "?assignedTo=UNASSIGNED"));
        Assert.Equal(Set(s.LeadUnassigned), await LeadIdsAsync(s.Manager.Client, $"?assignedTo=unassigned&rooftopId={s.A}&status=New"));
        Assert.Equal(Set(s.LeadUnassigned, s.LeadBdcOnly, s.LeadBUnassigned), await LeadIdsAsync(s.Riley.Client, "?assignedTo=unassigned"));
        Assert.Equal(Set(s.LeadA), await LeadIdsAsync(s.Manager.Client, $"?assignedTo={s.Casey}"));

        var problem = await ProblemAsync(await s.Manager.Client.GetAsync("/api/leads?assignedTo=nobody"), HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal("Must be me, unassigned or a user id.", problem.GetProperty("errors").GetProperty("assignedTo").GetString());
    }

    // ---- Seeds ----

    private sealed record PeopleSeed(
        Guid TenantId, Guid A, Guid B, SignedInUser Riley, Guid Avery, Guid Casey, Guid Jordan, Guid Morgan, Guid Quinn, Guid Taylor, Guid Dana,
        Guid Robin, List<(Guid Id, string Email, string Name)> People);

    /// <summary>
    /// Stores A and B. Riley Example (the caller) sells at A (lead.read, lead.write, customer.read) and only reads leads at B. At A: avery Sample,
    /// Casey Placeholder and Jordan Example (two roles) write leads; Quinn Placeholder only reads them; Taylor Sample only reads customers; Dana
    /// Sample writes leads but is deactivated; Robin Example writes leads but has not accepted the invitation. Morgan Sample writes leads at B.
    /// </summary>
    private async Task<PeopleSeed> PeopleAsync(string prefix)
    {
        var (t, a, b) = await CrmTestData.TenantAsync(Sql, prefix);
        var riley = await SignInAsync(t, "Riley Example", Salesperson, a);
        await CrmTestData.GrantAsync(Sql, t, riley.UserId, ["lead.read"], b);
        var people = new List<(Guid, string, string)> { (riley.UserId, riley.Email, "Riley Example") };

        async Task<Guid> AddPerson(string name, UserStatus status, string[] permissions, Guid store)
        {
            var email = TestSignIn.NewEmail();
            var id = await TestPeople.AddAsync(Sql, t, email, name, status);
            await CrmTestData.GrantAsync(Sql, t, id, permissions, store);
            people.Add((id, email, name));
            return id;
        }

        var avery = await AddPerson("avery Sample", UserStatus.Active, LeadWriter, a);
        var casey = await AddPerson("Casey Placeholder", UserStatus.Active, LeadWriter, a);
        var jordan = await AddPerson("Jordan Example", UserStatus.Active, LeadWriter, a);
        await CrmTestData.GrantAsync(Sql, t, jordan, Salesperson, a);
        var morgan = await AddPerson("Morgan Sample", UserStatus.Active, LeadWriter, b);
        var quinn = await AddPerson("Quinn Placeholder", UserStatus.Active, ["lead.read"], a);
        var taylor = await AddPerson("Taylor Sample", UserStatus.Active, ["customer.read"], a);
        var dana = await AddPerson("Dana Sample", UserStatus.Disabled, LeadWriter, a);
        var robin = await AddPerson("Robin Example", UserStatus.Invited, LeadWriter, a);
        return new PeopleSeed(t, a, b, riley, avery, casey, jordan, morgan, quinn, taylor, dana, robin, people);
    }

    private sealed record TemplateSeed(
        Guid TenantId, Guid A, Guid B, SignedInUser Riley, Guid DealershipSms, Guid StoreASms, Guid StoreBSms, Guid DealershipEmail, Guid StoreAEmail,
        Guid StoreBEmail, Guid DeletedEmail);

    private async Task<TemplateSeed> TemplatesAsync(string prefix)
    {
        var (t, a, b) = await CrmTestData.TenantAsync(Sql, prefix);
        await using (var settings = TenantScope.Create(Sql, t))
        {
            // Sending reads the store's zone; written before the first request reads the settings.
            settings.Add(new TenantSetting { TenantId = t, Key = DealerPlatform.Settings.SettingKeys.TimeZone, Value = "Eastern Standard Time" });
            await settings.SaveChangesAsync();
        }

        var riley = await SignInAsync(t, "Riley Example", Salesperson, a);
        await CrmTestData.GrantAsync(Sql, t, riley.UserId, ["lead.read"], b);
        await using var db = TenantScope.Create(Sql, t);
        var dealershipSms = AddTemplate(db, t, null, ContactChannel.Sms, "Appointment follow-up", null, "Thanks for visiting today.");
        var storeASms = AddTemplate(db, t, a, ContactChannel.Sms, "Brochure", null, "Here is the brochure.");
        var storeBSms = AddTemplate(db, t, b, ContactChannel.Sms, "Store B hello", null, "Hello from the second store.");
        AddTemplate(db, t, a, ContactChannel.Sms, "Deleted promo", null, "Gone.", deleted: true);
        var dealershipEmail = AddTemplate(db, t, null, ContactChannel.Email, "Welcome email", "Welcome", "Welcome to the store.");
        var storeAEmail = AddTemplate(db, t, a, ContactChannel.Email, "Service email", "Service visit", "Your service visit is booked.");
        var storeBEmail = AddTemplate(db, t, b, ContactChannel.Email, "Store B email", "Hello", "Hello from the second store.");
        var deletedEmail = AddTemplate(db, t, a, ContactChannel.Email, "Deleted email", "Old", "Gone.", deleted: true);
        await db.SaveChangesAsync();
        return new TemplateSeed(t, a, b, riley, dealershipSms, storeASms, storeBSms, dealershipEmail, storeAEmail, storeBEmail, deletedEmail);
    }

    private sealed record RecordSeed(
        Guid TenantId, Guid A, Guid B, SignedInUser Riley, SignedInUser Manager, Guid Casey, Guid Morgan, Guid Jordan, Guid Pat, Guid LeadA, Guid LeadB,
        Guid TaskRileyL, Guid TaskCaseyL, Guid TaskCaseyCustomer, Guid TaskRileyOther, Guid TaskCaseyLB, Guid TaskRileyLB,
        Guid AppointmentJordanA, Guid AppointmentJordanB, Guid AppointmentPatA, Guid LeadUnassigned, Guid LeadBdcOnly, Guid LeadBUnassigned);

    /// <summary>
    /// Riley Example sells at A and reads leads at B (no lead.assign); the manager assigns at A only. Customer Jordan Sample has lead L at A
    /// (Casey's) and lead LB at B; customer Pat Example has none.
    /// </summary>
    private async Task<RecordSeed> RecordsAsync(string prefix)
    {
        var (t, a, b) = await CrmTestData.TenantAsync(Sql, prefix);
        var riley = await SignInAsync(t, "Riley Example", Salesperson, a);
        await CrmTestData.GrantAsync(Sql, t, riley.UserId, ["lead.read"], b);
        var manager = await SignInAsync(t, "Avery Example", Manager, a);
        var casey = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Casey Placeholder", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, t, casey, LeadWriter, a, b);
        var morgan = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Morgan Sample", UserStatus.Active);
        await CrmTestData.GrantAsync(Sql, t, morgan, LeadWriter, b);

        var now = DateTime.UtcNow;
        await using var db = TenantScope.Create(Sql, t);
        var jordan = AddCustomer(db, t, "Jordan", "Sample");
        var pat = AddCustomer(db, t, "Pat", "Example");
        var source = AddSource(db, t, "Website", LeadSourceCategory.Internet, false);
        var leadA = AddLead(db, t, a, jordan, source, casey, null, LeadStatus.Working, now.AddHours(-5));
        var leadB = AddLead(db, t, b, jordan, source, morgan, null, LeadStatus.Working, now.AddHours(-4));
        var unassigned = AddLead(db, t, a, pat, source, null, null, LeadStatus.New, now.AddHours(-3));
        var bdcOnly = AddLead(db, t, a, pat, source, null, casey, LeadStatus.Working, now.AddHours(-2));
        var bUnassigned = AddLead(db, t, b, pat, source, null, null, LeadStatus.New, now.AddHours(-1));

        var taskRileyL = AddTask(db, t, riley.UserId, jordan, leadA, now.AddHours(1));
        var taskCaseyL = AddTask(db, t, casey, jordan, leadA, now.AddHours(2));
        var taskCaseyCustomer = AddTask(db, t, casey, jordan, null, now.AddHours(3));
        var taskRileyOther = AddTask(db, t, riley.UserId, pat, null, now.AddHours(4));
        var taskCaseyLB = AddTask(db, t, casey, jordan, leadB, now.AddHours(5));
        var taskRileyLB = AddTask(db, t, riley.UserId, jordan, leadB, now.AddHours(6));

        var apJordanA = AddAppointment(db, t, a, jordan, casey, now.AddDays(1));
        var apJordanB = AddAppointment(db, t, b, jordan, morgan, now.AddDays(1).AddHours(1));
        var apPatA = AddAppointment(db, t, a, pat, null, now.AddDays(1).AddHours(2));
        await db.SaveChangesAsync();

        return new RecordSeed(t, a, b, riley, manager, casey, morgan, jordan, pat, leadA, leadB, taskRileyL, taskCaseyL, taskCaseyCustomer,
            taskRileyOther, taskCaseyLB, taskRileyLB, apJordanA, apJordanB, apPatA, unassigned, bdcOnly, bUnassigned);
    }

    private async Task<SignedInUser> SignInAsync(Guid tenantId, string name, string[] permissions, Guid store)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: name);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions, store);
        return user;
    }

    private static Guid AddSource(PlatformDbContext db, Guid t, string name, LeadSourceCategory category, bool deleted)
    {
        var source = new LeadSource { TenantId = t, Name = name, Category = category, IsDeleted = deleted };
        db.Add(source);
        return source.Id;
    }

    private static Guid AddTemplate(PlatformDbContext db, Guid t, Guid? store, ContactChannel channel, string name, string? subject, string body, bool deleted = false)
    {
        var template = new MessageTemplate { TenantId = t, RooftopId = store, Channel = channel, Name = name, Subject = subject, Body = body, IsDeleted = deleted };
        db.Add(template);
        return template.Id;
    }

    private static Guid AddCustomer(PlatformDbContext db, Guid t, string first, string last)
    {
        var customer = new Customer { TenantId = t, Type = CustomerType.Individual, FirstName = first, LastName = last };
        db.Add(customer);
        return customer.Id;
    }

    private static Guid AddLead(PlatformDbContext db, Guid t, Guid store, Guid customer, Guid source, Guid? assignee, Guid? bdc, LeadStatus status, DateTime at)
    {
        var lead = new Lead
        {
            TenantId = t, RooftopId = store, CustomerId = customer, LeadSourceId = source, Type = LeadType.Sales, Status = status, ReceivedAt = at,
            AssignedUserId = assignee, BdcUserId = bdc,
        };
        db.Add(lead);
        return lead.Id;
    }

    private static Guid AddTask(PlatformDbContext db, Guid t, Guid assignee, Guid customer, Guid? lead, DateTime due)
    {
        var task = new CrmTask
        {
            TenantId = t, AssignedUserId = assignee, Title = "Call back", Type = TaskType.Call, Priority = TaskPriority.Normal, Status = TaskStatus.Open,
            DueAt = due, CustomerId = customer, LeadId = lead,
        };
        db.Add(task);
        return task.Id;
    }

    private static Guid AddAppointment(PlatformDbContext db, Guid t, Guid store, Guid customer, Guid? user, DateTime start)
    {
        var appointment = new Appointment
        {
            TenantId = t, RooftopId = store, CustomerId = customer, Type = AppointmentType.Sales, ScheduledStart = start, ScheduledEnd = start.AddHours(1),
            UserId = user, Status = AppointmentStatus.Scheduled,
        };
        db.Add(appointment);
        return appointment.Id;
    }

    // ---- Reading answers ----

    private static async Task<List<(Guid Id, string Name)>> PeopleListAsync(HttpClient client, Guid store) =>
        [.. JsonDocument.Parse(await GetTextAsync(client, $"/api/crm/assignable-people?rooftopId={store}")).RootElement.EnumerateArray()
            .Select(p => (p.GetProperty("userId").GetGuid(), p.GetProperty("displayName").GetString()!))];

    private static async Task<List<JsonElement>> TemplateListAsync(HttpClient client, Guid store, string channel) =>
        [.. JsonDocument.Parse(await GetTextAsync(client, $"/api/crm/sending-templates?rooftopId={store}&channel={channel}")).RootElement.EnumerateArray()];

    private static async Task<SortedSet<Guid>> IdsAsync(HttpClient client, string path) =>
        [.. JsonDocument.Parse(await GetTextAsync(client, path)).RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];

    private static Task<SortedSet<Guid>> TaskIdsAsync(HttpClient client, string query) => IdsAsync(client, "/api/tasks" + query);

    private static Task<SortedSet<Guid>> AppointmentIdsAsync(HttpClient client, string query) => IdsAsync(client, "/api/appointments" + query);

    private static Task<SortedSet<Guid>> LeadIdsAsync(HttpClient client, string query) => IdsAsync(client, "/api/leads" + query);

    private static SortedSet<Guid> Set(params Guid[] ids) => [.. ids];

    private static async Task<string> LeadETagAsync(HttpClient client, Guid lead)
    {
        var response = await client.GetAsync($"/api/leads/{lead}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.Tag;
    }

    private static HttpRequestMessage AssignRequest(Guid lead, Guid userId, string etag)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/leads/{lead}/assign") { Content = JsonContent.Create(new { userId }) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return request;
    }

    private static async Task<(HttpStatusCode Status, string Body)> ViewAsAsync(HttpClient staff, Guid tenantId, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Impersonate-Tenant", tenantId.ToString());
        var response = await staff.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> GetTextAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {body}");
        return body;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string slug)
    {
        var problem = await JsonAsync(response, status);
        Assert.Equal(ErrorBase + slug, problem.GetProperty("type").GetString());
        return problem;
    }
}

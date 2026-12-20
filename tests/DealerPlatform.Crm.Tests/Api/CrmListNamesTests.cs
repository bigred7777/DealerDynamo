using System.Data.Common;
using System.Net;
using System.Text.Json;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// CRM daily work Task 3 (design 6.3): list and detail rows carry the customer's display name, the lead source's name and the names of the
/// people they name, read once per answer (never one read per row), and "Name unavailable" for people while the key that protects their names
/// cannot be reached. Made-up people, example.com and example.test addresses.
/// </summary>
[Collection("platform")]
public sealed class CrmListNamesTests : IAsyncLifetime
{
    private static readonly string[] Reader = ["customer.read", "lead.read", "lead.assign", "report.read"];
    private const string Unavailable = "Name unavailable";

    private readonly PlatformFixture _platform;
    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private readonly StatementRecorder _statements = new();
    private readonly CountingNames _names = new();
    private readonly ApiFactory _api;

    public CrmListNamesTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IKeyEncryptionKeyProvider>(_kek);
                services.AddSingleton<ICrmPeopleNames>(sp => _names.Wrap(
                    new CrmPeopleNames(sp.GetRequiredService<PeopleDirectory>(), sp.GetRequiredService<ILogger<CrmPeopleNames>>())));
                services.ConfigureDbContext<PlatformDbContext>(o => o.AddInterceptors(_statements));
            },
        };
    }

    private SqlServerFixture Sql => _platform.Sql;

    private CountingNames Names => _names;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---- The rule ----

    [Theory]
    [InlineData(CustomerType.Business, "Avery", "Fleet", "Harbor Fleet LLC", "Harbor Fleet LLC")]
    [InlineData(CustomerType.Business, "Avery", "Fleet", null, "Avery Fleet")]
    [InlineData(CustomerType.Business, null, null, "  Harbor Fleet LLC ", "Harbor Fleet LLC")]
    [InlineData(CustomerType.Individual, " Jordan ", "Sample", null, "Jordan Sample")]
    [InlineData(CustomerType.Individual, "Jordan", "Sample", "Harbor Fleet LLC", "Jordan Sample")]
    [InlineData(CustomerType.Individual, null, "Sample", null, "Sample")]
    [InlineData(CustomerType.Individual, "Jordan", " ", null, "Jordan")]
    [InlineData(CustomerType.Individual, null, null, "Harbor Fleet LLC", "Harbor Fleet LLC")]
    [InlineData(CustomerType.Individual, " ", "", "  ", null)]
    [InlineData(CustomerType.Business, null, null, null, null)]
    public void CustomerNames_Display(CustomerType type, string? first, string? last, string? company, string? expected) =>
        Assert.Equal(expected, CustomerNames.Display(type, first, last, company));

    // ---- Rows ----

    [Fact]
    public async Task Lead_rows_name_the_customer_the_source_and_the_assignee()
    {
        var s = await SeedAsync("LeadNames");
        var list = Items(await GetJsonAsync(s.Caller, $"/api/leads?rooftopId={s.A}"));
        Assert.Equal(3, list.Count);

        var jordan = list[s.LeadJordan];
        Assert.Equal("Jordan Sample", Str(jordan, "customerDisplayName"));
        Assert.Equal("Website", Str(jordan, "leadSourceName"));
        Assert.Equal("Casey Placeholder", Str(jordan, "assignedUserDisplayName"));
        var harbor = list[s.LeadHarbor];
        Assert.Equal("Harbor Fleet LLC", Str(harbor, "customerDisplayName"));
        Assert.Equal("Website", Str(harbor, "leadSourceName"));
        Assert.Null(Str(harbor, "assignedUserDisplayName")); // nobody assigned
        var nameless = list[s.LeadNameless];
        Assert.Null(Str(nameless, "customerDisplayName"));
        Assert.Equal("Old Billboard", Str(nameless, "leadSourceName")); // a deleted source keeps its name
        Assert.Equal("Casey Placeholder", Str(nameless, "assignedUserDisplayName"));

        var detail = await GetJsonAsync(s.Caller, $"/api/leads/{s.LeadJordan}");
        Assert.Equal("Jordan Sample", Str(detail, "customerDisplayName"));
        Assert.Equal("Website", Str(detail, "leadSourceName"));
        Assert.Equal("Casey Placeholder", Str(detail, "assignedUserDisplayName"));

        // Task 3 review m2: without a store filter, Morgan (named only on the store B lead the caller cannot see) is never asked of the reader.
        Names.Reset();
        var all = Items(await GetJsonAsync(s.Caller, "/api/leads"));
        Assert.DoesNotContain(s.LeadElsewhere, all.Keys);
        Assert.NotEmpty(Names.Calls);
        Assert.DoesNotContain(s.Morgan, Names.Calls.SelectMany(c => c));
    }

    [Fact]
    public async Task Task_and_appointment_rows_name_the_customer_and_the_person()
    {
        var s = await SeedAsync("TaskNames");
        var mine = Items(await GetJsonAsync(s.Caller, "/api/tasks"));
        var leadTask = mine[s.TaskOnLead];
        Assert.Equal("Jordan Sample", Str(leadTask, "customerDisplayName")); // the lead's customer
        Assert.Equal("Riley Example", Str(leadTask, "assignedUserDisplayName"));
        var caseys = Items(await GetJsonAsync(s.Caller, $"/api/tasks?assignedTo={s.Casey}"));
        Assert.Equal("Harbor Fleet LLC", Str(caseys[s.TaskForCasey], "customerDisplayName"));
        Assert.Equal("Casey Placeholder", Str(caseys[s.TaskForCasey], "assignedUserDisplayName"));
        var task = await GetJsonAsync(s.Caller, $"/api/tasks/{s.TaskOnLead}");
        Assert.Equal("Jordan Sample", Str(task, "customerDisplayName"));
        Assert.Equal("Riley Example", Str(task, "assignedUserDisplayName"));

        var appointments = Items(await GetJsonAsync(s.Caller, $"/api/appointments?rooftopId={s.A}"));
        Assert.Equal("Jordan Sample", Str(appointments[s.AppointmentWithCasey], "customerDisplayName"));
        Assert.Equal("Casey Placeholder", Str(appointments[s.AppointmentWithCasey], "userDisplayName"));
        Assert.Equal("Harbor Fleet LLC", Str(appointments[s.AppointmentWithNobody], "customerDisplayName"));
        Assert.Null(Str(appointments[s.AppointmentWithNobody], "userDisplayName"));
        var appointment = await GetJsonAsync(s.Caller, $"/api/appointments/{s.AppointmentWithCasey}");
        Assert.Equal("Jordan Sample", Str(appointment, "customerDisplayName"));
        Assert.Equal("Casey Placeholder", Str(appointment, "userDisplayName"));

        // Task 3 review m2: without a store filter, Morgan (only on the store B appointment the caller cannot see) is never asked of the reader.
        Names.Reset();
        var everyStore = Items(await GetJsonAsync(s.Caller, "/api/appointments"));
        Assert.DoesNotContain(s.AppointmentElsewhere, everyStore.Keys);
        Assert.NotEmpty(Names.Calls);
        Assert.DoesNotContain(s.Morgan, Names.Calls.SelectMany(c => c));
    }

    [Fact]
    public async Task Timeline_rows_name_who_logged_or_sent()
    {
        var s = await SeedAsync("TimelineNames");
        var items = TimelineItems(await GetJsonAsync(s.Caller, $"/api/customers/{s.Jordan}/timeline"));

        Assert.Equal("Casey Placeholder", Str(items[s.CallByCasey], "userDisplayName"));
        Assert.Equal("Riley Example", Str(items[s.TaskCompletedByRiley], "userDisplayName"));
        Assert.Null(Str(items[s.SystemNote], "userId"));
        Assert.Null(Str(items[s.SystemNote], "userDisplayName"));

        // A person's own message names them; automated, reminder, campaign and transactional messages never show a person, even when one
        // was signed in when they were queued; neither does a reply from the customer.
        Assert.Equal(s.Casey.ToString(), Str(items[s.SentByCasey], "userId"));
        Assert.Equal("Casey Placeholder", Str(items[s.SentByCasey], "userDisplayName"));
        foreach (var id in new[] { s.Inbound, s.InboundStampedByMorgan, s.AutomatedByMorgan, s.TransactionalByMorgan, s.MarketingByMorgan })
        {
            Assert.Null(Str(items[id], "userId"));
            Assert.Null(Str(items[id], "userDisplayName"));
        }
    }

    [Fact]
    public async Task Customer360_lead_and_opportunity_rows_name_the_salesperson()
    {
        var s = await SeedAsync("CustomerNames360");
        Names.Reset();
        var body = await GetTextAsync(s.Caller, $"/api/customers/{s.Jordan}");
        var customer = JsonDocument.Parse(body).RootElement;

        var lead = Assert.Single(customer.GetProperty("leads").EnumerateArray());
        Assert.Equal(s.LeadJordan, lead.GetProperty("id").GetGuid());
        Assert.Equal("Casey Placeholder", Str(lead, "assignedUserDisplayName"));
        var opportunity = Assert.Single(customer.GetProperty("opportunities").EnumerateArray());
        Assert.Equal("Riley Example", Str(opportunity, "salespersonDisplayName"));

        // The lead and opportunity at store B (outside the caller's lead.read stores) are absent, and so is their person's name: it is never
        // even read.
        Assert.DoesNotContain("Morgan Sample", body, StringComparison.Ordinal);
        var call = Assert.Single(Names.Calls);
        Assert.DoesNotContain(s.Morgan, call);
    }

    [Fact]
    public async Task A_page_reads_the_people_directory_once()
    {
        var s = await SeedAsync("OneRead");
        var page = await SeedPageAsync(s);

        Names.Reset();
        _statements.Start();
        var leads = Items(await GetJsonAsync(s.Caller, $"/api/leads?rooftopId={page.Store}&pageSize=25"));
        var statements = _statements.Stop();
        Assert.Equal(25, leads.Count);
        var call = Assert.Single(Names.Calls);
        Assert.Equal(page.Assignees.Order(), call.Order());
        Assert.Equal(1, statements.Count(t => t.Contains("[crm].[Customer] AS", StringComparison.Ordinal)));
        Assert.Equal(1, statements.Count(t => t.Contains("[crm].[LeadSource] AS", StringComparison.Ordinal)));
        Assert.All(leads.Values, l => Assert.NotNull(Str(l, "customerDisplayName")));
        Assert.All(leads.Values, l => Assert.NotNull(Str(l, "assignedUserDisplayName")));

        Names.Reset();
        _statements.Start();
        var appointments = Items(await GetJsonAsync(s.Caller, $"/api/appointments?rooftopId={page.Store}&pageSize=25"));
        statements = _statements.Stop();
        Assert.Equal(25, appointments.Count);
        Assert.Single(Names.Calls);
        Assert.Equal(1, statements.Count(t => t.Contains("[crm].[Customer] AS", StringComparison.Ordinal)));

        Names.Reset();
        _statements.Start();
        var tasks = Items(await GetJsonAsync(s.Caller, "/api/tasks?pageSize=25"));
        statements = _statements.Stop();
        Assert.True(tasks.Count >= 10);
        Assert.Single(Names.Calls);
        Assert.Equal(1, statements.Count(t => t.Contains("[crm].[Customer] AS", StringComparison.Ordinal)));

        Names.Reset();
        _ = await GetJsonAsync(s.Caller, $"/api/customers/{s.Jordan}/timeline");
        Assert.Single(Names.Calls);
    }

    [Fact]
    public async Task Lists_answer_Name_unavailable_when_the_key_cannot_be_reached()
    {
        var s = await SeedAsync("NamesKekOutage");
        // Every named person under a data key this host has never unwrapped, so reading them needs the key-encryption key.
        foreach (var (id, email, name) in s.People)
            await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, s.TenantId, id, email, name);
        _kek.Unavailable = true;
        var before = _api.Logs.Entries.Count;

        var leads = Items(await GetJsonAsync(s.Caller, $"/api/leads?rooftopId={s.A}"));
        Assert.Equal(Unavailable, Str(leads[s.LeadJordan], "assignedUserDisplayName"));
        Assert.Null(Str(leads[s.LeadHarbor], "assignedUserDisplayName")); // nobody assigned stays nobody
        Assert.Equal("Jordan Sample", Str(leads[s.LeadJordan], "customerDisplayName"));
        Assert.Equal("Website", Str(leads[s.LeadJordan], "leadSourceName"));
        var lead = await GetJsonAsync(s.Caller, $"/api/leads/{s.LeadJordan}");
        Assert.Equal(Unavailable, Str(lead, "assignedUserDisplayName"));
        Assert.Equal("Jordan Sample", Str(lead, "customerDisplayName"));

        var tasks = Items(await GetJsonAsync(s.Caller, "/api/tasks"));
        Assert.Equal(Unavailable, Str(tasks[s.TaskOnLead], "assignedUserDisplayName"));
        Assert.Equal("Jordan Sample", Str(tasks[s.TaskOnLead], "customerDisplayName"));
        Assert.Equal(Unavailable, Str(await GetJsonAsync(s.Caller, $"/api/tasks/{s.TaskOnLead}"), "assignedUserDisplayName"));

        var appointments = Items(await GetJsonAsync(s.Caller, $"/api/appointments?rooftopId={s.A}"));
        Assert.Equal(Unavailable, Str(appointments[s.AppointmentWithCasey], "userDisplayName"));
        Assert.Null(Str(appointments[s.AppointmentWithNobody], "userDisplayName"));
        Assert.Equal("Jordan Sample", Str(appointments[s.AppointmentWithCasey], "customerDisplayName"));
        Assert.Equal(Unavailable, Str(await GetJsonAsync(s.Caller, $"/api/appointments/{s.AppointmentWithCasey}"), "userDisplayName"));

        var timeline = TimelineItems(await GetJsonAsync(s.Caller, $"/api/customers/{s.Jordan}/timeline"));
        Assert.Equal(Unavailable, Str(timeline[s.CallByCasey], "userDisplayName"));
        Assert.Equal(Unavailable, Str(timeline[s.SentByCasey], "userDisplayName"));
        Assert.Null(Str(timeline[s.SystemNote], "userDisplayName"));

        var customer = await GetJsonAsync(s.Caller, $"/api/customers/{s.Jordan}");
        Assert.Equal(Unavailable, Str(Assert.Single(customer.GetProperty("leads").EnumerateArray()), "assignedUserDisplayName"));
        Assert.Equal(Unavailable, Str(Assert.Single(customer.GetProperty("opportunities").EnumerateArray()), "salespersonDisplayName"));
        Assert.Equal("Jordan", customer.GetProperty("firstName").GetString());

        // One Warning per answer that named someone (8 above), with the dealership, the count and the exception type: no person's id or name
        // in what the line says (the request's own logging scope, which names the signed-in person's id, is not this line's).
        var warnings = _api.Logs.Entries.Skip(before).Where(e => e.Category == typeof(CrmPeopleNames).FullName && e.Level == LogLevel.Warning).ToList();
        Assert.Equal(8, warnings.Count);
        foreach (var w in warnings)
        {
            Assert.Contains(nameof(KeyEncryptionUnavailableException), w.Message, StringComparison.Ordinal);
            Assert.Contains(s.TenantId.ToString(), w.Message, StringComparison.OrdinalIgnoreCase);
            foreach (var (id, email, name) in s.People)
            {
                var said = w.Message + " " + string.Join(" ", w.Values.Select(v => v.Value?.ToString()));
                Assert.DoesNotContain(id.ToString(), said, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(email, said, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(name, said, StringComparison.Ordinal);
            }
        }

        // The store dashboard keeps its 503 (design 6.3 names list rows only).
        var today = DateTime.UtcNow.Date;
        var dashboard = await s.Caller.GetAsync(
            $"/api/crm/dashboard?rooftopId={s.A}&from={today.AddDays(-2):yyyy-MM-dd}&to={today.AddDays(2):yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, dashboard.StatusCode);
    }

    [Fact]
    public async Task Staff_viewing_as_the_dealership_get_the_same_lead_rows_with_names()
    {
        var s = await SeedAsync("ViewAsNames");
        var own = Items(await GetJsonAsync(s.Caller, $"/api/leads?rooftopId={s.A}"));

        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/leads?rooftopId={s.A}");
        request.Headers.Add("X-Impersonate-Tenant", s.TenantId.ToString());
        var response = await op.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var viewed = Items(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement);

        Assert.Equal(own.Keys.Order(), viewed.Keys.Order());
        Assert.Equal("Casey Placeholder", Str(viewed[s.LeadJordan], "assignedUserDisplayName"));
        Assert.Equal("Jordan Sample", Str(viewed[s.LeadJordan], "customerDisplayName"));
    }

    // ---- The reader ----

    [Fact]
    public async Task Names_degrade_only_for_an_unreachable_key()
    {
        var (tenantId, _, _) = await CrmTestData.TenantAsync(Sql, "NamesReader");
        var person = await TestPeople.AddAsync(Sql, tenantId, TestSignIn.NewEmail(), "Casey Placeholder");
        var stranger = Guid.NewGuid();
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        CrmPeopleNames Reader(Exception failure) => new(
            new PeopleDirectory(new ThrowingEncryptor(failure), TestPeople.Fingerprints(Sql), NullLogger<PeopleDirectory>.Instance),
            factory.CreateLogger<CrmPeopleNames>());

        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var names = await Reader(new KeyEncryptionUnavailableException("test: unreachable")).NamesAsync(db, [person, stranger, person], default);
            Assert.Equal(2, names.Count);
            Assert.All(names.Values, n => Assert.Equal(Unavailable, n));
            var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
            Assert.DoesNotContain(person.ToString(), warning.Message, StringComparison.OrdinalIgnoreCase);
        }

        await using (var db = TenantScope.Create(Sql, tenantId))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Reader(new InvalidOperationException("test: something else")).NamesAsync(db, [person], default));

        // No ids: an empty answer.
        await using (var db = TenantScope.Create(Sql, tenantId))
            Assert.Empty(await Reader(new InvalidOperationException("never called")).NamesAsync(db, [], default));
    }

    // ---- Set-up ----

    private sealed record Seed(
        Guid TenantId, Guid A, Guid B, HttpClient Caller, Guid Riley, Guid Casey, Guid Morgan, List<(Guid Id, string Email, string Name)> People,
        Guid Jordan, Guid Harbor, Guid Nameless,
        Guid LeadJordan, Guid LeadHarbor, Guid LeadNameless, Guid LeadElsewhere,
        Guid TaskOnLead, Guid TaskForCasey, Guid AppointmentWithCasey, Guid AppointmentWithNobody,
        Guid CallByCasey, Guid TaskCompletedByRiley, Guid SystemNote,
        Guid SentByCasey, Guid Inbound, Guid AutomatedByMorgan, Guid TransactionalByMorgan, Guid MarketingByMorgan,
        Guid InboundStampedByMorgan, Guid AppointmentElsewhere);

    /// <summary>
    /// A dealership with stores A and B. The caller, Riley Example, reads customers and leads, assigns, and reads reports at A only. Casey
    /// Placeholder works at A; Morgan Sample at B. Customers Jordan Sample (a person), Harbor Fleet LLC (a business whose contact also has a
    /// name) and one with no name.
    /// </summary>
    private async Task<Seed> SeedAsync(string prefix)
    {
        var (t, a, b) = await CrmTestData.TenantAsync(Sql, prefix);
        await using (var settings = TenantScope.Create(Sql, t))
        {
            // The dealership's zone (the store dashboard needs one), written before the first request reads the settings.
            settings.Add(new DealerPlatform.Data.Platform.TenantSetting { TenantId = t, Key = DealerPlatform.Settings.SettingKeys.TimeZone, Value = "Eastern Standard Time" });
            await settings.SaveChangesAsync();
        }

        var caller = await TestSignIn.CreateAsync(Sql, _api.NewClient, t, _api.Time, displayName: "Riley Example");
        await CrmTestData.GrantAsync(Sql, t, caller.UserId, Reader, a);
        var caseyEmail = TestSignIn.NewEmail();
        var casey = await TestPeople.AddAsync(Sql, t, caseyEmail, "Casey Placeholder");
        var morganEmail = TestSignIn.NewEmail();
        var morgan = await TestPeople.AddAsync(Sql, t, morganEmail, "Morgan Sample");
        var riley = caller.UserId;

        var now = DateTime.UtcNow;
        await using var db = TenantScope.Create(Sql, t);
        var jordan = AddCustomer(db, t, CustomerType.Individual, "Jordan", "Sample", null);
        var harbor = AddCustomer(db, t, CustomerType.Business, "Avery", "Fleet", "Harbor Fleet LLC");
        var nameless = AddCustomer(db, t, CustomerType.Individual, null, null, null);
        var website = AddSource(db, t, "Website", deleted: false);
        var billboard = AddSource(db, t, "Old Billboard", deleted: true);
        var leadJordan = AddLead(db, t, a, jordan, website, casey, now.AddMinutes(-3));
        var leadHarbor = AddLead(db, t, a, harbor, website, null, now.AddMinutes(-2));
        var leadNameless = AddLead(db, t, a, nameless, billboard, casey, now.AddMinutes(-1));
        var leadElsewhere = AddLead(db, t, b, jordan, website, morgan, now.AddMinutes(-4));
        db.Add(new Opportunity { TenantId = t, RooftopId = a, CustomerId = jordan, LeadId = leadJordan, Stage = OpportunityStage.New, SalespersonId = riley });
        db.Add(new Opportunity { TenantId = t, RooftopId = b, CustomerId = jordan, LeadId = leadElsewhere, Stage = OpportunityStage.New, SalespersonId = morgan });

        var taskOnLead = AddTask(db, t, riley, jordan, leadJordan, now.AddHours(1));
        var taskForCasey = AddTask(db, t, casey, harbor, null, now.AddHours(2));
        var withCasey = AddAppointment(db, t, a, jordan, casey, now.AddDays(1));
        var withNobody = AddAppointment(db, t, a, harbor, null, now.AddDays(1).AddHours(1));
        var elsewhere = AddAppointment(db, t, b, jordan, morgan, now.AddDays(1).AddHours(2));

        var call = AddActivity(db, t, jordan, ActivityKind.Call, casey, now.AddMinutes(-30));
        var completed = AddActivity(db, t, jordan, ActivityKind.TaskCompleted, riley, now.AddMinutes(-29));
        var note = AddActivity(db, t, jordan, ActivityKind.Note, null, now.AddMinutes(-28));
        var conversation = new Conversation { TenantId = t, CustomerId = jordan, Channel = ContactChannel.Sms, RooftopId = a };
        db.Add(conversation);
        var inbound = AddMessage(db, t, conversation.Id, Direction.Inbound, null, now.AddMinutes(-20));
        await db.SaveChangesAsync();

        // Messages stamped with the person signed in when they were queued (CreatedBy is the audit stamp of the saving context's user).
        var sentByCasey = await MessageByAsync(t, casey, conversation.Id, MessagePurpose.Conversational, now.AddMinutes(-19));
        var automated = await MessageByAsync(t, morgan, conversation.Id, MessagePurpose.Automated, now.AddMinutes(-18));
        var transactional = await MessageByAsync(t, morgan, conversation.Id, MessagePurpose.Transactional, now.AddMinutes(-17));
        var marketing = await MessageByAsync(t, morgan, conversation.Id, MessagePurpose.Marketing, now.AddMinutes(-16));
        // Task 3 review m1: a reply from the customer stamped with a person and marked Conversational still names nobody (the Outbound half).
        var inboundStamped = await MessageByAsync(t, morgan, conversation.Id, MessagePurpose.Conversational, now.AddMinutes(-15), Direction.Inbound);

        return new Seed(t, a, b, caller.Client, riley, casey, morgan,
            [(riley, caller.Email, "Riley Example"), (casey, caseyEmail, "Casey Placeholder"), (morgan, morganEmail, "Morgan Sample")],
            jordan, harbor, nameless, leadJordan, leadHarbor, leadNameless, leadElsewhere, taskOnLead, taskForCasey, withCasey, withNobody,
            call, completed, note, sentByCasey, inbound, automated, transactional, marketing, inboundStamped, elsewhere);
    }

    private sealed record Page(Guid Store, Guid[] Assignees);

    /// <summary>A third store, readable by the caller, with 25 leads (25 customers, 3 assignees, 2 sources), 25 appointments and 12 more of the caller's tasks.</summary>
    private async Task<Page> SeedPageAsync(Seed s)
    {
        var store = Guid.NewGuid();
        var assignees = new List<Guid> { s.Casey, s.Riley };
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            db.Add(new DealerPlatform.Data.Platform.Rooftop { Id = store, TenantId = s.TenantId, Name = "Third", DealerCode = "D-" + store.ToString("N")[..8] });
            await db.SaveChangesAsync();
        }

        await CrmTestData.GrantAsync(Sql, s.TenantId, s.Riley, Reader, store);
        assignees.Add(await TestPeople.AddAsync(Sql, s.TenantId, TestSignIn.NewEmail(), "Taylor Example"));
        var now = DateTime.UtcNow;
        await using (var db = TenantScope.Create(Sql, s.TenantId))
        {
            var sources = new[] { AddSource(db, s.TenantId, "Phone " + store.ToString("N")[..6], false), AddSource(db, s.TenantId, "Web " + store.ToString("N")[..6], false) };
            for (var i = 0; i < 25; i++)
            {
                var customer = AddCustomer(db, s.TenantId, CustomerType.Individual, "Pat" + i, "Example", null);
                AddLead(db, s.TenantId, store, customer, sources[i % 2], assignees[i % 3], now.AddMinutes(-i));
                AddAppointment(db, s.TenantId, store, customer, assignees[i % 3], now.AddDays(2).AddMinutes(30 * i));
                if (i < 12)
                    AddTask(db, s.TenantId, s.Riley, customer, null, now.AddHours(3 + i));
            }

            await db.SaveChangesAsync();
        }

        return new Page(store, [.. assignees]);
    }

    private static Guid AddCustomer(PlatformDbContext db, Guid t, CustomerType type, string? first, string? last, string? company)
    {
        var c = new Customer { TenantId = t, Type = type, FirstName = first, LastName = last, CompanyName = company };
        db.Add(c);
        return c.Id;
    }

    private static Guid AddSource(PlatformDbContext db, Guid t, string name, bool deleted)
    {
        var source = new LeadSource { TenantId = t, Name = name, Category = LeadSourceCategory.Internet, IsDeleted = deleted };
        db.Add(source);
        return source.Id;
    }

    private static Guid AddLead(PlatformDbContext db, Guid t, Guid rooftop, Guid customer, Guid source, Guid? assignee, DateTime receivedAt)
    {
        var lead = new Lead
        {
            TenantId = t, RooftopId = rooftop, CustomerId = customer, LeadSourceId = source, Type = LeadType.Sales, Status = LeadStatus.New,
            ReceivedAt = receivedAt, AssignedUserId = assignee,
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

    private static Guid AddAppointment(PlatformDbContext db, Guid t, Guid rooftop, Guid customer, Guid? user, DateTime start)
    {
        var appointment = new Appointment
        {
            TenantId = t, RooftopId = rooftop, CustomerId = customer, Type = AppointmentType.Sales, ScheduledStart = start, ScheduledEnd = start.AddHours(1),
            UserId = user, Status = AppointmentStatus.Scheduled,
        };
        db.Add(appointment);
        return appointment.Id;
    }

    private static Guid AddActivity(PlatformDbContext db, Guid t, Guid customer, ActivityKind kind, Guid? user, DateTime at)
    {
        var activity = new Activity { TenantId = t, CustomerId = customer, Kind = kind, UserId = user, OccurredAt = at, Body = "Talked about the trade-in." };
        db.Add(activity);
        return activity.Id;
    }

    private static Guid AddMessage(PlatformDbContext db, Guid t, Guid conversation, Direction direction, MessagePurpose? purpose, DateTime at)
    {
        var message = new Message
        {
            TenantId = t, ConversationId = conversation, Direction = direction, Body = "See you Saturday.", DeliveryStatus = direction == Direction.Inbound
                ? DeliveryStatus.Received : DeliveryStatus.Sent, SentAt = at, Purpose = purpose,
        };
        db.Add(message);
        return message.Id;
    }

    private async Task<Guid> MessageByAsync(Guid t, Guid user, Guid conversation, MessagePurpose purpose, DateTime at, Direction direction = Direction.Outbound)
    {
        await using var db = TenantScope.Create(Sql, t, user);
        var id = AddMessage(db, t, conversation, direction, purpose, at);
        await db.SaveChangesAsync();
        return id;
    }

    // ---- Reading answers ----

    private static async Task<string> GetTextAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {body}");
        return body;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path) => JsonDocument.Parse(await GetTextAsync(client, path)).RootElement;

    private static Dictionary<Guid, JsonElement> Items(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid());

    private static Dictionary<Guid, JsonElement> TimelineItems(JsonElement page) => Items(page);

    /// <summary>The string member, or null when it is JSON null; a missing member fails the test (the field must be in every row).</summary>
    private static string? Str(JsonElement row, string name)
    {
        Assert.True(row.TryGetProperty(name, out var value), $"the row has no {name}");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetString();
    }

    // ---- Test doubles ----

    /// <summary>A key-encryption key that can be made unreachable (as in <see cref="UpQueueKeyOutageTests"/>).</summary>
    private sealed class SwitchableKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
    {
        public volatile bool Unavailable;

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) =>
            Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context) =>
            Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Unwrap(kekId, wrapped, context);
    }

    /// <summary>The real reader, counting its calls and the ids of each.</summary>
    private sealed class CountingNames : ICrmPeopleNames
    {
        private readonly List<Guid[]> _calls = [];
        private ICrmPeopleNames? _inner;

        public CountingNames Wrap(ICrmPeopleNames inner)
        {
            _inner = inner;
            return this;
        }

        public IReadOnlyList<Guid[]> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        public void Reset()
        {
            lock (_calls)
                _calls.Clear();
        }

        public Task<IReadOnlyDictionary<Guid, string>> NamesAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
        {
            lock (_calls)
                _calls.Add([.. userIds.Distinct()]);
            return (_inner ?? throw new InvalidOperationException("The host has not built the names reader.")).NamesAsync(db, userIds, ct);
        }
    }

    /// <summary>Records the text of every statement the host's contexts run while started.</summary>
    private sealed class StatementRecorder : DbCommandInterceptor
    {
        private readonly List<string> _commands = [];
        private volatile bool _on;

        public void Start()
        {
            lock (_commands)
                _commands.Clear();
            _on = true;
        }

        public List<string> Stop()
        {
            _on = false;
            lock (_commands)
                return [.. _commands];
        }

        private void Record(DbCommand command)
        {
            if (_on)
                lock (_commands)
                    _commands.Add(command.CommandText);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>A field encryptor whose every decryption fails with the given exception.</summary>
    private sealed class ThrowingEncryptor(Exception failure) : IFieldEncryptor
    {
        public Task<EncryptedValue> EncryptAsync(Guid tenantId, string purpose, Guid rowId, string plaintext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<EncryptedBatch> EncryptManyAsync(Guid tenantId, Guid rowId, IReadOnlyList<FieldPlaintext> fields, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> DecryptAsync(Guid tenantId, string purpose, Guid rowId, EncryptedValue value, CancellationToken ct) => throw failure;
    }
}

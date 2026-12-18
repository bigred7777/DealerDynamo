using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests;

/// <summary>Plan 3 Task 17: <c>GET /api/crm/dashboard</c> (manager dashboard) and the reporting connection.</summary>
[Collection("platform")]
public sealed class DashboardTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string ValidationFailed = ErrorBase + "validation-failed";
    private const string NotFound = ErrorBase + "not-found";
    private const string Forbidden = ErrorBase + "forbidden";
    private const string Eastern = "Eastern Standard Time";
    private static readonly string[] Reader = ["report.read"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- setup

    private sealed record Ctx(SignedInUser Manager, Guid TenantId, Guid A, Guid B, Guid CustomerId);

    /// <summary>
    /// A tenant (zone Eastern; tenant SLA 15 minutes, optionally overridden at rooftop A), a signed-in manager holding
    /// <paramref name="permissions"/> (default <c>report.read</c>) at A, and a customer whose primary rooftop is A. Settings go in
    /// before sign-in, so the API's settings cache loads them.
    /// </summary>
    private async Task<Ctx> SetupAsync(string[]? permissions = null, int? rooftopSla = null, Func<HttpClient>? newClient = null)
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql, "Dash");
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = Eastern });
            db.Add(new TenantSetting { TenantId = tenantId, Key = LeadProcessor.SlaSettingKey, Value = "15" });
            if (rooftopSla is { } sla)
                db.Add(new TenantSetting { TenantId = tenantId, RooftopId = a, Key = LeadProcessor.SlaSettingKey, Value = sla.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            await db.SaveChangesAsync();
        }

        var manager = await TestSignIn.CreateAsync(Sql, newClient ?? _api.NewClient, tenantId, _api.Time, displayName: "Manager");
        await CrmTestData.GrantAsync(Sql, tenantId, manager.UserId, permissions ?? Reader, a);
        var customerId = await CrmTestData.CustomerAsync(Sql, tenantId, "Pat", "Zebulon");
        await using (var db = TenantScope.Create(Sql, tenantId))
            await db.Set<Customer>().Where(c => c.Id == customerId).ExecuteUpdateAsync(u => u.SetProperty(c => c.PrimaryRooftopId, a));
        return new Ctx(manager, tenantId, a, b, customerId);
    }

    private async Task<Guid> UserAsync(Guid tenantId, string displayName)
    {
        var id = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(await TestPeople.NewAsync(Sql, tenantId, $"u{Guid.NewGuid():N}@example.test", displayName, UserStatus.Active, id));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SourceAsync(Guid tenantId, string name)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var s = new LeadSource { TenantId = tenantId, Name = name + " " + Guid.NewGuid().ToString("N")[..6], Category = LeadSourceCategory.Internet };
        db.Add(s);
        await db.SaveChangesAsync();
        return s.Id;
    }

    /// <summary>Saves the rows <paramref name="add"/> creates, as <paramref name="actor"/> (stamped into <c>CreatedBy</c>).</summary>
    private async Task SeedAsync(Guid tenantId, Guid? actor, Action<PlatformDbContext> add)
    {
        await using var db = TenantScope.Create(Sql, tenantId, actor);
        add(db);
        await db.SaveChangesAsync();
    }

    private static Lead NewLead(Ctx c, Guid rooftop, Guid source, DateTime receivedAt, Guid? assigned = null, double? respondedAfterMinutes = null,
        LeadStatus status = LeadStatus.New, Guid? duplicateOf = null) => new()
    {
        TenantId = c.TenantId, RooftopId = rooftop, CustomerId = c.CustomerId, LeadSourceId = source, Type = LeadType.Sales, Status = status,
        ReceivedAt = receivedAt, AssignedUserId = assigned, DuplicateOfLeadId = duplicateOf,
        FirstResponseAt = respondedAfterMinutes is { } m ? receivedAt.AddMinutes(m) : null,
    };

    private static Opportunity NewOpportunity(Ctx c, Guid rooftop, OpportunityStage stage, DateTime? closedAt, Guid? salesperson, Guid? leadId) => new()
    {
        TenantId = c.TenantId, RooftopId = rooftop, CustomerId = c.CustomerId, Stage = stage, ClosedAt = closedAt, SalespersonId = salesperson, LeadId = leadId,
    };

    private static Appointment NewAppointment(Ctx c, Guid rooftop, AppointmentStatus status, Guid? userId = null) => new()
    {
        TenantId = c.TenantId, RooftopId = rooftop, CustomerId = c.CustomerId, Type = AppointmentType.Sales, Status = status, UserId = userId,
        ScheduledStart = new DateTime(2026, 11, 20, 15, 0, 0, DateTimeKind.Utc), ScheduledEnd = new DateTime(2026, 11, 20, 16, 0, 0, DateTimeKind.Utc),
    };

    private static Activity NewActivity(Ctx c, ActivityKind kind, Guid? user, DateTime at, Guid? leadId = null, Guid? opportunityId = null,
        Direction? direction = Direction.Outbound) => new()
    {
        TenantId = c.TenantId, CustomerId = c.CustomerId, LeadId = leadId, OpportunityId = opportunityId, Kind = kind, Direction = direction, UserId = user,
        OccurredAt = at,
    };

    private static Message NewMessage(Ctx c, Guid conversationId, DateTime at, MessagePurpose? purpose = MessagePurpose.Conversational,
        Direction direction = Direction.Outbound, DeliveryStatus status = DeliveryStatus.Sent, bool countsAsResponse = true) => new()
    {
        TenantId = c.TenantId, ConversationId = conversationId, Direction = direction, Body = "b", DeliveryStatus = status, SentAt = at, Purpose = purpose,
        CountsAsResponse = countsAsResponse,
    };

    private async Task SetCreatedAtAsync<T>(Guid tenantId, Guid id, DateTime at) where T : DealerPlatform.Data.Common.Entity
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        await db.Set<T>().Where(x => x.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.CreatedAt, at));
    }

    private static Task<HttpResponseMessage> GetDashboardAsync(HttpClient client, Guid rooftop, string from, string to) =>
        client.GetAsync($"/api/crm/dashboard?rooftopId={rooftop}&from={from}&to={to}");

    private static async Task<JsonElement> DashboardAsync(HttpClient client, Guid rooftop, string from, string to) =>
        await JsonAsync(await GetDashboardAsync(client, rooftop, from, to), HttpStatusCode.OK);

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

    private static int Int(JsonElement e, string name) => e.GetProperty(name).GetInt32();

    private static decimal? Dec(JsonElement e, string name) =>
        e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetDecimal();

    // ---------------------------------------------------------------- numbers

    [Fact]
    public async Task Dashboard_numbers_match_seeded_data()
    {
        // Rooftop A's SLA is 30 minutes (the tenant's 15 is overridden): the lead answered after 20 minutes is within it.
        var c = await SetupAsync(rooftopSla: 30);
        var alice = await UserAsync(c.TenantId, "Alice");
        var bob = await UserAsync(c.TenantId, "Bob");
        var carol = await UserAsync(c.TenantId, "Carol"); // only acts at rooftop B: never listed
        var aaron = await UserAsync(c.TenantId, "Aaron"); // first by name, last by sold: one call only
        var web = await SourceAsync(c.TenantId, "Web");
        var phone = await SourceAsync(c.TenantId, "Phone");
        var old = await SourceAsync(c.TenantId, "Old");

        // Range 2026-11-02..06 in New York (EST) = [2026-11-02T05:00Z, 2026-11-07T05:00Z).
        var t0 = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
        var before = new DateTime(2026, 11, 2, 4, 59, 0, DateTimeKind.Utc);
        var after = new DateTime(2026, 11, 7, 5, 0, 0, DateTimeKind.Utc);
        var l1 = NewLead(c, c.A, web, t0, alice, 10);
        var l2 = NewLead(c, c.A, web, t0.AddHours(1), alice, 41);
        var l3 = NewLead(c, c.A, phone, t0.AddHours(2), bob, 20);
        var l4 = NewLead(c, c.A, phone, t0.AddHours(3), bob);
        var l5 = NewLead(c, c.A, web, t0.AddHours(4), null, 30); // exactly the SLA: within
        var d1 = NewLead(c, c.A, web, t0.AddHours(5), alice, status: LeadStatus.Duplicate);
        var l6 = NewLead(c, c.A, old, before, bob, 5);               // before the range
        var l7 = NewLead(c, c.B, web, t0, carol, 1);                 // another rooftop
        var l8 = NewLead(c, c.A, web, t0.AddHours(6), bob);          // Bob's third lead: puts him ahead of Alice on leads
        await SeedAsync(c.TenantId, null, db => db.AddRange(l1, l2, l3, l4, l5, l6, l7, l8));
        d1.DuplicateOfLeadId = l1.Id; // l1 has its id now; saved after its original (self FK)
        await SeedAsync(c.TenantId, null, db => db.Add(d1));

        var o3 = NewOpportunity(c, c.A, OpportunityStage.Lost, t0.AddDays(1), alice, l2.Id);
        await SeedAsync(c.TenantId, null, db => db.AddRange(
            NewOpportunity(c, c.A, OpportunityStage.Sold, t0.AddDays(1), alice, l1.Id),
            NewOpportunity(c, c.A, OpportunityStage.Sold, t0.AddDays(1), bob, l3.Id),
            o3,
            NewOpportunity(c, c.A, OpportunityStage.Sold, t0.AddDays(2), alice, null),     // no lead: counted, in no source
            NewOpportunity(c, c.A, OpportunityStage.Sold, t0.AddDays(2), bob, l6.Id),      // lead from before the range
            NewOpportunity(c, c.A, OpportunityStage.Sold, after, alice, l1.Id),            // closed after the range
            NewOpportunity(c, c.B, OpportunityStage.Sold, t0, carol, l7.Id),               // another rooftop
            NewOpportunity(c, c.A, OpportunityStage.Demo, null, alice, l5.Id)));           // open

        // Appointments: counted by creation time and creator (CreatedBy).
        var ap1 = NewAppointment(c, c.A, AppointmentStatus.Showed, bob);
        var ap2 = NewAppointment(c, c.A, AppointmentStatus.Scheduled);
        var ap4 = NewAppointment(c, c.A, AppointmentStatus.Showed);
        await SeedAsync(c.TenantId, alice, db => db.AddRange(ap1, ap2, ap4));
        var ap3 = NewAppointment(c, c.A, AppointmentStatus.NoShow, alice);
        var ap5 = NewAppointment(c, c.B, AppointmentStatus.Showed);
        await SeedAsync(c.TenantId, bob, db => db.AddRange(ap3, ap5));
        foreach (var id in new[] { ap1.Id, ap2.Id, ap3.Id, ap5.Id })
            await SetCreatedAtAsync<Appointment>(c.TenantId, id, t0);
        await SetCreatedAtAsync<Appointment>(c.TenantId, ap4.Id, before);

        // Activities and staff messages.
        var conversationSms = new Conversation { TenantId = c.TenantId, CustomerId = c.CustomerId, Channel = ContactChannel.Sms, RooftopId = c.A };
        var conversationEmail = new Conversation { TenantId = c.TenantId, CustomerId = c.CustomerId, Channel = ContactChannel.Email, RooftopId = c.A };
        await SeedAsync(c.TenantId, null, db =>
        {
            db.AddRange(conversationSms, conversationEmail);
            db.AddRange(
                NewActivity(c, ActivityKind.Call, alice, t0, leadId: l1.Id),
                NewActivity(c, ActivityKind.Call, alice, t0, opportunityId: o3.Id),
                NewActivity(c, ActivityKind.Email, alice, t0, leadId: l2.Id),
                NewActivity(c, ActivityKind.Sms, bob, t0, leadId: l3.Id),
                NewActivity(c, ActivityKind.Call, bob, t0, direction: Direction.Inbound),    // customer-only: the customer's primary rooftop
                NewActivity(c, ActivityKind.Call, aaron, t0, leadId: l5.Id),
                NewActivity(c, ActivityKind.Call, carol, t0, leadId: l7.Id),                 // rooftop B
                NewActivity(c, ActivityKind.Note, alice, t0, leadId: l1.Id),                 // not a contact
                NewActivity(c, ActivityKind.Call, alice, before, leadId: l1.Id),             // before the range
                NewActivity(c, ActivityKind.Call, null, t0, leadId: l1.Id));                 // nobody's
        });
        await SeedAsync(c.TenantId, alice, db => db.AddRange(NewMessage(c, conversationSms.Id, t0), NewMessage(c, conversationEmail.Id, t0)));

        var d = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(6, Int(d, "leads"));
        Assert.Equal(1, Int(d, "duplicates"));
        var fr = d.GetProperty("firstResponse");
        Assert.Equal(25.0m, Dec(fr, "medianMinutes"));    // 10, 20, 30, 41
        Assert.Equal(25.3m, Dec(fr, "averageMinutes"));   // 25.25, half away from zero
        Assert.Equal(75.0m, Dec(fr, "withinSlaPercent")); // 10, 20, 30 within 30 minutes
        Assert.Equal(2, Int(fr, "noResponse"));           // l4, l8 (the duplicate is not counted)
        var ap = d.GetProperty("appointments");
        Assert.Equal(3, Int(ap, "set"));
        Assert.Equal(1, Int(ap, "shown"));
        Assert.Equal(33.3m, Dec(ap, "showRatePercent"));
        Assert.Equal(4, Int(d, "sold"));
        Assert.Equal(1, Int(d, "lost"));
        Assert.Equal(66.7m, Dec(d, "closeRatePercent")); // 4 / 6

        var sources = d.GetProperty("bySource").EnumerateArray().ToList();
        Assert.Equal([web, phone], sources.Select(s => s.GetProperty("leadSourceId").GetGuid()));
        Assert.StartsWith("Web ", sources[0].GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.Equal([4, 2], sources.Select(s => Int(s, "leads")));
        Assert.Equal([1, 1], sources.Select(s => Int(s, "sold")));

        var people = d.GetProperty("bySalesperson").EnumerateArray().ToList();
        // Sold descending first (Aaron, first by name, is last), then leads descending (Bob, 3, before Alice, 2, at sold 2 each).
        Assert.Equal([bob, alice, aaron], people.Select(p => p.GetProperty("userId").GetGuid()));
        Assert.Equal(["Bob", "Alice", "Aaron"], people.Select(p => p.GetProperty("displayName").GetString()));
        var (b, a, z) = (people[0], people[1], people[2]);
        Assert.Equal((2, 2, 2, 1, 2, 2), (Int(a, "leads"), Int(a, "calls"), Int(a, "emails"), Int(a, "texts"), Int(a, "appointmentsSet"), Int(a, "sold")));
        Assert.Equal((3, 1, 0, 1, 1, 2), (Int(b, "leads"), Int(b, "calls"), Int(b, "emails"), Int(b, "texts"), Int(b, "appointmentsSet"), Int(b, "sold")));
        Assert.Equal((0, 1, 0, 0, 0, 0), (Int(z, "leads"), Int(z, "calls"), Int(z, "emails"), Int(z, "texts"), Int(z, "appointmentsSet"), Int(z, "sold")));
    }

    [Fact]
    public async Task Displayname_breaks_ties_after_sold_and_leads()
    {
        var c = await SetupAsync();
        var zoe = await UserAsync(c.TenantId, "Zoe");
        var amy = await UserAsync(c.TenantId, "amy"); // case-insensitive: before "Zoe"
        var source = await SourceAsync(c.TenantId, "Web");
        var t0 = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
        await SeedAsync(c.TenantId, null, db => db.AddRange(NewLead(c, c.A, source, t0, zoe), NewLead(c, c.A, source, t0, amy)));
        var d = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal([amy, zoe], d.GetProperty("bySalesperson").EnumerateArray().Select(p => p.GetProperty("userId").GetGuid()));
    }

    [Fact]
    public async Task Appointment_without_creator_credits_assigned_user()
    {
        // Fix round 1 (I1): appointmentsSet credits CreatedBy, and the appointment's UserId when no creator was recorded.
        var c = await SetupAsync();
        var bob = await UserAsync(c.TenantId, "Bob");
        var alice = await UserAsync(c.TenantId, "Alice");
        var t0 = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
        var systemMade = NewAppointment(c, c.A, AppointmentStatus.Scheduled, bob);
        var nobodys = NewAppointment(c, c.A, AppointmentStatus.Scheduled);
        await SeedAsync(c.TenantId, null, db => db.AddRange(systemMade, nobodys));
        var aliceMade = NewAppointment(c, c.A, AppointmentStatus.Scheduled, bob); // creator wins over the assignee
        await SeedAsync(c.TenantId, alice, db => db.Add(aliceMade));
        foreach (var id in new[] { systemMade.Id, nobodys.Id, aliceMade.Id })
            await SetCreatedAtAsync<Appointment>(c.TenantId, id, t0);

        var d = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(3, Int(d.GetProperty("appointments"), "set"));
        var people = d.GetProperty("bySalesperson").EnumerateArray().ToDictionary(p => p.GetProperty("userId").GetGuid(), p => Int(p, "appointmentsSet"));
        Assert.Equal(new Dictionary<Guid, int> { [alice] = 1, [bob] = 1 }, people);
    }

    [Fact]
    public async Task Local_date_range_dst_boundary()
    {
        var c = await SetupAsync();
        var source = await SourceAsync(c.TenantId, "Web");
        // 2026-11-01 in New York is 25 hours long: [04:00Z on the 1st (EDT), 05:00Z on the 2nd (EST)).
        var fallIn = new[] { new DateTime(2026, 11, 1, 4, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 2, 4, 30, 0, DateTimeKind.Utc) };
        var fallOut = new[] { new DateTime(2026, 11, 1, 3, 59, 0, DateTimeKind.Utc), new DateTime(2026, 11, 2, 5, 0, 0, DateTimeKind.Utc) };
        // 2027-03-14 is 23 hours long: [05:00Z on the 14th (EST), 04:00Z on the 15th (EDT)).
        var springIn = new[] { new DateTime(2027, 3, 14, 5, 0, 0, DateTimeKind.Utc), new DateTime(2027, 3, 15, 3, 30, 0, DateTimeKind.Utc) };
        var springOut = new[] { new DateTime(2027, 3, 14, 4, 59, 0, DateTimeKind.Utc), new DateTime(2027, 3, 15, 4, 0, 0, DateTimeKind.Utc) };
        var all = fallIn.Concat(fallOut).Concat(springIn).Concat(springOut).ToList();
        await SeedAsync(c.TenantId, null, db =>
        {
            foreach (var t in all)
            {
                db.Add(NewLead(c, c.A, source, t));
                db.Add(NewOpportunity(c, c.A, OpportunityStage.Sold, t, null, null));
            }
        });
        var appointments = all.Select(_ => NewAppointment(c, c.A, AppointmentStatus.Scheduled)).ToList();
        await SeedAsync(c.TenantId, null, db => db.AddRange(appointments));
        for (var i = 0; i < all.Count; i++)
            await SetCreatedAtAsync<Appointment>(c.TenantId, appointments[i].Id, all[i]);

        var fall = await DashboardAsync(c.Manager.Client, c.A, "2026-11-01", "2026-11-01");
        Assert.Equal(2, Int(fall, "leads"));
        Assert.Equal(2, Int(fall, "sold"));
        Assert.Equal(2, Int(fall.GetProperty("appointments"), "set"));
        var spring = await DashboardAsync(c.Manager.Client, c.A, "2027-03-14", "2027-03-14");
        Assert.Equal(2, Int(spring, "leads"));
        Assert.Equal(2, Int(spring, "sold"));
        Assert.Equal(2, Int(spring.GetProperty("appointments"), "set"));
        // The day after each: the 05:00Z / 04:00Z rows start it.
        Assert.Equal(1, Int(await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-02"), "leads"));
        Assert.Equal(1, Int(await DashboardAsync(c.Manager.Client, c.A, "2027-03-15", "2027-03-15"), "leads"));
    }

    [Fact]
    public async Task Zero_denominators_are_zero_not_error()
    {
        var c = await SetupAsync();
        var empty = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(0, Int(empty, "leads"));
        Assert.Equal(0, Int(empty, "duplicates"));
        var fr = empty.GetProperty("firstResponse");
        Assert.Null(Dec(fr, "medianMinutes"));
        Assert.Null(Dec(fr, "averageMinutes"));
        Assert.Equal(0m, Dec(fr, "withinSlaPercent"));
        Assert.Equal(0, Int(fr, "noResponse"));
        Assert.Equal(0m, Dec(empty.GetProperty("appointments"), "showRatePercent"));
        Assert.Equal(0m, Dec(empty, "closeRatePercent"));
        Assert.Empty(empty.GetProperty("bySource").EnumerateArray());
        Assert.Empty(empty.GetProperty("bySalesperson").EnumerateArray());

        // A sale with no lead in range: sold counts, but closeRate's denominator (leads) is 0, so it is 0.
        await SeedAsync(c.TenantId, null, db => db.Add(NewOpportunity(c, c.A, OpportunityStage.Sold, new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc), null, null)));
        var soldOnly = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(1, Int(soldOnly, "sold"));
        Assert.Equal(0m, Dec(soldOnly, "closeRatePercent"));
    }

    [Fact]
    public async Task No_responses_gives_null_median_and_zero_within_sla()
    {
        var c = await SetupAsync();
        var source = await SourceAsync(c.TenantId, "Web");
        var t0 = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
        await SeedAsync(c.TenantId, null, db => db.AddRange(NewLead(c, c.A, source, t0), NewLead(c, c.A, source, t0.AddHours(1))));

        var d = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(2, Int(d, "leads"));
        var fr = d.GetProperty("firstResponse");
        Assert.Equal(JsonValueKind.Null, fr.GetProperty("medianMinutes").ValueKind);
        Assert.Equal(JsonValueKind.Null, fr.GetProperty("averageMinutes").ValueKind);
        Assert.Equal(0m, Dec(fr, "withinSlaPercent"));
        Assert.Equal(2, Int(fr, "noResponse"));
    }

    [Fact]
    public async Task Released_lead_response_time_counts_from_release()
    {
        // Final review C2 (ruling R13): a lead released from Held measures its first response from the release, not from its arrival (it is
        // still counted in the range of its arrival).
        var c = await SetupAsync();
        var source = await SourceAsync(c.TenantId, "Web");
        var arrived = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
        var released = arrived.AddHours(10);
        var lead = NewLead(c, c.A, source, arrived);
        lead.ReleasedAt = released;
        lead.FirstResponseAt = released.AddMinutes(6);
        await SeedAsync(c.TenantId, null, db => db.Add(lead));

        var d = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(1, Int(d, "leads"));
        var fr = d.GetProperty("firstResponse");
        Assert.Equal(6m, Dec(fr, "medianMinutes"));
        Assert.Equal(100m, Dec(fr, "withinSlaPercent"));
    }

    [Fact]
    public async Task Staff_sends_count_once_and_automated_sends_never()
    {
        var c = await SetupAsync(["report.read", "lead.read", "lead.write"]);
        await Routing.AssignInboundAddressAsync(Sql, c.TenantId, c.A, "Email", $"crm-{Guid.NewGuid():N}@dealer.example", "crm");
        var email = $"pat{Guid.NewGuid():N}@customer.example";
        await SeedAsync(c.TenantId, null, db => db.Add(new CustomerEmail
        {
            TenantId = c.TenantId, CustomerId = c.CustomerId, Address = email, Label = ContactLabel.Home, IsPrimary = true,
        }));
        var source = await SourceAsync(c.TenantId, "Web");
        var now = _api.Time.GetUtcNow().UtcDateTime;
        var lead = NewLead(c, c.A, source, now.AddHours(-1), c.Manager.UserId);
        await SeedAsync(c.TenantId, null, db => db.Add(lead));

        // One staff email through the API (a Conversational send), and one logged outbound call.
        await JsonAsync(await c.Manager.Client.PostAsJsonAsync($"/api/customers/{c.CustomerId}/messages",
            new { channel = "Email", contactPoint = email, rooftopId = c.A, subject = "Hi", body = "Hello", leadId = lead.Id }), HttpStatusCode.Accepted);
        await JsonAsync(await c.Manager.Client.PostAsJsonAsync("/api/activities",
            new { kind = "Call", direction = "Outbound", leadId = lead.Id, occurredAt = now.AddMinutes(-1).ToString("O") }), HttpStatusCode.Created);
        // The send wrote no Email/Sms activity (only system notes, if anything): counting messages and activities never counts it twice.
        await using (var db = TenantScope.Create(Sql, c.TenantId))
            Assert.False(await db.Set<Activity>().AnyAsync(a => a.Kind == ActivityKind.Email || a.Kind == ActivityKind.Sms));

        // Automated and system sends at the same rooftop: a process step (Automated), a reminder (Transactional, not a response, no
        // user), a marketing email someone started, a failed staff send and an inbound reply. None is counted.
        var conversation = await ReadAsync(c.TenantId, db => db.Set<Conversation>().Where(x => x.Channel == ContactChannel.Email).Select(x => x.Id).SingleAsync());
        var sms = new Conversation { TenantId = c.TenantId, CustomerId = c.CustomerId, Channel = ContactChannel.Sms, RooftopId = c.A };
        await SeedAsync(c.TenantId, null, db =>
        {
            db.Add(sms);
            db.Add(NewMessage(c, sms.Id, now, MessagePurpose.Automated));
            db.Add(NewMessage(c, sms.Id, now, MessagePurpose.Transactional, countsAsResponse: false));
            db.Add(NewMessage(c, sms.Id, now, null, Direction.Inbound, DeliveryStatus.Received));
        });
        await SeedAsync(c.TenantId, c.Manager.UserId, db =>
        {
            db.Add(NewMessage(c, conversation, now, MessagePurpose.Marketing));
            db.Add(NewMessage(c, sms.Id, now, status: DeliveryStatus.Failed));
        });

        var zone = TimeZoneInfo.FindSystemTimeZoneById(Eastern);
        var today = DateOnly.FromDateTime(RooftopClock.ToLocal(zone, now));
        var d = await DashboardAsync(c.Manager.Client, c.A, today.AddDays(-1).ToString("yyyy-MM-dd"), today.AddDays(1).ToString("yyyy-MM-dd"));
        var me = Assert.Single(d.GetProperty("bySalesperson").EnumerateArray());
        Assert.Equal(c.Manager.UserId, me.GetProperty("userId").GetGuid());
        Assert.Equal("Manager", me.GetProperty("displayName").GetString());
        Assert.Equal((1, 1, 1, 0), (Int(me, "leads"), Int(me, "calls"), Int(me, "emails"), Int(me, "texts")));
    }

    // ---------------------------------------------------------------- validation and scope

    [Fact]
    public async Task Range_over_366_days_400()
    {
        var c = await SetupAsync();
        // 2025-01-01..2026-01-01 is 366 days counted inclusive: allowed. One more day is not.
        await DashboardAsync(c.Manager.Client, c.A, "2025-01-01", "2026-01-01");
        var problem = await ProblemAsync(await GetDashboardAsync(c.Manager.Client, c.A, "2025-01-01", "2026-01-02"), HttpStatusCode.BadRequest, ValidationFailed);
        Assert.True(problem.GetProperty("errors").TryGetProperty("to", out _));
    }

    [Fact]
    public async Task Bad_or_reversed_dates_400()
    {
        var c = await SetupAsync();
        var client = c.Manager.Client;
        await ProblemAsync(await GetDashboardAsync(client, c.A, "2026-11-06", "2026-11-02"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await GetDashboardAsync(client, c.A, "2026-13-01", "2026-12-02"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await GetDashboardAsync(client, c.A, "11/02/2026", "2026-11-06"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await GetDashboardAsync(client, c.A, "0001-01-01", "0001-01-02"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await client.GetAsync($"/api/crm/dashboard?rooftopId={c.A}&to=2026-11-06"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await client.GetAsync($"/api/crm/dashboard?rooftopId={c.A}&from=2026-11-02"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await client.GetAsync("/api/crm/dashboard?from=2026-11-02&to=2026-11-06"), HttpStatusCode.BadRequest, ValidationFailed);
        await ProblemAsync(await client.GetAsync("/api/crm/dashboard?rooftopId=nope&from=2026-11-02&to=2026-11-06"), HttpStatusCode.BadRequest, ValidationFailed);
    }

    [Fact]
    public async Task Other_rooftop_404()
    {
        var c = await SetupAsync();
        await ProblemAsync(await GetDashboardAsync(c.Manager.Client, c.B, "2026-11-02", "2026-11-06"), HttpStatusCode.NotFound, NotFound);
        await ProblemAsync(await GetDashboardAsync(c.Manager.Client, Guid.NewGuid(), "2026-11-02", "2026-11-06"), HttpStatusCode.NotFound, NotFound);
        var (_, otherTenantRooftop) = await TestData.SeedTenantAsync(Sql, "Dash other " + Guid.NewGuid().ToString("N")[..10]);
        await ProblemAsync(await GetDashboardAsync(c.Manager.Client, otherTenantRooftop, "2026-11-02", "2026-11-06"), HttpStatusCode.NotFound, NotFound);

        // Without report.read anywhere: 403 from the permission filter.
        var reader = await TestSignIn.CreateAsync(Sql, _api.NewClient, c.TenantId, _api.Time);
        await CrmTestData.GrantAsync(Sql, c.TenantId, reader.UserId, ["lead.read"], c.A);
        await ProblemAsync(await GetDashboardAsync(reader.Client, c.A, "2026-11-02", "2026-11-06"), HttpStatusCode.Forbidden, Forbidden);
    }

    // ---------------------------------------------------------------- reporting connection and RLS

    /// <summary>
    /// Runs on every command the reporting context executes, on the same connection just before it: records the session's
    /// <c>APP_NAME()</c>, login, SESSION_CONTEXT tenant, the connection's <c>ApplicationIntent</c>, and how many of
    /// <see cref="OtherTenantId"/>'s leads that session can see (RLS: must be 0).
    /// </summary>
    private sealed class ConnectionProbe : DbCommandInterceptor
    {
        public Guid OtherTenantId { get; init; }

        public ConcurrentBag<(string AppName, string Login, Guid? Tenant, ApplicationIntent Intent, int OtherTenantLeads)> Seen { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await using var probe = command.Connection!.CreateCommand();
            probe.Transaction = command.Transaction;
            probe.CommandText = """
                SELECT APP_NAME(), SUSER_SNAME(), CAST(SESSION_CONTEXT(N'TenantId') AS uniqueidentifier),
                       (SELECT COUNT(*) FROM crm.Lead WHERE TenantId = @other)
                """;
            var p = probe.CreateParameter();
            p.ParameterName = "@other";
            p.Value = OtherTenantId;
            probe.Parameters.Add(p);
            await using (var reader = await probe.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                Seen.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    new SqlConnectionStringBuilder(command.Connection.ConnectionString).ApplicationIntent, reader.GetInt32(3)));
            }

            return result;
        }
    }

    private async Task<string> AppLoginAsync()
    {
        await using var conn = await Db.OpenAsync(Sql.AppConnectionString);
        return (string)(await Db.ScalarAsync(conn, "SELECT SUSER_SNAME()"))!;
    }

    /// <summary>Another tenant with leads of its own, so "0 visible" is a real RLS check, not an empty table.</summary>
    private async Task<Guid> OtherTenantWithLeadsAsync()
    {
        var (tenantId, rooftop) = await TestData.SeedTenantAsync(Sql, "Dash rls " + Guid.NewGuid().ToString("N")[..10]);
        var customer = await CrmTestData.CustomerAsync(Sql, tenantId, "Other", "Tenant");
        var source = await SourceAsync(tenantId, "Web");
        await SeedAsync(tenantId, null, db => db.Add(new Lead
        {
            TenantId = tenantId, RooftopId = rooftop, CustomerId = customer, LeadSourceId = source, Type = LeadType.Sales, Status = LeadStatus.New,
            ReceivedAt = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc),
        }));
        await using var own = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        Assert.True((int)(await Db.ScalarAsync(own, "SELECT COUNT(*) FROM crm.Lead WHERE TenantId = @t", ("@t", tenantId)))! > 0);
        return tenantId;
    }

    private static Func<HttpClient> ClientsOf(WebApplicationFactory<ApiEntryPoint> factory) => () => factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
    });

    private async Task<Ctx> SeedOneLeadAsync(Func<HttpClient> clients)
    {
        var c = await SetupAsync(newClient: clients);
        var source = await SourceAsync(c.TenantId, "Web");
        await SeedAsync(c.TenantId, null, db => db.Add(NewLead(c, c.A, source, new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc))));
        return c;
    }

    [Fact]
    public async Task Uses_reporting_connection_when_configured()
    {
        var appName = "dp-reporting-test-" + Guid.NewGuid().ToString("N")[..8];
        // The same dp_app test login, told apart by Application Name. ApplicationIntent is left out: the app must add ReadOnly.
        var reporting = new SqlConnectionStringBuilder(Sql.AppConnectionString) { ApplicationName = appName }.ConnectionString;
        var otherTenant = await OtherTenantWithLeadsAsync();
        var probe = new ConnectionProbe { OtherTenantId = otherTenant };
        await using var factory = _api.WithWebHostBuilder(b => b
            .UseSetting("ConnectionStrings:Reporting", reporting)
            .ConfigureTestServices(s => s.ConfigureDbContext<ReportingDbContext>(o => o.AddInterceptors(probe))));
        var c = await SeedOneLeadAsync(ClientsOf(factory));

        var d = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(1, Int(d, "leads"));
        Assert.NotEmpty(probe.Seen);
        var login = await AppLoginAsync();
        Assert.All(probe.Seen, s =>
        {
            Assert.Equal(appName, s.AppName);
            Assert.Equal(login, s.Login);
            Assert.Equal(ApplicationIntent.ReadOnly, s.Intent);
            Assert.Equal(c.TenantId, s.Tenant);
            Assert.Equal(0, s.OtherTenantLeads);
        });
    }

    [Fact]
    public async Task Falls_back_to_app_connection_and_rls_still_filters()
    {
        var otherTenant = await OtherTenantWithLeadsAsync();
        var probe = new ConnectionProbe { OtherTenantId = otherTenant };
        await using var factory = _api.WithWebHostBuilder(b => b
            .ConfigureTestServices(s => s.ConfigureDbContext<ReportingDbContext>(o => o.AddInterceptors(probe))));
        var c = await SeedOneLeadAsync(ClientsOf(factory));

        var d = await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06");
        Assert.Equal(1, Int(d, "leads"));
        Assert.NotEmpty(probe.Seen);
        var login = await AppLoginAsync();
        Assert.All(probe.Seen, s =>
        {
            // The App connection string as configured: no reporting Application Name, no forced read-only intent.
            Assert.DoesNotContain("dp-reporting", s.AppName, StringComparison.Ordinal);
            Assert.Equal(ApplicationIntent.ReadWrite, s.Intent);
            Assert.Equal(login, s.Login);
            Assert.Equal(c.TenantId, s.Tenant);
            Assert.Equal(0, s.OtherTenantLeads);
        });
    }

    [Fact]
    public async Task Other_tenant_rows_never_appear()
    {
        // Two tenants seeded the same way: each dashboard shows only its own numbers (with and without a reporting connection).
        var reporting = new SqlConnectionStringBuilder(Sql.AppConnectionString) { ApplicationName = "dp-reporting-rls" }.ConnectionString;
        await using var withReporting = _api.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Reporting", reporting));
        foreach (var clients in new[] { _api.NewClient, ClientsOf(withReporting) })
        {
            var first = await SeedOneLeadAsync(clients);
            var second = await SeedOneLeadAsync(clients);
            await SeedAsync(second.TenantId, null, db =>
                db.Add(NewOpportunity(second, second.A, OpportunityStage.Sold, new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc), null, null)));

            var mine = await DashboardAsync(first.Manager.Client, first.A, "2026-11-02", "2026-11-06");
            Assert.Equal(1, Int(mine, "leads"));
            Assert.Equal(0, Int(mine, "sold"));
            await ProblemAsync(await GetDashboardAsync(first.Manager.Client, second.A, "2026-11-02", "2026-11-06"), HttpStatusCode.NotFound, NotFound);
        }
    }

    private sealed record FixedTenant(Guid? TenantId) : DealerPlatform.Data.Tenancy.ITenantContext
    {
        public Guid? UserId => null;
    }

    [Fact]
    public async Task Reporting_context_refuses_writes()
    {
        // Fix round 1: the reporting context only runs reads; ExecuteDelete (which bypasses SaveChanges) is refused before SQL runs.
        var c = await SeedOneLeadAsync(_api.NewClient);
        var options = new DbContextOptionsBuilder<ReportingDbContext>().UseSqlServer(Sql.AppConnectionString).Options;
        await using (var db = new ReportingDbContext(options, new FixedTenant(c.TenantId)))
        {
            Assert.Equal(1, await db.Set<Lead>().CountAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.Set<Lead>().ExecuteDeleteAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                db.Set<Lead>().ExecuteUpdateAsync(u => u.SetProperty(l => l.Status, LeadStatus.Bad)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM crm.Lead"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                db.Database.SqlQueryRaw<int>("SELECT 1 AS Value; DELETE FROM crm.Lead").ToListAsync());
            db.Add(NewLead(c, c.A, Guid.NewGuid(), DateTime.UtcNow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        await using (var check = TenantScope.Create(Sql, c.TenantId))
            Assert.Equal(LeadStatus.New, (await check.Set<Lead>().SingleAsync()).Status);
        // The dashboard, on the same context type, still reads.
        Assert.Equal(1, Int(await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06"), "leads"));
    }

    [Theory]
    [InlineData("SELECT [l].[Id] FROM [crm].[Lead] AS [l] WHERE [l].[UpdatedAt] > @p", true)]
    [InlineData("-- tag\nSELECT 1", true)]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT a FROM x", true)]
    [InlineData("SELECT [l].[Id] FROM [crm].[Lead] AS [l] WHERE [l].[Status] = N'Delete it; DROP'", true)]
    [InlineData("SELECT [x].[Delete] FROM [t] AS [x]", true)]
    // Final review: the tenant's session context is set outside EF's command pipeline (TenantSessionInterceptor on connection open), so
    // it never reaches this guard; no EXEC is allowed through it.
    [InlineData("EXEC sp_set_session_context @key=N'TenantId', @value=@t, @read_only=1;", false)]
    [InlineData("EXECUTE sys.sp_set_session_context @key=N'TenantId', @value=@t", false)]
    [InlineData("EXECUTE dbo.usp_anything", false)]
    [InlineData("MERGE crm.Lead AS t USING (SELECT 1 AS Id) AS s ON t.Id = s.Id WHEN MATCHED THEN DELETE;", false)]
    [InlineData("DECLARE @x int; SELECT 1", false)]
    [InlineData("SELECT 1 /* outer /* inner */ still a comment; DELETE FROM crm.Lead */", true)]
    [InlineData("/* outer /* inner */ */ DELETE FROM crm.Lead", false)]
    [InlineData("SELECT [l].[Id] FROM [crm].[Lead] AS [l] WHERE [l].[Status] = N'it''s; DELETE FROM crm.Lead'", true)]
    [InlineData("SELECT N'a''' AS x; DELETE FROM crm.Lead", false)]
    [InlineData("SELECT N'a--b' AS x", true)]
    [InlineData("SELECT N'--' AS x; DELETE FROM crm.Lead", false)]
    [InlineData("SELECT 1 -- tag\rDELETE FROM crm.Lead", false)]
    [InlineData("-- tag\r\nSELECT 1", true)]
    [InlineData("DELETE FROM [l] FROM [crm].[Lead] AS [l]", false)]
    [InlineData("UPDATE [l] SET [l].[Status] = N'Bad' FROM [crm].[Lead] AS [l]", false)]
    [InlineData("SELECT * INTO #t FROM crm.Lead", false)]
    [InlineData("SELECT 1; DELETE FROM crm.Lead", false)]
    [InlineData("WITH x AS (SELECT 1 AS a) DELETE FROM crm.Lead", false)]
    [InlineData("EXEC sp_set_session_context @key=N'TenantId', @value=@t; DELETE FROM crm.Lead", false)]
    [InlineData("EXEC dbo.usp_anything", false)]
    [InlineData("SET NOCOUNT ON; INSERT INTO crm.Lead DEFAULT VALUES", false)]
    public void Read_only_guard_classifies_commands(string sql, bool allowed) =>
        Assert.Equal(allowed, ReadOnlyCommandInterceptor.IsRead(sql));

    private async Task<T> ReadAsync<T>(Guid tenantId, Func<PlatformDbContext, Task<T>> read)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await read(db);
    }

    // ---------------------------------------------------------------- people data encryption, Task 5

    /// <summary>
    /// The dashboard names salespeople through the people directory: a converted one by the encrypted name (its plain name drifted), one
    /// whose values do not decrypt as "Name unavailable", one whose plain columns keep their empty defaults (since people data encryption
    /// Task 7 nobody is unconverted). The order is the dashboard's own, unchanged.
    /// </summary>
    [Fact]
    public async Task The_dashboard_names_people_through_the_directory()
    {
        var c = await SetupAsync();
        var converted = await UserAsync(c.TenantId, "Rita Converted");
        await TestPeople.DriftPlainNameAsync(Sql, c.TenantId, converted, "Drifted Rita");
        var broken = await UserAsync(c.TenantId, "Bea Broken");
        await TestPeople.BreakAsync(Sql, c.TenantId, broken);
        var plain = await TestPeople.AddAsync(Sql, c.TenantId, $"pia.{Guid.NewGuid():N}@example.test", "Pia Plain", UserStatus.Active);
        var source = await SourceAsync(c.TenantId, "Web");
        var t0 = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
        await SeedAsync(c.TenantId, null, db => db.AddRange(
            NewLead(c, c.A, source, t0, converted), NewLead(c, c.A, source, t0, converted), NewLead(c, c.A, source, t0, converted),
            NewLead(c, c.A, source, t0, broken), NewLead(c, c.A, source, t0, broken), NewLead(c, c.A, source, t0, plain)));

        var people = (await DashboardAsync(c.Manager.Client, c.A, "2026-11-02", "2026-11-06")).GetProperty("bySalesperson").EnumerateArray().ToList();
        Assert.Equal([(converted, "Rita Converted"), (broken, "Name unavailable"), (plain, "Pia Plain")],
            people.Select(p => (p.GetProperty("userId").GetGuid(), p.GetProperty("displayName").GetString())).ToList());
    }
}

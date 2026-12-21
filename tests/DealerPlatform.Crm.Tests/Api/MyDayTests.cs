using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text.Json;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>
/// CRM daily work Task 6 (design 5.2 screen 1, 6.6): <c>GET /api/crm/my-day?rooftopId=</c>, the salesperson's landing lists. New leads, replies
/// waiting for me, today's appointments and "Replies nobody owns" are the selected store's; tasks are mine at every store I read. "Today" is
/// the store's day. Every test pins the host clock forward before anyone signs in, so the store-local time of day is known. Made-up people,
/// example.com addresses.
/// </summary>
[Collection("platform")]
public sealed class MyDayTests : IAsyncLifetime
{
    private const string ErrorBase = "https://dealer-platform/errors/";
    private const string Eastern = "Eastern Standard Time";
    private const string Unavailable = "Name unavailable";
    private const int Cap = 10;
    private static readonly string[] Salesperson = ["lead.read", "lead.write", "customer.read"];
    private static readonly string[] Manager = ["lead.read", "lead.write", "lead.assign", "customer.read"];

    private readonly PlatformFixture _platform;
    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private readonly CountingNames _names = new();
    private readonly StatementRecorder _statements = new();
    private readonly ApiFactory _api;

    public MyDayTests(PlatformFixture platform)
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

    private static TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById(Eastern);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---- New leads ----

    [Fact]
    public async Task My_day_lists_my_unanswered_new_leads_oldest_first()
    {
        var w = await WorldAsync("MyDayLeads");
        var pat = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", "Sample");
        var mine = new List<(Guid Id, DateTime Since)>();
        for (var i = 0; i < 12; i++)
        {
            var received = w.Now.AddHours(-(i + 1));
            mine.Add((await LeadAsync(w, w.A, pat, LeadStatus.New, received, w.Me.UserId), received));
        }

        // Received first but released from hold half an hour ago: it waits from the release, so it is the newest, not the oldest.
        var releasedAt = w.Now.AddMinutes(-30);
        mine.Add((await LeadAsync(w, w.A, pat, LeadStatus.New, w.Now.AddHours(-20), w.Me.UserId, releasedAt: releasedAt), releasedAt));
        // Older than all of them, and not mine to answer now.
        var old = w.Now.AddHours(-30);
        var answered = await LeadAsync(w, w.A, pat, LeadStatus.New, old, w.Me.UserId, firstResponseAt: old.AddMinutes(5));
        var working = await LeadAsync(w, w.A, pat, LeadStatus.Working, old, w.Me.UserId);
        var caseys = await LeadAsync(w, w.A, pat, LeadStatus.New, old, w.Casey);
        var nobodys = await LeadAsync(w, w.A, pat, LeadStatus.New, old, null);
        var atB = await LeadAsync(w, w.B, pat, LeadStatus.New, old, w.Me.UserId);
        var deleted = await LeadAsync(w, w.A, pat, LeadStatus.New, old, w.Me.UserId, deleted: true);

        var day = await MyDayAsync(w.Me.Client, w.A);
        var leads = day.GetProperty("newLeads");
        Assert.Equal(13, leads.GetProperty("total").GetInt32());
        var items = leads.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(mine.OrderBy(l => l.Since).ThenBy(l => l.Id).Take(Cap).Select(l => l.Id), items.Select(i => i.GetProperty("leadId").GetGuid()));
        Assert.DoesNotContain(mine[^1].Id, items.Select(i => i.GetProperty("leadId").GetGuid()));
        foreach (var absent in new[] { answered, working, caseys, nobodys, atB, deleted })
            Assert.DoesNotContain(absent, items.Select(i => i.GetProperty("leadId").GetGuid()));

        var first = items[0];
        Assert.Equal(pat, first.GetProperty("customerId").GetGuid());
        Assert.Equal("Pat Sample", first.GetProperty("customerDisplayName").GetString());
        Assert.Equal("Website", first.GetProperty("leadSourceName").GetString());
        Assert.Equal("Sales", first.GetProperty("type").GetString());
        Assert.Equal(w.Now.AddHours(-12), first.GetProperty("waitingSince").GetDateTime().ToUniversalTime(), TimeSpan.FromMilliseconds(5));
    }

    // ---- Waiting for a reply ----

    [Fact]
    public async Task My_day_lists_customers_waiting_for_me_and_not_for_others()
    {
        var w = await WorldAsync("MyDayWaiting");
        var r = await RepliesAsync(w);

        var day = await MyDayAsync(w.Me.Client, w.A);
        var waiting = day.GetProperty("waiting");
        Assert.Equal(2, waiting.GetProperty("total").GetInt32());
        var items = waiting.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([r.MyLead, r.MyLastSent], items.Select(i => i.GetProperty("customerId").GetGuid()));
        Assert.Equal(r.MyLeadId, items[0].GetProperty("leadId").GetGuid());
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("leadId").ValueKind);
        Assert.Equal(["Sms", "Email"], items.Select(i => i.GetProperty("channel").GetString()));
        Assert.Equal(["Avery Sample", "Blake Sample"], items.Select(i => i.GetProperty("customerDisplayName").GetString()));
        Assert.Equal(w.Now.AddHours(-3), items[0].GetProperty("waitingSince").GetDateTime().ToUniversalTime(), TimeSpan.FromMilliseconds(5));

        // Casey's, nobody's and the answered customer are not mine; a salesperson gets no "nobody owns" list.
        Assert.Equal(JsonValueKind.Null, day.GetProperty("unowned").ValueKind);
    }

    [Fact]
    public async Task Replies_nobody_owns_are_for_lead_assign_holders_only()
    {
        var w = await WorldAsync("MyDayUnowned");
        var r = await RepliesAsync(w);

        Assert.Equal(JsonValueKind.Null, (await MyDayAsync(w.Me.Client, w.A)).GetProperty("unowned").ValueKind);

        var manager = await SignInAsync(w.TenantId, "Morgan Example", Manager, w.A);
        var day = await MyDayAsync(manager.Client, w.A);
        var unowned = day.GetProperty("unowned");
        Assert.Equal(1, unowned.GetProperty("total").GetInt32());
        var row = Assert.Single(unowned.GetProperty("items").EnumerateArray());
        Assert.Equal(r.Nobodys, row.GetProperty("customerId").GetGuid());
        Assert.Equal(r.NobodysLeadId, row.GetProperty("leadId").GetGuid());
        Assert.Equal("Dana Sample", row.GetProperty("customerDisplayName").GetString());
        // None of the waiting replies is the manager's own.
        Assert.Equal(0, day.GetProperty("waiting").GetProperty("total").GetInt32());

        // lead.assign at another store does not reach this one.
        var elsewhere = await SignInAsync(w.TenantId, "Quinn Example", Salesperson, w.A);
        await CrmTestData.GrantAsync(Sql, w.TenantId, elsewhere.UserId, Manager, w.B);
        Assert.Equal(JsonValueKind.Null, (await MyDayAsync(elsewhere.Client, w.A)).GetProperty("unowned").ValueKind);
        Assert.Equal(JsonValueKind.Object, (await MyDayAsync(elsewhere.Client, w.B)).GetProperty("unowned").ValueKind);
    }

    // ---- Tasks ----

    [Fact]
    public async Task My_day_tasks_are_mine_due_today_or_overdue_at_every_store()
    {
        var w = await WorldAsync("MyDayTasks", readAtB: true);
        var c = await StoreAsync(w.TenantId, "Third");
        var pat = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", "Sample");
        var leadA = await LeadAsync(w, w.A, pat, LeadStatus.Working, w.Now.AddDays(-3), w.Me.UserId);
        var leadB = await LeadAsync(w, w.B, pat, LeadStatus.Working, w.Now.AddDays(-3), w.Me.UserId);
        var leadC = await LeadAsync(w, c, pat, LeadStatus.Working, w.Now.AddDays(-3), w.Me.UserId);
        var me = w.Me.UserId;

        var present = new List<(Guid Id, DateTime Due)>();
        async Task Present(DateTime due, Guid? customer = null, Guid? lead = null) =>
            present.Add((await TaskAsync(w, me, due, TaskStatus.Open, customer, lead), due));
        await Present(w.Now.AddDays(-2), customer: pat);       // overdue, customer only
        await Present(w.Now.AddHours(3), lead: leadA);          // later today (1:00 PM at the store)
        await Present(w.Now.AddHours(-1), lead: leadB);         // at store B, which I read
        for (var i = 0; i < 9; i++)
            await Present(w.Now.AddDays(-1).AddMinutes(i), customer: pat);

        var absent = new[]
        {
            await TaskAsync(w, me, w.Now.AddDays(1), TaskStatus.Open, pat, null),            // tomorrow
            await TaskAsync(w, me, null, TaskStatus.Open, pat, null),                         // no due date
            await TaskAsync(w, me, w.Now.AddDays(-1), TaskStatus.Completed, pat, null),
            await TaskAsync(w, me, w.Now.AddDays(-1), TaskStatus.Cancelled, pat, null),
            await TaskAsync(w, w.Casey, w.Now.AddDays(-1), TaskStatus.Open, pat, null),       // someone else's
            await TaskAsync(w, me, w.Now.AddDays(-1), TaskStatus.Open, null, leadC),          // a store I do not read
        };

        var tasks = (await MyDayAsync(w.Me.Client, w.A)).GetProperty("tasks");
        Assert.Equal(12, tasks.GetProperty("total").GetInt32());
        var items = tasks.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(present.OrderBy(t => t.Due).Take(Cap).Select(t => t.Id), items.Select(t => t.GetProperty("id").GetGuid()));
        foreach (var id in absent)
            Assert.DoesNotContain(id, items.Select(t => t.GetProperty("id").GetGuid()));
        Assert.All(items, t => Assert.Equal("Riley Example", t.GetProperty("assignedUserDisplayName").GetString()));
        Assert.Equal("Pat Sample", items[0].GetProperty("customerDisplayName").GetString());

        // The selected store does not narrow tasks: store B's My day lists the same ones.
        var atB = (await MyDayAsync(w.Me.Client, w.B)).GetProperty("tasks");
        Assert.Equal(items.Select(t => t.GetProperty("id").GetGuid()), atB.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
    }

    // ---- Appointments ----

    [Fact]
    public async Task My_day_appointments_are_mine_today_at_the_store_without_cancelled()
    {
        var w = await WorldAsync("MyDayAppointments");
        var pat = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", "Sample");
        var me = w.Me.UserId;
        // Now is 10:00 AM at the store.
        var seven = await AppointmentAsync(w, w.A, pat, me, w.Now.AddHours(-3), AppointmentStatus.NoShow);
        var eight = await AppointmentAsync(w, w.A, pat, me, w.Now.AddHours(-2), AppointmentStatus.Showed);
        var nine = await AppointmentAsync(w, w.A, pat, me, w.Now.AddHours(-1), AppointmentStatus.Scheduled);
        var one = await AppointmentAsync(w, w.A, pat, me, w.Now.AddHours(3), AppointmentStatus.Confirmed);
        var absent = new[]
        {
            await AppointmentAsync(w, w.A, pat, me, w.Now.AddHours(1), AppointmentStatus.Cancelled),
            await AppointmentAsync(w, w.A, pat, w.Casey, w.Now.AddHours(2), AppointmentStatus.Scheduled),
            await AppointmentAsync(w, w.B, pat, me, w.Now.AddHours(4), AppointmentStatus.Scheduled),
            await AppointmentAsync(w, w.A, pat, me, w.Now.AddDays(-1), AppointmentStatus.Scheduled),
            await AppointmentAsync(w, w.A, pat, me, w.Now.AddDays(1), AppointmentStatus.Scheduled),
        };

        var appointments = (await MyDayAsync(w.Me.Client, w.A)).GetProperty("appointments");
        Assert.Equal(4, appointments.GetProperty("total").GetInt32());
        var items = appointments.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([seven, eight, nine, one], items.Select(a => a.GetProperty("id").GetGuid()));
        foreach (var id in absent)
            Assert.DoesNotContain(id, items.Select(a => a.GetProperty("id").GetGuid()));
        Assert.All(items, a => Assert.Equal("Riley Example", a.GetProperty("userDisplayName").GetString()));
        Assert.All(items, a => Assert.Equal("Pat Sample", a.GetProperty("customerDisplayName").GetString()));
    }

    // ---- The store's day ----

    [Fact]
    public async Task Today_is_the_store_s_day_across_midnight_UTC()
    {
        // 03:30 UTC two days ahead: in New York the evening before (10:30 PM EST, 11:30 PM EDT), so the dates differ.
        var pinned = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(3).AddMinutes(30), DateTimeKind.Utc);
        var w = await WorldAsync("MyDayMidnight", pinnedUtc: pinned);
        var localToday = DateOnly.FromDateTime(RooftopClock.ToLocal(Zone, pinned));
        Assert.NotEqual(DateOnly.FromDateTime(pinned), localToday);
        var (start, end) = RooftopClock.DayRange(Zone, localToday, localToday);
        var pat = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", "Sample");
        var me = w.Me.UserId;

        // In winter: a task due 04:30Z (11:30 PM Eastern) and an appointment at 01:00Z (8:00 PM Eastern) are today; 05:30Z is tomorrow.
        var lateTask = await TaskAsync(w, me, end.AddMinutes(-30), TaskStatus.Open, pat, null);
        var tomorrowTask = await TaskAsync(w, me, end.AddMinutes(30), TaskStatus.Open, pat, null);
        var evening = await AppointmentAsync(w, w.A, pat, me, start.AddHours(20), AppointmentStatus.Scheduled);
        var afterMidnight = await AppointmentAsync(w, w.A, pat, me, end.AddMinutes(30), AppointmentStatus.Scheduled);

        var day = await MyDayAsync(w.Me.Client, w.A);
        Assert.Equal(localToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), day.GetProperty("today").GetString());
        var tasks = day.GetProperty("tasks").GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(lateTask, tasks);
        Assert.DoesNotContain(tomorrowTask, tasks);
        var appointments = day.GetProperty("appointments").GetProperty("items").EnumerateArray().Select(a => a.GetProperty("id").GetGuid()).ToList();
        Assert.Equal([evening], appointments);
        Assert.DoesNotContain(afterMidnight, appointments);
    }

    [Fact]
    public async Task My_day_at_a_store_without_a_time_zone_still_answers()
    {
        // No time zone anywhere: the lists that need the store's day are null, the others answer.
        var w = await WorldAsync("MyDayNoZone", zone: null);
        var pat = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", "Sample");
        var lead = await LeadAsync(w, w.A, pat, LeadStatus.New, w.Now.AddHours(-1), w.Me.UserId);
        await TaskAsync(w, w.Me.UserId, w.Now.AddHours(-1), TaskStatus.Open, pat, null);

        var day = await MyDayAsync(w.Me.Client, w.A);
        Assert.Equal(JsonValueKind.Null, day.GetProperty("today").ValueKind);
        Assert.Equal(JsonValueKind.Null, day.GetProperty("tasks").ValueKind);
        Assert.Equal(JsonValueKind.Null, day.GetProperty("appointments").ValueKind);
        Assert.Equal(lead, Assert.Single(day.GetProperty("newLeads").GetProperty("items").EnumerateArray()).GetProperty("leadId").GetGuid());
        Assert.Equal(0, day.GetProperty("waiting").GetProperty("total").GetInt32());

        // A store whose own value is unknown does not fall back to the dealership's (as /api/me); the other store uses the dealership's.
        var v = await WorldAsync("MyDayBadZone", readAtB: true, storeAZone: "Mars Standard Time");
        Assert.Equal(JsonValueKind.Null, (await MyDayAsync(v.Me.Client, v.A)).GetProperty("today").ValueKind);
        var atB = await MyDayAsync(v.Me.Client, v.B);
        Assert.Equal(JsonValueKind.String, atB.GetProperty("today").ValueKind);
        Assert.Equal(JsonValueKind.Object, atB.GetProperty("tasks").ValueKind);
    }

    // ---- Scope ----

    [Fact]
    public async Task My_day_for_a_store_outside_scope_is_404()
    {
        var w = await WorldAsync("MyDayScope");
        var other = await CrmTestData.TenantAsync(Sql, "MyDayOther");
        var customersOnlyAtB = await SignInAsync(w.TenantId, "Taylor Sample", Salesperson, w.A);
        await CrmTestData.GrantAsync(Sql, w.TenantId, customersOnlyAtB.UserId, ["customer.read"], w.B);

        foreach (var store in new[] { other.RooftopA, Guid.NewGuid() })
            await ProblemAsync(await w.Me.Client.GetAsync($"/api/crm/my-day?rooftopId={store}"), HttpStatusCode.NotFound, "not-found");
        await ProblemAsync(await customersOnlyAtB.Client.GetAsync($"/api/crm/my-day?rooftopId={w.B}"), HttpStatusCode.NotFound, "not-found");
        foreach (var query in new[] { "", "?rooftopId=", "?rooftopId=abc" })
        {
            var problem = await ProblemAsync(await w.Me.Client.GetAsync("/api/crm/my-day" + query), HttpStatusCode.BadRequest, "validation-failed");
            Assert.Equal("Required: a rooftop id.", problem.GetProperty("errors").GetProperty("rooftopId").GetString());
        }

        // No lead.read anywhere: the permission filter answers first.
        var customersOnly = await SignInAsync(w.TenantId, "Jamie Sample", ["customer.read"], w.A);
        await ProblemAsync(await customersOnly.Client.GetAsync($"/api/crm/my-day?rooftopId={w.A}"), HttpStatusCode.Forbidden, "forbidden");
    }

    // ---- Names and reads ----

    [Fact]
    public async Task My_day_reads_names_once()
    {
        var w = await WorldAsync("MyDayNamesOnce");
        var pat = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", "Sample");
        await TaskAsync(w, w.Me.UserId, w.Now.AddHours(-1), TaskStatus.Open, pat, null);
        await AppointmentAsync(w, w.A, pat, w.Me.UserId, w.Now.AddHours(1), AppointmentStatus.Scheduled);

        _names.Reset();
        var day = await MyDayAsync(w.Me.Client, w.A);
        Assert.Equal(1, day.GetProperty("tasks").GetProperty("total").GetInt32());
        Assert.Equal(1, day.GetProperty("appointments").GetProperty("total").GetInt32());
        var call = Assert.Single(_names.Calls);
        Assert.Equal([w.Me.UserId], call);
    }

    [Fact]
    public async Task My_day_uses_a_fixed_number_of_commands()
    {
        // One row in every list, then twelve: the same statements.
        var sparse = await CommandsAsync(await FilledAsync("MyDaySparse", 1));
        var full = await CommandsAsync(await FilledAsync("MyDayFull", 12));
        Assert.Equal(sparse.Count, full.Count);

        // The handler's own reads: new leads (count, page), waiting (rows, owners), tasks (count, page), appointments (count, page),
        // customer names (leads and replies, tasks, appointments), lead sources: 12 on CRM tables; plus the owners' Active check and the
        // names read on platform.[User]: 14 in all (the store's time zone comes from the settings cache).
        Assert.Equal(12, full.Count(s => s.Contains("[crm].", StringComparison.Ordinal)));
        Assert.Equal(1, full.Count(s => s.Contains("[crm].[LeadSource]", StringComparison.Ordinal)));
        Assert.Equal(3, full.Count(s => s.Contains("FROM [crm].[Customer] AS [c]", StringComparison.Ordinal) && !s.Contains("[crm].[Message]", StringComparison.Ordinal)));
        Assert.Equal(14, full.Count);
    }

    [Fact]
    public async Task Every_list_shows_ten_rows_with_the_total_beyond_them()
    {
        // Twelve rows in each list: ten shown, total twelve; waiting and unowned replies oldest first (row 11 is the oldest).
        var f = await FilledWithIdsAsync("MyDayCaps", 12);
        var day = await MyDayAsync(f.World.Me.Client, f.World.A);
        foreach (var list in new[] { "newLeads", "waiting", "tasks", "appointments" })
        {
            Assert.True(Cap == day.GetProperty(list).GetProperty("items").GetArrayLength(), list);
            Assert.True(12 == day.GetProperty(list).GetProperty("total").GetInt32(), list);
        }

        Assert.Equal(Enumerable.Reverse(f.Mine).Take(Cap),
            day.GetProperty("waiting").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("customerId").GetGuid()));

        var manager = await SignInAsync(f.World.TenantId, "Morgan Example", Manager, f.World.A);
        var unowned = (await MyDayAsync(manager.Client, f.World.A)).GetProperty("unowned");
        Assert.Equal(12, unowned.GetProperty("total").GetInt32());
        Assert.Equal(Enumerable.Reverse(f.Unowned).Take(Cap),
            unowned.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("customerId").GetGuid()));
    }

    [Fact]
    public async Task My_day_answers_Name_unavailable_when_the_key_cannot_be_reached()
    {
        var w = await WorldAsync("MyDayKek");
        var pat = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", "Sample");
        await LeadAsync(w, w.A, pat, LeadStatus.New, w.Now.AddHours(-1), w.Me.UserId);
        await TaskAsync(w, w.Me.UserId, w.Now.AddHours(-1), TaskStatus.Open, pat, null);
        await AppointmentAsync(w, w.A, pat, w.Me.UserId, w.Now.AddHours(1), AppointmentStatus.Scheduled);
        await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, w.TenantId, w.Me.UserId, w.Me.Email, "Riley Example");

        _kek.Unavailable = true;
        var before = _api.Logs.Entries.Count;
        try
        {
            var day = await MyDayAsync(w.Me.Client, w.A);
            var task = Assert.Single(day.GetProperty("tasks").GetProperty("items").EnumerateArray());
            Assert.Equal(Unavailable, task.GetProperty("assignedUserDisplayName").GetString());
            Assert.Equal("Pat Sample", task.GetProperty("customerDisplayName").GetString());
            var appointment = Assert.Single(day.GetProperty("appointments").GetProperty("items").EnumerateArray());
            Assert.Equal(Unavailable, appointment.GetProperty("userDisplayName").GetString());
            var lead = Assert.Single(day.GetProperty("newLeads").GetProperty("items").EnumerateArray());
            Assert.Equal("Pat Sample", lead.GetProperty("customerDisplayName").GetString());
            Assert.Equal("Website", lead.GetProperty("leadSourceName").GetString());
            Assert.Single(_api.Logs.Entries.Skip(before), e => e.Category == typeof(CrmPeopleNames).FullName && e.Level == LogLevel.Warning);
        }
        finally
        {
            _kek.Unavailable = false;
        }
    }

    // ---- Worlds ----

    private sealed record World(Guid TenantId, Guid A, Guid B, SignedInUser Me, Guid Casey, Guid SourceId, DateTime Now);

    /// <summary>
    /// Pins the clock (default: 10:00 AM at the store two days ahead), then stores A and B, the time zone, a source "Website", Casey
    /// Placeholder (Active) and me, Riley Example, a salesperson at A (and a lead reader at B with <paramref name="readAtB"/>).
    /// </summary>
    private async Task<World> WorldAsync(
        string prefix, DateTime? pinnedUtc = null, string? zone = Eastern, bool readAtB = false, string? storeAZone = null)
    {
        var now = _api.Time.GetUtcNow().UtcDateTime;
        if (pinnedUtc is null)
        {
            var date = DateOnly.FromDateTime(RooftopClock.ToLocal(Zone, now)).AddDays(2);
            pinnedUtc = RooftopClock.DayRange(Zone, date, date).fromUtc.AddHours(10);
        }

        if (pinnedUtc.Value > now)
            _api.Time.Advance(pinnedUtc.Value - now);
        var pinned = _api.Time.GetUtcNow().UtcDateTime;

        var (t, a, b) = await CrmTestData.TenantAsync(Sql, prefix);
        var casey = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Casey Placeholder", UserStatus.Active);
        Guid source;
        await using (var db = TenantScope.Create(Sql, t))
        {
            if (zone is not null)
                db.Add(new TenantSetting { TenantId = t, Key = SettingKeysTimeZone, Value = zone });
            if (storeAZone is not null)
                db.Add(new TenantSetting { TenantId = t, RooftopId = a, Key = SettingKeysTimeZone, Value = storeAZone });
            var s = new LeadSource { TenantId = t, Name = "Website", Category = LeadSourceCategory.Internet };
            db.Add(s);
            await db.SaveChangesAsync();
            source = s.Id;
        }

        var me = await SignInAsync(t, "Riley Example", Salesperson, a);
        if (readAtB)
            await CrmTestData.GrantAsync(Sql, t, me.UserId, Salesperson, b);
        return new World(t, a, b, me, casey, source, pinned);
    }

    private const string SettingKeysTimeZone = DealerPlatform.Settings.SettingKeys.TimeZone;

    private record Replies(Guid MyLead, Guid MyLeadId, Guid MyLastSent, Guid Nobodys, Guid NobodysLeadId);

    /// <summary>Replies at store A: mine by my open lead, mine as the last sender, Casey's, nobody's (unassigned lead), and an answered one.</summary>
    private async Task<Replies> RepliesAsync(World w)
    {
        var myLead = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Avery", "Sample");
        var myLeadId = await LeadAsync(w, w.A, myLead, LeadStatus.Working, w.Now.AddDays(-2), w.Me.UserId);
        await InboundAsync(w, myLead, w.A, ContactChannel.Sms, w.Now.AddHours(-3));

        var myLastSent = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Blake", "Sample");
        await OutboundAsync(w, myLastSent, w.A, ContactChannel.Email, w.Now.AddHours(-5), w.Me.UserId);
        await InboundAsync(w, myLastSent, w.A, ContactChannel.Email, w.Now.AddHours(-2));

        var caseys = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Casey", "Customer");
        await LeadAsync(w, w.A, caseys, LeadStatus.New, w.Now.AddDays(-2), w.Casey);
        await InboundAsync(w, caseys, w.A, ContactChannel.Sms, w.Now.AddHours(-4));

        var nobodys = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Dana", "Sample");
        var nobodysLead = await LeadAsync(w, w.A, nobodys, LeadStatus.New, w.Now.AddDays(-2), null);
        await InboundAsync(w, nobodys, w.A, ContactChannel.Sms, w.Now.AddHours(-6));

        var answered = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Emery", "Sample");
        await LeadAsync(w, w.A, answered, LeadStatus.Working, w.Now.AddDays(-2), w.Me.UserId);
        await InboundAsync(w, answered, w.A, ContactChannel.Sms, w.Now.AddHours(-4));
        await OutboundAsync(w, answered, w.A, ContactChannel.Sms, w.Now.AddHours(-1), w.Me.UserId);
        return new Replies(myLead, myLeadId, myLastSent, nobodys, nobodysLead);
    }

    private sealed record Filled(World World, List<Guid> Mine, List<Guid> Unowned);

    /// <summary>
    /// <paramref name="n"/> rows in each of my lists at store A (new leads, waiting replies, tasks, appointments), and <paramref name="n"/>
    /// replies nobody owns there (an unassigned open lead and a newer inbound text). Row i is older than row i - 1 in every list.
    /// </summary>
    private async Task<World> FilledAsync(string prefix, int n) => (await FilledWithIdsAsync(prefix, n)).World;

    private async Task<Filled> FilledWithIdsAsync(string prefix, int n)
    {
        var w = await WorldAsync(prefix);
        List<Guid> mine = [], unowned = [];
        for (var i = 0; i < n; i++)
        {
            var customer = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Pat", $"Sample {i:D2}");
            await LeadAsync(w, w.A, customer, LeadStatus.New, w.Now.AddHours(-1).AddMinutes(-i), w.Me.UserId);
            await InboundAsync(w, customer, w.A, ContactChannel.Sms, w.Now.AddMinutes(-30 - i));
            await TaskAsync(w, w.Me.UserId, w.Now.AddMinutes(-i), TaskStatus.Open, customer, null);
            await AppointmentAsync(w, w.A, customer, w.Me.UserId, w.Now.AddMinutes(10 * i), AppointmentStatus.Scheduled);
            mine.Add(customer);

            var nobodys = await CrmTestData.CustomerAsync(Sql, w.TenantId, "Lee", $"Placeholder {i:D2}");
            await LeadAsync(w, w.A, nobodys, LeadStatus.New, w.Now.AddDays(-1), null);
            await InboundAsync(w, nobodys, w.A, ContactChannel.Sms, w.Now.AddMinutes(-60 - i));
            unowned.Add(nobodys);
        }

        return new Filled(w, mine, unowned);
    }

    /// <summary>The statements one My day answer makes, after a first call has warmed the caches.</summary>
    private async Task<List<string>> CommandsAsync(World w)
    {
        var warm = await MyDayAsync(w.Me.Client, w.A);
        Assert.True(warm.GetProperty("waiting").GetProperty("total").GetInt32() > 0);
        _statements.Start();
        await MyDayAsync(w.Me.Client, w.A);
        return _statements.Stop();
    }

    private async Task<Guid> StoreAsync(Guid tenantId, string name)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var store = new Rooftop { Id = Guid.NewGuid(), TenantId = tenantId, Name = name, DealerCode = "D-" + Guid.NewGuid().ToString("N")[..8] };
        db.Add(store);
        await db.SaveChangesAsync();
        return store.Id;
    }

    private async Task<Guid> LeadAsync(
        World w, Guid store, Guid customer, LeadStatus status, DateTime receivedAt, Guid? assignee, DateTime? firstResponseAt = null,
        DateTime? releasedAt = null, bool deleted = false)
    {
        await using var db = TenantScope.Create(Sql, w.TenantId);
        var lead = new Lead
        {
            TenantId = w.TenantId, RooftopId = store, CustomerId = customer, LeadSourceId = w.SourceId, Type = LeadType.Sales, Status = status,
            ReceivedAt = receivedAt, AssignedUserId = assignee, FirstResponseAt = firstResponseAt, ReleasedAt = releasedAt, IsDeleted = deleted,
        };
        db.Add(lead);
        await db.SaveChangesAsync();
        return lead.Id;
    }

    private async Task<Guid> TaskAsync(World w, Guid assignee, DateTime? due, TaskStatus status, Guid? customer, Guid? lead)
    {
        await using var db = TenantScope.Create(Sql, w.TenantId);
        var task = new CrmTask
        {
            TenantId = w.TenantId, AssignedUserId = assignee, Title = "Call back about the trade-in", DueAt = due, Type = TaskType.Call,
            Priority = TaskPriority.Normal, Status = status, CompletedAt = status == TaskStatus.Completed ? w.Now.AddDays(-1) : null,
            CustomerId = customer, LeadId = lead,
        };
        db.Add(task);
        await db.SaveChangesAsync();
        return task.Id;
    }

    private async Task<Guid> AppointmentAsync(World w, Guid store, Guid customer, Guid? user, DateTime start, AppointmentStatus status)
    {
        await using var db = TenantScope.Create(Sql, w.TenantId);
        var appointment = new Appointment
        {
            TenantId = w.TenantId, RooftopId = store, CustomerId = customer, Type = AppointmentType.Sales, ScheduledStart = start,
            ScheduledEnd = start.AddMinutes(30), UserId = user, Status = status,
        };
        db.Add(appointment);
        await db.SaveChangesAsync();
        return appointment.Id;
    }

    private Task InboundAsync(World w, Guid customer, Guid store, ContactChannel channel, DateTime at) =>
        MessageAsync(w, customer, store, channel, at, null, Direction.Inbound);

    private Task OutboundAsync(World w, Guid customer, Guid store, ContactChannel channel, DateTime at, Guid sender) =>
        MessageAsync(w, customer, store, channel, at, sender, Direction.Outbound);

    /// <summary>A message in the customer's conversation at the store (made when missing), stamped with <paramref name="sender"/>.</summary>
    private async Task MessageAsync(World w, Guid customer, Guid store, ContactChannel channel, DateTime at, Guid? sender, Direction direction)
    {
        await using var db = TenantScope.Create(Sql, w.TenantId, sender);
        var conversation = await db.Set<Conversation>().SingleOrDefaultAsync(c => c.CustomerId == customer && c.Channel == channel && c.RooftopId == store);
        if (conversation is null)
        {
            conversation = new Conversation { TenantId = w.TenantId, CustomerId = customer, Channel = channel, RooftopId = store, LastMessageAt = at };
            db.Add(conversation);
        }
        else if (conversation.LastMessageAt is null || conversation.LastMessageAt < at)
        {
            conversation.LastMessageAt = at;
        }

        db.Add(new Message
        {
            TenantId = w.TenantId, ConversationId = conversation.Id, Direction = direction, Body = "Thanks, see you soon.",
            DeliveryStatus = direction == Direction.Inbound ? DeliveryStatus.Received : DeliveryStatus.Delivered, SentAt = at,
            Purpose = direction == Direction.Outbound ? MessagePurpose.Conversational : null, CountsAsResponse = true,
        });
        await db.SaveChangesAsync();
    }

    private async Task<SignedInUser> SignInAsync(Guid tenantId, string name, string[] permissions, Guid store)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time, displayName: name);
        await CrmTestData.GrantAsync(Sql, tenantId, user.UserId, permissions, store);
        return user;
    }

    private static async Task<JsonElement> MyDayAsync(HttpClient client, Guid store) =>
        await JsonAsync(await client.GetAsync($"/api/crm/my-day?rooftopId={store}"), HttpStatusCode.OK);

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
}

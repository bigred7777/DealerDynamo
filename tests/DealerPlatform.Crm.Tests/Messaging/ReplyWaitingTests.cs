using System.Data.Common;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DealerPlatform.Crm.Tests.Messaging;

/// <summary>
/// CRM daily work Task 5 (design 6.7, rulings of 19 Dec 2026): which customers at a store are waiting for a reply and whose reply each one
/// is (<see cref="ReplyWaiting"/>). Data is written straight to the tables (a person's message carries their audit stamp); the clock is
/// fixed. Made-up people and customers.
/// </summary>
[Collection("platform")]
public sealed class ReplyWaitingTests(PlatformFixture platform)
{
    private static readonly DateTime Now = new(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
    private static readonly TimeProvider Clock = new FixedTime(Now);

    private SqlServerFixture Sql => platform.Sql;

    // ---- When a customer is waiting ----

    [Fact]
    public async Task A_reply_with_no_answer_is_waiting_since_the_reply()
    {
        var w = await WorldAsync("WaitReply");
        var pat = await CustomerAsync(w);
        var lead = await LeadAsync(w, pat, w.A, LeadStatus.New, Now.AddDays(-2), w.Casey);
        await InboundAsync(w, pat, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await InboundAsync(w, pat, w.A, ContactChannel.Sms, Now.AddHours(-1));

        var row = Assert.Single(await ListAsync(w, w.A));
        Assert.Equal(new WaitingReply(pat, ContactChannel.Sms, Now.AddHours(-1), w.Casey, lead), row);
        Assert.Equal(DateTimeKind.Utc, row.WaitingSince.Kind);
        Assert.Empty(await ListAsync(w, w.B));
    }

    [Fact]
    public async Task A_person_s_text_or_email_from_the_store_answers()
    {
        var w = await WorldAsync("WaitAnswered");
        // A text answered by an email, and an email answered by a text: either channel answers the other.
        var byEmail = await CustomerAsync(w);
        await InboundAsync(w, byEmail, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await OutboundAsync(w, byEmail, w.A, ContactChannel.Email, Now.AddHours(-2), w.Casey);
        var byText = await CustomerAsync(w);
        await InboundAsync(w, byText, w.A, ContactChannel.Email, Now.AddHours(-3));
        await OutboundAsync(w, byText, w.A, ContactChannel.Sms, Now.AddHours(-2), w.Casey);
        // Still queued (not yet sent, not failed): the person has answered.
        var queued = await CustomerAsync(w);
        await InboundAsync(w, queued, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await OutboundAsync(w, queued, w.A, ContactChannel.Sms, Now.AddHours(-2), w.Casey, status: DeliveryStatus.Queued);
        // An answer at the very same instant answers.
        var tie = await CustomerAsync(w);
        await InboundAsync(w, tie, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await OutboundAsync(w, tie, w.A, ContactChannel.Sms, Now.AddHours(-3), w.Casey);
        // An answer sent before the reply does not.
        var before = await CustomerAsync(w);
        await OutboundAsync(w, before, w.A, ContactChannel.Sms, Now.AddHours(-4), w.Casey);
        await InboundAsync(w, before, w.A, ContactChannel.Sms, Now.AddHours(-3));

        Assert.Equal([before], (await ListAsync(w, w.A)).Select(r => r.CustomerId));
    }

    [Fact]
    public async Task A_logged_call_note_visit_or_hand_logged_text_answers_at_any_store()
    {
        var w = await WorldAsync("WaitLogged");
        var leadB = Guid.Empty;
        var answered = new List<Guid>();
        foreach (var (kind, direction) in new (ActivityKind, Direction?)[]
                 {
                     (ActivityKind.Call, Direction.Outbound), (ActivityKind.Call, Direction.Inbound), (ActivityKind.Email, Direction.Outbound),
                     (ActivityKind.Sms, Direction.Outbound), (ActivityKind.Note, null), (ActivityKind.Visit, Direction.Inbound),
                 })
        {
            var customer = await CustomerAsync(w);
            await InboundAsync(w, customer, w.A, ContactChannel.Sms, Now.AddHours(-3));
            await ActivityAsync(w, customer, kind, direction, Now.AddHours(-2), w.Casey);
            answered.Add(customer);
        }

        // Logged on the customer's lead at the other store.
        var elsewhere = await CustomerAsync(w);
        leadB = await LeadAsync(w, elsewhere, w.B, LeadStatus.Working, Now.AddDays(-1), w.Morgan);
        await InboundAsync(w, elsewhere, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await ActivityAsync(w, elsewhere, ActivityKind.Call, Direction.Outbound, Now.AddHours(-2), w.Morgan, lead: leadB);
        // A lead status change written by a person (LeadService's note: Kind Note, no direction, the person's id).
        var status = await CustomerAsync(w);
        var leadA = await LeadAsync(w, status, w.A, LeadStatus.Lost, Now.AddDays(-1), w.Casey);
        await InboundAsync(w, status, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await ActivityAsync(w, status, ActivityKind.Note, null, Now.AddHours(-2), w.Casey, lead: leadA, body: "Status changed from Working to Lost.");
        // Logged after the reply but for a call made before it (OccurredAt decides): still waiting.
        var backdated = await CustomerAsync(w);
        await InboundAsync(w, backdated, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await ActivityAsync(w, backdated, ActivityKind.Call, Direction.Outbound, Now.AddHours(-4), w.Casey);

        Assert.Equal([backdated], (await ListAsync(w, w.A)).Select(r => r.CustomerId));
    }

    [Fact]
    public async Task Automated_reminder_campaign_and_failed_messages_do_not_answer()
    {
        var w = await WorldAsync("WaitAutomated");
        var waiting = new List<Guid>();
        async Task Case(Func<Guid, Task> answer)
        {
            var customer = await CustomerAsync(w);
            await InboundAsync(w, customer, w.A, ContactChannel.Sms, Now.AddHours(-3));
            await answer(customer);
            waiting.Add(customer);
        }

        // Each stamped with a person (as a job run in a person's request would be): the purpose, not the stamp, decides.
        await Case(c => OutboundAsync(w, c, w.A, ContactChannel.Sms, Now.AddHours(-2), w.Casey, purpose: MessagePurpose.Automated));
        await Case(c => OutboundAsync(w, c, w.A, ContactChannel.Email, Now.AddHours(-2), w.Casey, purpose: MessagePurpose.Marketing));
        await Case(c => OutboundAsync(w, c, w.A, ContactChannel.Sms, Now.AddHours(-2), w.Casey, purpose: MessagePurpose.Transactional, counts: false));
        await Case(c => OutboundAsync(w, c, w.A, ContactChannel.Sms, Now.AddHours(-2), w.Casey, status: DeliveryStatus.Failed));
        // Constructed rows that pin the other two conditions of a person's answer.
        await Case(c => OutboundAsync(w, c, w.A, ContactChannel.Sms, Now.AddHours(-2), w.Casey, counts: false));
        await Case(c => OutboundAsync(w, c, w.A, ContactChannel.Sms, Now.AddHours(-2), sender: null));
        // A person's message from the other store does not answer a reply at this one.
        await Case(c => OutboundAsync(w, c, w.B, ContactChannel.Sms, Now.AddHours(-2), w.Morgan));

        Assert.Equal(waiting.Order(), (await ListAsync(w, w.A)).Select(r => r.CustomerId).Order());
    }

    [Fact]
    public async Task Completing_a_task_and_system_notes_do_not_answer()
    {
        var w = await WorldAsync("WaitSystem");
        var customer = await CustomerAsync(w);
        var lead = await LeadAsync(w, customer, w.A, LeadStatus.Working, Now.AddDays(-1), w.Casey);
        await InboundAsync(w, customer, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await ActivityAsync(w, customer, ActivityKind.TaskCompleted, null, Now.AddHours(-2), w.Casey, lead: lead, body: "Task completed: Call back");
        // The system's notes: a failed send, an opt-out, the SLA, and a lead's intake comments (written with a direction, by nobody).
        await ActivityAsync(w, customer, ActivityKind.Note, null, Now.AddHours(-2), null, lead: lead, outcome: MessageService.FailedOutcome);
        await ActivityAsync(w, customer, ActivityKind.Note, null, Now.AddHours(-2), null, outcome: InboundMessageService.OptOutNoteOutcome);
        await ActivityAsync(w, customer, ActivityKind.Note, null, Now.AddHours(-2), null, lead: lead, outcome: DealerPlatform.Crm.Handlers.LeadSlaJobHandler.BreachedOutcome);
        await ActivityAsync(w, customer, ActivityKind.Note, Direction.Inbound, Now.AddHours(-2), null, lead: lead, body: "Looking for a truck.");

        Assert.Equal([customer], (await ListAsync(w, w.A)).Select(r => r.CustomerId));
    }

    [Fact]
    public async Task A_newer_reply_after_an_answer_waits_again()
    {
        var w = await WorldAsync("WaitAgain");
        var again = await CustomerAsync(w);
        await InboundAsync(w, again, w.A, ContactChannel.Sms, Now.AddHours(-5));
        await OutboundAsync(w, again, w.A, ContactChannel.Sms, Now.AddHours(-4), w.Casey);
        await InboundAsync(w, again, w.A, ContactChannel.Email, Now.AddHours(-3));
        // Two channels: the newest message (the email) decides the row and its channel; an older text is not a row of its own.
        var channels = await CustomerAsync(w);
        await InboundAsync(w, channels, w.A, ContactChannel.Email, Now.AddHours(-6));
        await InboundAsync(w, channels, w.A, ContactChannel.Sms, Now.AddHours(-2));
        // A person's answer that failed after the reply: waiting since the reply.
        var failed = await CustomerAsync(w);
        await InboundAsync(w, failed, w.A, ContactChannel.Sms, Now.AddHours(-1));
        await OutboundAsync(w, failed, w.A, ContactChannel.Sms, Now.AddMinutes(-30), w.Casey, status: DeliveryStatus.Failed);

        var rows = await ListAsync(w, w.A);
        Assert.Equal(
            [(again, ContactChannel.Email, Now.AddHours(-3)), (channels, ContactChannel.Sms, Now.AddHours(-2)), (failed, ContactChannel.Sms, Now.AddHours(-1))],
            rows.Select(r => (r.CustomerId, r.Channel, r.WaitingSince)));
    }

    // ---- Whose reply it is ----

    [Fact]
    public async Task Owner_is_the_newest_open_lead_s_assignee_else_the_last_sender_else_nobody()
    {
        var w = await WorldAsync("WaitOwner");
        // The newest open lead (Working counts) beats an older open one, a newer Lost one, a lead at the other store and the last sender.
        var withLead = await CustomerAsync(w, owner: w.Riley);
        await LeadAsync(w, withLead, w.A, LeadStatus.New, Now.AddDays(-5), w.Riley);
        var newest = await LeadAsync(w, withLead, w.A, LeadStatus.Working, Now.AddDays(-3), w.Casey);
        await LeadAsync(w, withLead, w.A, LeadStatus.Lost, Now.AddDays(-1), w.Riley);
        await LeadAsync(w, withLead, w.B, LeadStatus.New, Now.AddHours(-12), w.Morgan);
        await OutboundAsync(w, withLead, w.A, ContactChannel.Sms, Now.AddHours(-5), w.Riley);
        await InboundAsync(w, withLead, w.A, ContactChannel.Sms, Now.AddHours(-3));

        // No open lead at the store: the person who last wrote from it; a later failed message by someone else and a store B message
        // do not count; the customer's owner field is ignored.
        var bySender = await CustomerAsync(w, owner: w.Riley);
        await LeadAsync(w, bySender, w.A, LeadStatus.Converted, Now.AddDays(-2), w.Riley);
        await LeadAsync(w, bySender, w.B, LeadStatus.Working, Now.AddDays(-2), w.Morgan);
        await OutboundAsync(w, bySender, w.A, ContactChannel.Email, Now.AddHours(-9), w.Riley);
        await OutboundAsync(w, bySender, w.A, ContactChannel.Sms, Now.AddHours(-8), w.Casey);
        await OutboundAsync(w, bySender, w.A, ContactChannel.Sms, Now.AddHours(-7), w.Riley, status: DeliveryStatus.Failed);
        await OutboundAsync(w, bySender, w.A, ContactChannel.Sms, Now.AddHours(-6), w.Riley, purpose: MessagePurpose.Automated);
        await OutboundAsync(w, bySender, w.B, ContactChannel.Sms, Now.AddHours(-5), w.Morgan);
        await InboundAsync(w, bySender, w.A, ContactChannel.Sms, Now.AddHours(-3));

        // Nobody wrote and there is no open lead: nobody (the owner field is still ignored).
        var nobody = await CustomerAsync(w, owner: w.Riley);
        await InboundAsync(w, nobody, w.A, ContactChannel.Email, Now.AddHours(-3));

        var rows = (await ListAsync(w, w.A)).ToDictionary(r => r.CustomerId);
        Assert.Equal((w.Casey, newest), (rows[withLead].OwnerUserId, rows[withLead].OpenLeadId));
        Assert.Equal((w.Casey, (Guid?)null), (rows[bySender].OwnerUserId, rows[bySender].OpenLeadId));
        Assert.Equal(((Guid?)null, (Guid?)null), (rows[nobody].OwnerUserId, rows[nobody].OpenLeadId));
        Assert.Equal(w.Casey, await OwnerAsync(w, withLead, w.A));
        Assert.Equal(w.Casey, await OwnerAsync(w, bySender, w.A));
        Assert.Null(await OwnerAsync(w, nobody, w.A));
        // At store B the rule reads store B only.
        Assert.Equal(w.Morgan, await OwnerAsync(w, withLead, w.B));
        Assert.Equal(w.Morgan, await OwnerAsync(w, bySender, w.B));
    }

    [Fact]
    public async Task An_open_lead_with_no_assignee_means_nobody_owns_the_reply()
    {
        var w = await WorldAsync("WaitUnassigned");
        var customer = await CustomerAsync(w);
        await LeadAsync(w, customer, w.A, LeadStatus.Working, Now.AddDays(-4), w.Riley);
        var newest = await LeadAsync(w, customer, w.A, LeadStatus.New, Now.AddDays(-1), null);
        await OutboundAsync(w, customer, w.A, ContactChannel.Sms, Now.AddHours(-5), w.Casey);
        await InboundAsync(w, customer, w.A, ContactChannel.Sms, Now.AddHours(-3));

        var row = Assert.Single(await ListAsync(w, w.A));
        Assert.Equal(((Guid?)null, (Guid?)newest), (row.OwnerUserId, row.OpenLeadId));
        Assert.Null(await OwnerAsync(w, customer, w.A));
    }

    [Fact]
    public async Task A_lead_assigned_after_the_reply_moves_the_reply_to_the_new_assignee()
    {
        var w = await WorldAsync("WaitReassigned");
        var customer = await CustomerAsync(w);
        var lead = await LeadAsync(w, customer, w.A, LeadStatus.New, Now.AddDays(-1), null);
        await InboundAsync(w, customer, w.A, ContactChannel.Sms, Now.AddHours(-3));
        Assert.Null(Assert.Single(await ListAsync(w, w.A)).OwnerUserId);

        await using (var db = Scope(w))
            await db.Set<Lead>().Where(l => l.Id == lead).ExecuteUpdateAsync(u => u.SetProperty(l => l.AssignedUserId, w.Casey));
        Assert.Equal(w.Casey, Assert.Single(await ListAsync(w, w.A)).OwnerUserId);
        Assert.Equal(w.Casey, await OwnerAsync(w, customer, w.A));
    }

    [Fact]
    public async Task A_deactivated_owner_leaves_the_reply_to_nobody()
    {
        var w = await WorldAsync("WaitDisabled");
        var assignedToDana = await CustomerAsync(w);
        await LeadAsync(w, assignedToDana, w.A, LeadStatus.Working, Now.AddDays(-1), w.Dana);
        await InboundAsync(w, assignedToDana, w.A, ContactChannel.Sms, Now.AddHours(-3));
        var writtenByDana = await CustomerAsync(w);
        await OutboundAsync(w, writtenByDana, w.A, ContactChannel.Sms, Now.AddHours(-5), w.Dana);
        await InboundAsync(w, writtenByDana, w.A, ContactChannel.Sms, Now.AddHours(-3));

        Assert.All(await ListAsync(w, w.A), r => Assert.Null(r.OwnerUserId));
        Assert.Equal(2, (await ListAsync(w, w.A)).Count);
        Assert.Null(await OwnerAsync(w, assignedToDana, w.A));
        Assert.Null(await OwnerAsync(w, writtenByDana, w.A));
    }

    // ---- Scope, window and cost ----

    [Fact]
    public async Task Replies_at_another_store_are_not_listed()
    {
        var w = await WorldAsync("WaitStores");
        var atB = await CustomerAsync(w);
        await InboundAsync(w, atB, w.B, ContactChannel.Sms, Now.AddHours(-3));
        var deleted = await CustomerAsync(w);
        await InboundAsync(w, deleted, w.A, ContactChannel.Sms, Now.AddHours(-3));
        await using (var db = Scope(w))
            await db.Set<Customer>().Where(c => c.Id == deleted).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsDeleted, true));
        // A conversation with no store (older data) belongs to no store's list.
        var noStore = await CustomerAsync(w);
        await using (var db = Scope(w))
        {
            var conversation = new Conversation { TenantId = w.TenantId, CustomerId = noStore, Channel = ContactChannel.Sms, RooftopId = null, LastMessageAt = Now.AddHours(-3) };
            db.Add(conversation);
            db.Add(new Message
            {
                TenantId = w.TenantId, ConversationId = conversation.Id, Direction = Direction.Inbound, Body = "Is it still for sale?",
                DeliveryStatus = DeliveryStatus.Received, SentAt = Now.AddHours(-3),
            });
            await db.SaveChangesAsync();
        }

        Assert.Empty(await ListAsync(w, w.A));
        Assert.Equal([atB], (await ListAsync(w, w.B)).Select(r => r.CustomerId));
    }

    [Fact]
    public async Task Replies_older_than_the_window_are_not_listed_but_the_push_still_names_the_owner()
    {
        var w = await WorldAsync("WaitWindow");
        var recent = await CustomerAsync(w);
        await LeadAsync(w, recent, w.A, LeadStatus.Working, Now.AddDays(-120), w.Casey);
        await InboundAsync(w, recent, w.A, ContactChannel.Sms, Now.AddDays(-89));
        var stale = await CustomerAsync(w);
        await LeadAsync(w, stale, w.A, LeadStatus.Working, Now.AddDays(-120), w.Casey);
        await InboundAsync(w, stale, w.A, ContactChannel.Sms, Now.AddDays(-91));
        // The conversation is recent (an automated text went out yesterday), but the customer's reply is not: stale, not waiting.
        var staleReply = await CustomerAsync(w);
        await InboundAsync(w, staleReply, w.A, ContactChannel.Sms, Now.AddDays(-91));
        await OutboundAsync(w, staleReply, w.A, ContactChannel.Sms, Now.AddDays(-1), w.Casey, purpose: MessagePurpose.Automated);

        Assert.Equal(TimeSpan.FromDays(90), ReplyWaiting.Window);
        Assert.Equal([recent], (await ListAsync(w, w.A)).Select(r => r.CustomerId));
        Assert.Equal(w.Casey, await OwnerAsync(w, stale, w.A));
    }

    [Fact]
    public async Task Listing_uses_a_fixed_number_of_queries_and_the_push_names_the_same_owners()
    {
        var w = await WorldAsync("WaitQueries");
        var expected = new HashSet<Guid>();
        await using (var db = Scope(w))
        {
            for (var i = 0; i < 50; i++)
            {
                var customer = new Customer { TenantId = w.TenantId, Type = CustomerType.Individual, FirstName = "Pat", LastName = $"Sample {i:D2}" };
                db.Add(customer);
                // A mix: an assigned open lead, an unassigned one, a disabled assignee, or no lead (then the last sender, or nobody).
                Guid? assignee = (i % 5) switch { 0 => w.Casey, 1 => null, 2 => w.Dana, _ => Guid.Empty };
                if (assignee != Guid.Empty)
                    db.Add(new Lead
                    {
                        TenantId = w.TenantId, RooftopId = w.A, CustomerId = customer.Id, LeadSourceId = w.SourceId, Type = LeadType.Sales,
                        Status = LeadStatus.New, ReceivedAt = Now.AddDays(-2), AssignedUserId = assignee,
                    });
                var conversation = new Conversation { TenantId = w.TenantId, CustomerId = customer.Id, Channel = ContactChannel.Sms, RooftopId = w.A, LastMessageAt = Now.AddMinutes(-i) };
                db.Add(conversation);
                db.Add(new Message
                {
                    TenantId = w.TenantId, ConversationId = conversation.Id, Direction = Direction.Inbound, Body = "Hello",
                    DeliveryStatus = DeliveryStatus.Received, SentAt = Now.AddMinutes(-i),
                });
                expected.Add(customer.Id);
            }

            await db.SaveChangesAsync();
        }

        // Answers written by people for every fourth customer with no lead (i % 5 == 3): Riley wrote first.
        var noLead = (await ListAsync(w, w.A)).Where(r => r.OpenLeadId is null).Select(r => r.CustomerId).ToList();
        foreach (var customer in noLead.Take(5))
            await OutboundAsync(w, customer, w.A, ContactChannel.Sms, Now.AddHours(-5), w.Riley);

        var recorder = new StatementRecorder();
        IReadOnlyList<WaitingReply> rows;
        await using (var db = Scope(w, recorder))
            rows = await ReplyWaiting.AtRooftopAsync(db, w.A, Clock, default);

        Assert.Equal(expected.Order(), rows.Select(r => r.CustomerId).Order());
        // Three statements: the waiting rows, their owners (from the ids read, as one parameter: the waiting query is not run again,
        // Task 5 review m2), then which owners are Active.
        Assert.Equal(3, recorder.Statements.Count);
        Assert.Contains("OPENJSON", recorder.Statements[1], StringComparison.Ordinal);
        Assert.DoesNotContain("MAX(", recorder.Statements[1], StringComparison.Ordinal);
        Assert.Contains(rows, r => r.OwnerUserId == w.Casey);
        Assert.Contains(rows, r => r.OwnerUserId == w.Riley);
        Assert.Contains(rows, r => r.OwnerUserId is null && r.OpenLeadId is not null);
        Assert.Contains(rows, r => r.OwnerUserId is null && r.OpenLeadId is null);
        Assert.DoesNotContain(rows, r => r.OwnerUserId == w.Dana);
        // Oldest first.
        Assert.Equal(rows.OrderBy(r => r.WaitingSince).ThenBy(r => r.CustomerId).Select(r => r.CustomerId), rows.Select(r => r.CustomerId));

        // The push's addressee is the list's owner, customer by customer.
        foreach (var row in rows)
            Assert.Equal(row.OwnerUserId, await OwnerAsync(w, row.CustomerId, w.A));
    }

    [Fact]
    public async Task Soft_deleted_leads_and_messages_are_ignored_by_the_list_and_the_push()
    {
        // Task 5 review I1: the push's owner query keeps every soft-delete filter, so it names the list's owner.
        var w = await WorldAsync("WaitDeleted");
        // An older live open lead (Casey) and a newer deleted open lead (Riley): Casey's.
        var withLeads = await CustomerAsync(w);
        var live = await LeadAsync(w, withLeads, w.A, LeadStatus.New, Now.AddDays(-3), w.Casey);
        var deletedLead = await LeadAsync(w, withLeads, w.A, LeadStatus.Working, Now.AddDays(-1), w.Riley);
        await InboundAsync(w, withLeads, w.A, ContactChannel.Sms, Now.AddHours(-1));
        // No lead: an older live answer by Riley and a newer deleted answer by Casey: Riley's.
        var bySender = await CustomerAsync(w);
        await OutboundAsync(w, bySender, w.A, ContactChannel.Sms, Now.AddHours(-6), w.Riley);
        await OutboundAsync(w, bySender, w.A, ContactChannel.Sms, Now.AddHours(-5), w.Casey);
        await InboundAsync(w, bySender, w.A, ContactChannel.Sms, Now.AddHours(-2));
        await using (var db = Scope(w))
        {
            await db.Set<Lead>().Where(l => l.Id == deletedLead).ExecuteUpdateAsync(u => u.SetProperty(l => l.IsDeleted, true));
            var conversation = await db.Set<Conversation>().Where(c => c.CustomerId == bySender && c.RooftopId == w.A).Select(c => c.Id).SingleAsync();
            var newest = await db.Set<Message>().Where(m => m.ConversationId == conversation && m.Direction == Direction.Outbound)
                .OrderByDescending(m => m.SentAt).Select(m => m.Id).FirstAsync();
            await db.Set<Message>().Where(m => m.Id == newest).ExecuteUpdateAsync(u => u.SetProperty(m => m.IsDeleted, true));
        }

        var rows = (await ListAsync(w, w.A)).ToDictionary(r => r.CustomerId);
        Assert.Equal((Guid?)w.Casey, rows[withLeads].OwnerUserId);
        Assert.Equal((Guid?)live, rows[withLeads].OpenLeadId);
        Assert.Equal((Guid?)w.Riley, rows[bySender].OwnerUserId);
        foreach (var row in rows.Values)
            Assert.Equal(row.OwnerUserId, await OwnerAsync(w, row.CustomerId, w.A));
    }

    // ---- Seeds ----

    private sealed record World(Guid TenantId, Guid A, Guid B, Guid Casey, Guid Riley, Guid Morgan, Guid Dana, Guid SourceId);

    /// <summary>Stores A and B; Casey Placeholder and Riley Example (Active), Morgan Sample (Active, store B), Dana Sample (Disabled).</summary>
    private async Task<World> WorldAsync(string prefix)
    {
        var (t, a, b) = await CrmTestData.TenantAsync(Sql, prefix);
        var casey = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Casey Placeholder", UserStatus.Active);
        var riley = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Riley Example", UserStatus.Active);
        var morgan = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Morgan Sample", UserStatus.Active);
        var dana = await TestPeople.AddAsync(Sql, t, TestSignIn.NewEmail(), "Dana Sample", UserStatus.Disabled);
        await using var db = TenantScope.Create(Sql, t);
        var source = new LeadSource { TenantId = t, Name = "Website", Category = LeadSourceCategory.Internet };
        db.Add(source);
        await db.SaveChangesAsync();
        return new World(t, a, b, casey, riley, morgan, dana, source.Id);
    }

    private async Task<Guid> CustomerAsync(World w, Guid? owner = null)
    {
        await using var db = Scope(w);
        var customer = new Customer { TenantId = w.TenantId, Type = CustomerType.Individual, FirstName = "Jordan", LastName = "Sample", OwnerUserId = owner };
        db.Add(customer);
        await db.SaveChangesAsync();
        return customer.Id;
    }

    private async Task<Guid> LeadAsync(World w, Guid customer, Guid store, LeadStatus status, DateTime receivedAt, Guid? assignee)
    {
        await using var db = Scope(w);
        var lead = new Lead
        {
            TenantId = w.TenantId, RooftopId = store, CustomerId = customer, LeadSourceId = w.SourceId, Type = LeadType.Sales, Status = status,
            ReceivedAt = receivedAt, AssignedUserId = assignee,
        };
        db.Add(lead);
        await db.SaveChangesAsync();
        return lead.Id;
    }

    private Task InboundAsync(World w, Guid customer, Guid store, ContactChannel channel, DateTime at) =>
        MessageAsync(w, customer, store, channel, at, null, Direction.Inbound, null, DeliveryStatus.Received, true);

    private Task OutboundAsync(
        World w, Guid customer, Guid store, ContactChannel channel, DateTime at, Guid? sender, MessagePurpose purpose = MessagePurpose.Conversational,
        DeliveryStatus status = DeliveryStatus.Delivered, bool counts = true) =>
        MessageAsync(w, customer, store, channel, at, sender, Direction.Outbound, purpose, status, counts);

    /// <summary>A message in the customer's conversation at the store (made when missing), stamped with <paramref name="sender"/>.</summary>
    private async Task MessageAsync(
        World w, Guid customer, Guid store, ContactChannel channel, DateTime at, Guid? sender, Direction direction, MessagePurpose? purpose,
        DeliveryStatus status, bool counts)
    {
        await using var db = Scope(w, user: sender);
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
            TenantId = w.TenantId, ConversationId = conversation.Id, Direction = direction, Body = "Thanks, see you soon.", DeliveryStatus = status,
            SentAt = at, Purpose = purpose, CountsAsResponse = counts,
        });
        await db.SaveChangesAsync();
    }

    private async Task ActivityAsync(
        World w, Guid customer, ActivityKind kind, Direction? direction, DateTime at, Guid? user, Guid? lead = null, string? body = null, string? outcome = null)
    {
        await using var db = Scope(w, user: user);
        db.Add(new Activity
        {
            TenantId = w.TenantId, CustomerId = customer, LeadId = lead, Kind = kind, Direction = direction, UserId = user, OccurredAt = at,
            Body = body ?? "Spoke about the trade-in.", Outcome = outcome,
        });
        await db.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<WaitingReply>> ListAsync(World w, Guid store)
    {
        await using var db = Scope(w);
        return await ReplyWaiting.AtRooftopAsync(db, store, Clock, default);
    }

    private async Task<Guid?> OwnerAsync(World w, Guid customer, Guid store)
    {
        await using var db = Scope(w);
        return await ReplyWaiting.OwnerAsync(db, customer, store, default);
    }

    private PlatformDbContext Scope(World w, StatementRecorder? recorder = null, Guid? user = null)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString);
        if (recorder is not null)
            options.AddInterceptors(recorder);
        return new PlatformDbContext(options.Options, new Tenant(w.TenantId, user));
    }

    private sealed record Tenant(Guid? TenantId, Guid? UserId) : ITenantContext;

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc);
    }

    /// <summary>Records every statement EF sends (the tenant session's own SET is not an EF command).</summary>
    private sealed class StatementRecorder : DbCommandInterceptor
    {
        public List<string> Statements { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (Statements)
                Statements.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            lock (Statements)
                Statements.Add(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

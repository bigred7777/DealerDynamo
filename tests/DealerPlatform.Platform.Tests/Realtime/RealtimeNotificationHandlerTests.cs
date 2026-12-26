using System.Text.Json;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Workers.Handlers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Platform.Tests.Realtime;

/// <summary>
/// Whom <see cref="RealtimeNotificationHandler"/> sends an event to (CRM showroom Task 2): the dealership's <c>notify</c>, and the personal
/// <c>assigned</c> copy. Called directly with a recording hub; the way through the broker is in <c>EndToEndTests</c>.
/// </summary>
[Collection("platform")]
public sealed class RealtimeNotificationHandlerTests(PlatformFixture platform)
{
    private const string VisitStarted = "crm.showroom.visit_started";

    [Fact]
    public async Task Visit_started_also_goes_to_the_salesperson_personally()
    {
        var (tenantId, salesperson) = await PersonAsync();
        var (visitId, rooftopId, actor) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var sent = await HandleAsync(tenantId, VisitStarted,
            new { visitId, rooftopId, salespersonId = salesperson, actorUserId = actor, customerName = "Morgan Example" });

        // Ids only, the same payload in both.
        string[] expected = [$"actorUserId={actor}", $"rooftopId={rooftopId}", $"salespersonId={salesperson}", $"visitId={visitId}"];
        Assert.Equal([(NotificationsHub.TenantGroup(tenantId), "notify", VisitStarted), (NotificationsHub.UserGroup(salesperson), "assigned", VisitStarted)],
            sent.Select(s => (s.Group, s.Method, s.Type)));
        Assert.All(sent, s => Assert.Equal(expected, s.Payload));
    }

    /// <summary>The salesperson who logged the visit gets both copies too, with themselves as the actor: the web app decides it is no news.</summary>
    [Fact]
    public async Task Visit_started_by_the_salesperson_names_them_as_actor_in_both_copies()
    {
        var (tenantId, salesperson) = await PersonAsync();

        var sent = await HandleAsync(tenantId, VisitStarted,
            new { visitId = Guid.NewGuid(), rooftopId = Guid.NewGuid(), salespersonId = salesperson, actorUserId = salesperson });

        Assert.Equal(["notify", "assigned"], sent.Select(s => s.Method));
        Assert.All(sent, s => Assert.Contains($"actorUserId={salesperson}", s.Payload));
    }

    [Fact]
    public async Task Visit_started_goes_not_to_a_user_of_another_tenant()
    {
        var (tenantId, _) = await PersonAsync();
        var (_, stranger) = await PersonAsync();

        foreach (var salespersonId in new[] { stranger, Guid.NewGuid() })
        {
            var sent = await HandleAsync(tenantId, VisitStarted, new { visitId = Guid.NewGuid(), rooftopId = Guid.NewGuid(), salespersonId });
            Assert.Equal((NotificationsHub.TenantGroup(tenantId), "notify"), Assert.Single(sent.Select(s => (s.Group, s.Method))));
        }
    }

    /// <summary>
    /// The handler's own check of the tenant, apart from row-level security: here the database shows the other tenant's user (its scope is that
    /// tenant's), so only the comparison with the event's tenant keeps the personal copy from them.
    /// </summary>
    [Fact]
    public async Task Visit_started_goes_not_to_a_user_of_another_tenant_even_when_the_database_shows_them()
    {
        var (tenantId, _) = await PersonAsync();
        var (otherTenant, stranger) = await PersonAsync();
        var visit = new { visitId = Guid.NewGuid(), rooftopId = Guid.NewGuid(), salespersonId = stranger };

        var sent = await HandleAsync(tenantId, VisitStarted, visit, scope: otherTenant);

        Assert.Equal((NotificationsHub.TenantGroup(tenantId), "notify"), Assert.Single(sent.Select(s => (s.Group, s.Method))));
        // The scope does show them: for an event of their own tenant they are told.
        Assert.Equal(["notify", "assigned"], (await HandleAsync(otherTenant, VisitStarted, visit, scope: otherTenant)).Select(s => s.Method));
    }

    /// <summary>Only a started visit is news for its salesperson; other events that carry one stay as they were.</summary>
    [Theory]
    [InlineData("crm.showroom.visit_ended")]
    [InlineData("crm.opportunity.status_changed")]
    public async Task Other_events_with_a_salesperson_have_no_personal_copy(string type)
    {
        var (tenantId, salesperson) = await PersonAsync();

        var sent = await HandleAsync(tenantId, type, new { visitId = Guid.NewGuid(), rooftopId = Guid.NewGuid(), salespersonId = salesperson });

        Assert.Equal("notify", Assert.Single(sent).Method);
    }

    private const string VisitCalled = "crm.showroom.visit_called";
    private const string VisitHandedOver = "crm.showroom.visit_handed_over";

    [Fact]
    public async Task Visit_called_goes_to_the_salesperson_only()
    {
        var (tenantId, salesperson) = await PersonAsync();
        var (visitId, rooftopId, actor) = (Guid.NewGuid(), Guid.NewGuid(), await ColleagueAsync(tenantId));

        var sent = Assert.Single(await HandleAsync(tenantId, VisitCalled, new { visitId, rooftopId, salespersonId = salesperson, actorUserId = actor }));

        Assert.Equal((NotificationsHub.UserGroup(salesperson), "assigned", VisitCalled), (sent.Group, sent.Method, sent.Type));
        Assert.Equal([$"actorUserId={actor}", $"rooftopId={rooftopId}", $"salespersonId={salesperson}", $"visitId={visitId}"], sent.Payload);
        // Nobody calls themselves.
        Assert.Empty(await HandleAsync(tenantId, VisitCalled, new { visitId, rooftopId, salespersonId = salesperson, actorUserId = salesperson }));
    }

    [Fact]
    public async Task Visit_handed_over_tells_the_new_salesperson_and_the_earlier_one()
    {
        var (tenantId, from) = await PersonAsync();
        var (to, actor) = (await ColleagueAsync(tenantId), await ColleagueAsync(tenantId));
        var (visitId, rooftopId) = (Guid.NewGuid(), Guid.NewGuid());

        var sent = await HandleAsync(tenantId, VisitHandedOver, new { visitId, rooftopId, fromUserId = from, toUserId = to, actorUserId = actor });

        Assert.Equal(
            [
                (NotificationsHub.TenantGroup(tenantId), "notify", VisitHandedOver), (NotificationsHub.UserGroup(to), "assigned", VisitHandedOver),
                (NotificationsHub.UserGroup(from), "handedOver", VisitHandedOver),
            ],
            sent.Select(s => (s.Group, s.Method, s.Type)));
        string[] all = [$"actorUserId={actor}", $"fromUserId={from}", $"rooftopId={rooftopId}", $"toUserId={to}", $"visitId={visitId}"];
        Assert.Equal(all, sent[0].Payload);
        Assert.Equal(all, sent[1].Payload);
        Assert.Equal([$"rooftopId={rooftopId}", $"toUserId={to}", $"visitId={visitId}"], sent[2].Payload);
    }

    /// <summary>The one who did it gets no personal copy: who took the visit, who was next themselves, or who handed their own visit on.</summary>
    [Fact]
    public async Task Visit_handed_over_has_no_personal_copy_for_its_actor()
    {
        var (tenantId, from) = await PersonAsync();
        var to = await ColleagueAsync(tenantId);
        var (visitId, rooftopId) = (Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal(["notify", "handedOver"], (await HandleAsync(tenantId, VisitHandedOver, new { visitId, rooftopId, fromUserId = from, toUserId = to, actorUserId = to })).Select(s => s.Method));
        Assert.Equal(["notify", "assigned"], (await HandleAsync(tenantId, VisitHandedOver, new { visitId, rooftopId, fromUserId = from, toUserId = to, actorUserId = from })).Select(s => s.Method));
        Assert.Equal(["notify"], (await HandleAsync(tenantId, VisitHandedOver, new { visitId, rooftopId, fromUserId = (Guid?)null, toUserId = to, actorUserId = to })).Select(s => s.Method));
    }

    [Fact]
    public async Task Visit_calls_and_handovers_never_go_to_a_user_of_another_tenant()
    {
        var (tenantId, colleague) = await PersonAsync();
        var (otherTenant, stranger) = await PersonAsync();
        var (visitId, rooftopId, actorUserId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        // Under row-level security, and with a scope that does show the stranger.
        foreach (var scope in new[] { tenantId, otherTenant })
        {
            Assert.Empty(await HandleAsync(tenantId, VisitCalled, new { visitId, rooftopId, salespersonId = stranger, actorUserId }, scope));
            Assert.Equal(["notify"], (await HandleAsync(tenantId, VisitHandedOver, new { visitId, rooftopId, fromUserId = stranger, toUserId = stranger, actorUserId }, scope))
                .Select(s => s.Method));
        }
        // Each is checked for itself.
        Assert.Equal(["notify", "assigned"], (await HandleAsync(tenantId, VisitHandedOver, new { visitId, rooftopId, fromUserId = stranger, toUserId = colleague, actorUserId }))
            .Select(s => s.Method));
    }

    [Fact]
    public async Task Lead_assigned_still_goes_to_its_assignee()
    {
        var (tenantId, assignee) = await PersonAsync();

        var sent = await HandleAsync(tenantId, "crm.lead.assigned", new { leadId = Guid.NewGuid(), rooftopId = Guid.NewGuid(), assignedUserId = assignee });

        Assert.Equal([(NotificationsHub.TenantGroup(tenantId), "notify"), (NotificationsHub.UserGroup(assignee), "assigned")],
            sent.Select(s => (s.Group, s.Method)));
    }

    // ---- Helpers ----

    private async Task<(Guid TenantId, Guid UserId)> PersonAsync()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(platform.Sql, "Handler " + Guid.NewGuid().ToString("N")[..10]);
        return (tenantId, await TestPeople.AddAsync(platform.Sql, tenantId, $"riley.{Guid.NewGuid():N}@example.com", "Riley Example", UserStatus.Active));
    }

    private Task<Guid> ColleagueAsync(Guid tenantId) =>
        TestPeople.AddAsync(platform.Sql, tenantId, $"avery.{Guid.NewGuid():N}@example.com", "Avery Fictional", UserStatus.Active);

    /// <param name="scope">The tenant the database context is scoped to; the event's own unless given.</param>
    private async Task<List<Sent>> HandleAsync(Guid tenantId, string type, object payload, Guid? scope = null)
    {
        var hub = new RecordingHub();
        await using var db = TenantScope.Create(platform.Sql, scope ?? tenantId);
        await new RealtimeNotificationHandler(hub, NullLogger<RealtimeNotificationHandler>.Instance).HandleAsync(
            new IntegrationEvent(Guid.NewGuid(), type, type, tenantId, null, Guid.NewGuid(), DateTime.UtcNow,
                JsonSerializer.SerializeToElement(payload, IntegrationEvent.JsonOptions)),
            db, CancellationToken.None);
        return hub.Sent;
    }

    /// <param name="Payload">Each member as <c>name=value</c>, in name order.</param>
    private sealed record Sent(string Group, string Method, string Type, string[] Payload);

    /// <summary>Records what is sent to groups; any other way of sending throws.</summary>
    private sealed class RecordingHub : IHubContext<NotificationsHub>, IHubClients
    {
        public List<Sent> Sent { get; } = [];

        public IHubClients Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => new Proxy(groupName, Sent);

        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Client(string connectionId) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        private sealed class Proxy(string group, List<Sent> sent) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                var payload = JsonSerializer.SerializeToElement(args[1]).EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{p.Name}={p.Value}").ToArray();
                sent.Add(new Sent(group, method, (string)args[0]!, payload));
                return Task.CompletedTask;
            }
        }
    }
}

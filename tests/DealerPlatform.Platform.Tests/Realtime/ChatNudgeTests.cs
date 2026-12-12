using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Realtime;

/// <summary>
/// Chat plan Task 5: chat nudges through the hubs. A nudge carries identifiers and counters only and reaches exactly the connections it is
/// for: the two members of a direct conversation, the dealership's users who hold <c>chat.support</c> and every staff connection for a support
/// message, the whole dealership for a status change. "Not received" is proven without waiting: a send returns after its nudges are published,
/// then a sentinel goes to every group a connection is in, and the backplane keeps each group's order.
/// </summary>
[Collection("platform")]
public sealed class ChatNudgeTests(PlatformFixture platform) : IAsyncLifetime
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery}: expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<Guid> OpenSupportAsync(CookieUser user) =>
        (await JsonAsync(await user.User.Client.GetAsync("/api/chat/support"))).GetProperty("id").GetGuid();

    private static async Task<Guid> OpenDirectAsync(CookieUser user, Guid other) =>
        (await JsonAsync(await user.User.Client.PutAsync($"/api/chat/direct/{other}", null))).GetProperty("id").GetGuid();

    private static async Task<long> SendAsync(CookieUser user, Guid threadId, string body) =>
        (await JsonAsync(await user.User.Client.PostAsJsonAsync($"/api/chat/threads/{threadId}/messages", new { clientMessageId = Guid.NewGuid(), body }),
            HttpStatusCode.Created)).GetProperty("seq").GetInt64();

    private static async Task<long> StaffSendAsync(CookieOperator op, Guid tenantId, string body) =>
        (await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/chat/messages", new { clientMessageId = Guid.NewGuid(), body }),
            HttpStatusCode.Created)).GetProperty("seq").GetInt64();

    private static async Task HeartbeatAsync(CookieUser user) =>
        await JsonAsync(await user.User.Client.PutAsJsonAsync("/api/chat/presence", new { state = "active" }), HttpStatusCode.NoContent);

    private Task<Listener> ConnectAsync(CookieUser user) => RealtimeClients.ConnectAsync(_api, user.Cookies);

    private Task<Listener> ConnectStaffAsync(CookieOperator op) => RealtimeClients.ConnectAsync(_api, op.Cookies, path: RealtimeSetup.StaffPath);

    /// <summary>The groups a dealership user's connection is in.</summary>
    private static string[] Groups(CookieUser user, bool support) =>
        support
            ? [NotificationsHub.TenantGroup(user.TenantId), NotificationsHub.UserGroup(user.UserId), NotificationsHub.SupportGroup(user.TenantId)]
            : [NotificationsHub.TenantGroup(user.TenantId), NotificationsHub.UserGroup(user.UserId)];

    /// <summary>Sends a sentinel to every group of the connection and waits for all of them: everything sent to it before has arrived.</summary>
    private async Task SettleAsync(Listener listener, params string[] groups)
    {
        var markers = new List<Guid>();
        foreach (var group in groups)
            markers.Add(await RealtimeClients.SentinelAsync<NotificationsHub>(_api, group));
        await listener.WaitForSentinelsAsync(markers, Window);
    }

    private async Task SettleStaffAsync(Listener listener) =>
        await listener.WaitForSentinelsAsync([await RealtimeClients.SentinelAsync<StaffHub>(_api, StaffHub.StaffGroup)], Window);

    /// <summary>A nudge as comparable text: type and payload, properties in name order.</summary>
    private static string Text(Notification n) =>
        n.Type + " " + string.Join(",", n.Payload.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{p.Name}={p.Value.GetRawText().Trim('"')}"));

    private static string[] Texts(Listener listener) => [.. listener.Nudges.Select(Text).Order(StringComparer.Ordinal)];

    private static string Message(Guid threadId, long seq) => $"message seq={seq},threadId={threadId:D}";

    private static string Presence(Guid userId) => $"presence userId={userId:D}";

    private static string StaffSupport(Guid tenantId, long seq) => $"support seq={seq},tenantId={tenantId:D}";

    [Fact]
    public async Task Nudges_reach_only_the_intended_connections()
    {
        // Dealership A: 0 and 3 hold chat.support; 1 is 0's direct partner; 2 is a third colleague. Dealership B: one permitted user.
        var a = await ChatTestUsers.CreateRealtimeDealershipAsync(_api, Sql, 4, 0, 3);
        var b = await ChatTestUsers.CreateRealtimeDealershipAsync(_api, Sql, 1, 0);
        var op = await RealtimeClients.SignInOperatorAsync(_api);

        await using var a0 = await ConnectAsync(a[0]);
        await using var a1 = await ConnectAsync(a[1]);
        await using var a2 = await ConnectAsync(a[2]);
        await using var a3 = await ConnectAsync(a[3]);
        await using var b0 = await ConnectAsync(b[0]);
        await using var staff = await ConnectStaffAsync(op);
        await RealtimeClients.WaitForGroupsAsync(platform, _api, [
            .. Groups(a[0], true), .. Groups(a[1], false), .. Groups(a[2], false), .. Groups(a[3], true), .. Groups(b[0], true), StaffHub.StaffGroup]);

        var direct = await OpenDirectAsync(a[0], a[1].UserId);
        var directSeq = await SendAsync(a[0], direct, "Can you cover the 3 PM delivery?");
        var support = await OpenSupportAsync(a[0]);
        var dealerSeq = await SendAsync(a[0], support, "Our texts are not going out");
        var staffSeq = await StaffSendAsync(op, a.TenantId, "Looking into it now");
        await HeartbeatAsync(a[1]);

        await SettleAsync(a0, Groups(a[0], true));
        await SettleAsync(a1, Groups(a[1], false));
        await SettleAsync(a2, Groups(a[2], false));
        await SettleAsync(a3, Groups(a[3], true));
        await SettleAsync(b0, Groups(b[0], true));
        await SettleStaffAsync(staff);

        Assert.Equal(new[] { Message(direct, directSeq), Message(support, dealerSeq), Message(support, staffSeq), Presence(a[1].UserId) }.Order(StringComparer.Ordinal), Texts(a0));
        Assert.Equal(new[] { Message(direct, directSeq), Presence(a[1].UserId) }.Order(StringComparer.Ordinal), Texts(a1));
        // The third colleague hears the status change only; the permitted colleague hears the support conversation but not the direct one.
        Assert.Equal([Presence(a[1].UserId)], Texts(a2));
        Assert.Equal(new[] { Message(support, dealerSeq), Message(support, staffSeq), Presence(a[1].UserId) }.Order(StringComparer.Ordinal), Texts(a3));
        // Another dealership hears nothing; staff hear every support message of A, whoever sent it, and nothing else.
        Assert.Empty(Texts(b0));
        Assert.Equal(new[] { StaffSupport(a.TenantId, dealerSeq), StaffSupport(a.TenantId, staffSeq) }.Order(StringComparer.Ordinal), Texts(staff));
        // Nothing reached the other client methods.
        foreach (var listener in new[] { a0, a1, a2, a3, b0, staff })
        {
            Assert.Empty(listener.Received);
            Assert.Empty(listener.Assigned);
        }
    }

    [Fact]
    public async Task A_nudge_carries_identifiers_only()
    {
        var d = await ChatTestUsers.CreateRealtimeDealershipAsync(_api, Sql, 2, 0);
        var op = await RealtimeClients.SignInOperatorAsync(_api);
        var opEmail = (await JsonAsync(await op.Client.GetAsync("/ops/me"))).GetProperty("email").GetString()!;
        await using var a0 = await ConnectAsync(d[0]);
        await using var staff = await ConnectStaffAsync(op);
        await RealtimeClients.WaitForGroupsAsync(platform, _api, [.. Groups(d[0], true), StaffHub.StaffGroup]);

        const string directText = "Direct words that must stay out of the nudge";
        const string supportText = "Support words that must stay out of the nudge";
        const string replyText = "Staff words that must stay out of the nudge";
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        await SendAsync(d[0], direct, directText);
        var support = await OpenSupportAsync(d[0]);
        await SendAsync(d[0], support, supportText);
        await StaffSendAsync(op, d.TenantId, replyText);
        await HeartbeatAsync(d[1]);
        await SettleAsync(a0, Groups(d[0], true));
        await SettleStaffAsync(staff);

        var dealer = a0.Nudges;
        Assert.Equal(4, dealer.Count);
        Assert.Equal(2, staff.Nudges.Count);
        foreach (var n in dealer.Concat(staff.Nudges))
        {
            var names = n.Payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
            string[] expected = n.Type switch
            {
                "message" => ["seq", "threadId"],
                "presence" => ["userId"],
                "support" => ["seq", "tenantId"],
                _ => throw new Xunit.Sdk.XunitException($"unexpected nudge type {n.Type}"),
            };
            Assert.Equal(expected, names);
            var raw = n.Payload.GetRawText();
            foreach (var secret in new[] { directText, supportText, replyText, "Words", "words", ChatTestUsers.DisplayName(0), ChatTestUsers.DisplayName(1),
                         d[0].User.Email, d[1].User.Email, opEmail, op.AccountId.ToString("D"), op.AccountId.ToString("N"), "DealerDynamo" })
                Assert.False(raw.Contains(secret, StringComparison.OrdinalIgnoreCase), $"{n.Type} nudge carries '{secret}': {raw}");
        }
        Assert.All(dealer.Where(n => n.Type != "presence"), n => Assert.Equal(JsonValueKind.Number, n.Payload.GetProperty("seq").ValueKind));
        Assert.Equal(["message", "message", "message", "presence"], dealer.Select(n => n.Type).Order(StringComparer.Ordinal));
        Assert.Equal(["support", "support"], staff.Nudges.Select(n => n.Type));
    }

    [Fact]
    public async Task A_dealer_message_nudges_staff_and_a_staff_reply_nudges_the_support_group()
    {
        var d = await ChatTestUsers.CreateRealtimeDealershipAsync(_api, Sql, 2, 0, 1);
        var first = await RealtimeClients.SignInOperatorAsync(_api);
        var second = await RealtimeClients.SignInOperatorAsync(_api);
        await using var writer = await ConnectAsync(d[0]);
        await using var colleague = await ConnectAsync(d[1]);
        await using var staff1 = await ConnectStaffAsync(first);
        await using var staff2 = await ConnectStaffAsync(second);
        await RealtimeClients.WaitForGroupsAsync(platform, _api, [.. Groups(d[0], true), .. Groups(d[1], true), StaffHub.StaffGroup]);

        // A dealer message: every staff connection hears the dealership and sequence; the permitted colleague hears the conversation.
        var support = await OpenSupportAsync(d[0]);
        var dealerSeq = await SendAsync(d[0], support, "Our texts are not going out");
        foreach (var s in new[] { staff1, staff2 })
            await s.WaitForChatAsync(n => Text(n) == StaffSupport(d.TenantId, dealerSeq), Window);
        await colleague.WaitForChatAsync(n => Text(n) == Message(support, dealerSeq), Window);

        // A staff reply: the dealership's support group hears it (writer and colleague), and so does every staff connection.
        var staffSeq = await StaffSendAsync(first, d.TenantId, "Looking into it now");
        foreach (var dealer in new[] { writer, colleague })
            await dealer.WaitForChatAsync(n => Text(n) == Message(support, staffSeq), Window);
        foreach (var s in new[] { staff1, staff2 })
            await s.WaitForChatAsync(n => Text(n) == StaffSupport(d.TenantId, staffSeq), Window);
    }

    // ---------------------------------------------------------------- failures

    /// <summary>A hub context whose sends throw, or never complete.</summary>
    private sealed class BrokenHubContext<THub>(bool hang) : IHubContext<THub> where THub : Hub
    {
        public IHubClients Clients { get; } = new BrokenClients(hang);

        public IGroupManager Groups => throw new NotSupportedException();

        private sealed class BrokenClients(bool hang) : IHubClients
        {
            private readonly BrokenProxy _proxy = new(hang);

            public IClientProxy All => _proxy;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _proxy;
            public ISingleClientProxy Client(string connectionId) => _proxy;
            IClientProxy IHubClients<IClientProxy>.Client(string connectionId) => _proxy;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _proxy;
            public IClientProxy Group(string groupName) => _proxy;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _proxy;
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => _proxy;
            public IClientProxy User(string userId) => _proxy;
            public IClientProxy Users(IReadOnlyList<string> userIds) => _proxy;
        }

        private sealed class BrokenProxy(bool hang) : ISingleClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
                hang ? new TaskCompletionSource().Task : Task.FromException(new InvalidOperationException("The backplane is down."));

            public Task<T> InvokeCoreAsync<T>(string method, object?[] args, CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }

    private ApiFactory BrokenHost(bool hang) => new(platform)
    {
        ConfigureServices = services =>
        {
            services.AddSingleton<IHubContext<NotificationsHub>>(new BrokenHubContext<NotificationsHub>(hang));
            services.AddSingleton<IHubContext<StaffHub>>(new BrokenHubContext<StaffHub>(hang));
        },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_nudge_does_not_fail_the_send(bool hang)
    {
        await using var api = BrokenHost(hang);
        var d = await ChatTestUsers.CreateDealershipAsync(api, Sql, 2, 0);
        var op = await OperatorSignIn.CreateAsync(api.Services, api.NewClient, api.Time);
        const string text = "Words that must never reach a log line";

        var direct = (await JsonAsync(await d[0].Client.PutAsync($"/api/chat/direct/{d[1].UserId}", null))).GetProperty("id").GetGuid();
        var support = (await JsonAsync(await d[0].Client.GetAsync("/api/chat/support"))).GetProperty("id").GetGuid();

        // Each send is stored and answered at once (a hung backplane costs at most the 1 s bound, never the send).
        var clock = Stopwatch.StartNew();
        await JsonAsync(await d[0].Client.PostAsJsonAsync($"/api/chat/threads/{direct}/messages", new { clientMessageId = Guid.NewGuid(), body = text }), HttpStatusCode.Created);
        await JsonAsync(await d[0].Client.PostAsJsonAsync($"/api/chat/threads/{support}/messages", new { clientMessageId = Guid.NewGuid(), body = text }), HttpStatusCode.Created);
        await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{d.TenantId}/chat/messages", new { clientMessageId = Guid.NewGuid(), body = text }), HttpStatusCode.Created);
        await JsonAsync(await d[1].Client.PutAsJsonAsync("/api/chat/presence", new { state = "active" }), HttpStatusCode.NoContent);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"four sends took {clock.Elapsed}");

        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, d.TenantId))
            Assert.Equal(3, (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM chat.Message WHERE TenantId = @t", ("@t", d.TenantId)))!);

        // Logged with the thread and the dealership only: each failed target once, never the text, a name or an address.
        var failures = api.Logs.Entries.Where(e => e.Message.StartsWith("Chat nudge", StringComparison.Ordinal)).ToList();
        Assert.Contains(failures, e => e.Message.Contains("(direct)", StringComparison.Ordinal) && e.Message.Contains(direct.ToString("D"), StringComparison.Ordinal)
                                       && e.Message.Contains(d.TenantId.ToString("D"), StringComparison.Ordinal));
        Assert.Equal(2, failures.Count(e => e.Message.Contains("(support)", StringComparison.Ordinal) && e.Message.Contains(support.ToString("D"), StringComparison.Ordinal)));
        Assert.Equal(2, failures.Count(e => e.Message.Contains("(staff)", StringComparison.Ordinal) && e.Message.Contains(support.ToString("D"), StringComparison.Ordinal)));
        Assert.Contains(failures, e => e.Message.Contains("(presence)", StringComparison.Ordinal) && e.Message.Contains(d.TenantId.ToString("D"), StringComparison.Ordinal));
        Assert.All(failures, e => Assert.Contains(hang ? nameof(TimeoutException) : nameof(InvalidOperationException), e.Message, StringComparison.Ordinal));
        foreach (var entry in api.Logs.Entries)
            foreach (var secret in new[] { text, ChatTestUsers.DisplayName(0), ChatTestUsers.DisplayName(1), d[0].Email, d[1].Email })
                Assert.DoesNotContain(secret, entry.AllText, StringComparison.OrdinalIgnoreCase);
        // The callers' own catch never fired: the nudges swallowed their failures.
        Assert.DoesNotContain(api.Logs.Entries, e => e.Message.Contains("; dropped", StringComparison.Ordinal) && e.Category.EndsWith("ChatService", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- the permission read at connect (fix round 1)

    /// <summary>Permissions that cannot be read: every call throws, or never completes.</summary>
    private sealed class BrokenPermissions(bool hang) : IPermissionService
    {
        public Task<UserPermissions> GetAsync(Guid userId, CancellationToken ct) =>
            hang ? new TaskCompletionSource<UserPermissions>().Task : Task.FromException<UserPermissions>(new InvalidOperationException("The database is unreachable."));

        public Task InvalidateAsync(Guid userId) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_permission_read_at_connect_keeps_the_connection_without_the_support_group(bool hang)
    {
        // The bound comes from the options: 200 ms here, so the never-completing read costs no real 5 s.
        await using var api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddScoped<IPermissionService>(_ => new BrokenPermissions(hang));
                services.Configure<RealtimeOptions>(o => o.PermissionReadTimeout = TimeSpan.FromMilliseconds(200));
            },
        };
        // The user holds chat.support: only the failed read keeps them out of the support group.
        var d = await ChatTestUsers.CreateRealtimeDealershipAsync(api, Sql, 1, 0);
        await using var listener = await RealtimeClients.ConnectAsync(api, d[0].Cookies);
        await RealtimeClients.ConnectedAsync(listener);

        var warning = Assert.Single(api.Logs.Entries, e => e.Message.Contains("permission read failed", StringComparison.Ordinal));
        Assert.Contains(d.TenantId.ToString("D"), warning.Message, StringComparison.Ordinal);
        Assert.Contains(hang ? nameof(TimeoutException) : nameof(InvalidOperationException), warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(d[0].UserId.ToString("D"), warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(d[0].User.Email, warning.AllText, StringComparison.OrdinalIgnoreCase);

        // Never joined: no subscription for the support group, and a support nudge sent now does not arrive. The connection is open and
        // hears its tenant and user groups.
        Assert.False(await RealtimeClients.HasGroupSubscriptionAsync(platform, api, NotificationsHub.SupportGroup(d.TenantId)));
        await api.Services.GetRequiredService<IHubContext<NotificationsHub>>().Clients.Group(NotificationsHub.SupportGroup(d.TenantId))
            .SendAsync(NotificationsHub.ChatMethod, "message", new { threadId = Guid.NewGuid(), seq = 1L });
        var markers = new[]
        {
            await RealtimeClients.SentinelAsync<NotificationsHub>(api, NotificationsHub.TenantGroup(d.TenantId)),
            await RealtimeClients.SentinelAsync<NotificationsHub>(api, NotificationsHub.UserGroup(d[0].UserId)),
        };
        await listener.WaitForSentinelsAsync(markers, Window);
        Assert.Empty(listener.Nudges);
        Assert.Equal(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected, listener.Connection.State);
        Assert.False(listener.Closed.IsCompleted);
    }
}

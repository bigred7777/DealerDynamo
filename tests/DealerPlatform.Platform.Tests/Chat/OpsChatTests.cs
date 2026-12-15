using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Chat;
using DealerPlatform.Caching;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Chat;

/// <summary>
/// Chat plan Task 4: the staff side of the support conversation (<c>/ops/chat/inbox</c>, <c>/ops/tenants/{id}/chat/messages</c>). Staff
/// reach only a dealership's support conversation, never a direct one; dealers never see who on the staff wrote; staff see each other's
/// address; a staff reply clears "waiting" and a staff read does not; Suspended dealers can be read and written, Closed ones only read;
/// every staff message is audited without its text; nothing here works with the "view as" header.
/// The inbox is shared by every test in the run, so inbox assertions look only at this test's own dealerships.
/// </summary>
[Collection("platform")]
public sealed class OpsChatTests : IAsyncLifetime
{
    private const string NotFoundType = "https://dealer-platform/errors/not-found";
    private const string ForbiddenType = "https://dealer-platform/errors/forbidden";
    private const string ValidationType = "https://dealer-platform/errors/validation-failed";
    private const string TenantClosedType = "https://dealer-platform/errors/tenant-closed";
    private const string RateLimitedType = "https://dealer-platform/errors/rate-limited";
    private const string Support = "DealerDynamo support";
    private const string FormerStaff = "DealerDynamo staff";

    private readonly PlatformFixture _platform;
    private readonly RecordingChatNudges _nudges = new();
    private readonly ApiFactory _api;

    public OpsChatTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform) { ConfigureServices = services => services.AddSingleton<IChatNudges>(_nudges) };
        _nudges.IsCommitted = IsCommittedAsync;
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    private Task<ChatDealership> DealershipAsync(int users, params int[] withSupport) =>
        ChatTestUsers.CreateDealershipAsync(_api, Sql, users, withSupport);

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery}: expected {(int)status}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var root = await JsonAsync(response, status);
        Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    private static async Task<string> EmailOfAsync(Operator op) =>
        (await JsonAsync(await op.Client.GetAsync("/ops/me"))).GetProperty("email").GetString()!;

    private static Task<HttpResponseMessage> OpsListAsync(Operator op, Guid tenantId, string query = "") =>
        op.Client.GetAsync($"/ops/tenants/{tenantId}/chat/messages{query}");

    private static async Task<JsonElement> OpsPageAsync(Operator op, Guid tenantId, string query = "") =>
        await JsonAsync(await OpsListAsync(op, tenantId, query));

    private static Task<HttpResponseMessage> OpsSendAsync(Operator op, Guid tenantId, Guid? clientMessageId, string? body) =>
        op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/chat/messages", new { clientMessageId, body });

    private static async Task<JsonElement> OpsSentAsync(Operator op, Guid tenantId, string body, Guid? clientMessageId = null) =>
        await JsonAsync(await OpsSendAsync(op, tenantId, clientMessageId ?? Guid.NewGuid(), body), HttpStatusCode.Created);

    private static async Task<JsonElement> InboxAsync(Operator op) => await JsonAsync(await op.Client.GetAsync("/ops/chat/inbox"));

    /// <summary>This test's dealerships' inbox rows, in the order the inbox lists them.</summary>
    private static List<JsonElement> Mine(JsonElement inbox, params Guid[] tenants) =>
        [.. inbox.GetProperty("items").EnumerateArray().Where(i => tenants.Contains(i.GetProperty("tenantId").GetGuid()))];

    private static JsonElement Row(JsonElement inbox, Guid tenantId) => Assert.Single(Mine(inbox, tenantId));

    private static bool IsWaiting(JsonElement row) => row.GetProperty("waitingSince").ValueKind != JsonValueKind.Null;

    private static async Task<Guid> OpenSupportAsync(SignedInUser user) =>
        (await JsonAsync(await user.Client.GetAsync("/api/chat/support"))).GetProperty("id").GetGuid();

    private static async Task<Guid> OpenDirectAsync(SignedInUser user, Guid other) =>
        (await JsonAsync(await user.Client.PutAsync($"/api/chat/direct/{other}", null))).GetProperty("id").GetGuid();

    private static async Task<JsonElement> DealerSentAsync(SignedInUser user, Guid threadId, string body) =>
        await JsonAsync(await user.Client.PostAsJsonAsync($"/api/chat/threads/{threadId}/messages", new { clientMessageId = Guid.NewGuid(), body }),
            HttpStatusCode.Created);

    private async Task SetStatusAsync(Operator op, Guid tenantId, string status) =>
        await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{tenantId}/status", new { status, reason = "Chat test" }), HttpStatusCode.NoContent);

    private static string[] Bodies(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("body").GetString()!)];

    private async Task<long> ScalarAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return Convert.ToInt64(await Db.ScalarAsync(admin, sql, args), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<List<object?[]>> QueryAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.QueryAsync(admin, sql, args);
    }

    private Task<long> ThreadCountAsync(Guid tenantId) =>
        ScalarAsync(tenantId, "SELECT COUNT(*) FROM chat.Thread WHERE TenantId = @t", ("@t", tenantId));

    private Task<long> MessageCountAsync(Guid tenantId) =>
        ScalarAsync(tenantId, "SELECT COUNT(*) FROM chat.Message WHERE TenantId = @t", ("@t", tenantId));

    private Task<long> MemberCountAsync(Guid tenantId) =>
        ScalarAsync(tenantId, "SELECT COUNT(*) FROM chat.ThreadMember WHERE TenantId = @t", ("@t", tenantId));

    private async Task<bool> IsCommittedAsync(Guid tenantId, Guid threadId, long seq) =>
        await ScalarAsync(tenantId, "SELECT COUNT(*) FROM chat.Message WITH (READPAST) WHERE TenantId = @t AND ThreadId = @th AND Seq = @s",
            ("@t", tenantId), ("@th", threadId), ("@s", seq)) == 1;

    // ---------------------------------------------------------------- Review Focus 4: staff where staff must not be

    [Fact]
    public async Task Ops_cannot_reach_direct_threads()
    {
        var d = await DealershipAsync(2, 0);
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        await DealerSentAsync(d[0], direct, "Private between colleagues");
        var op = await OperatorAsync();
        var sneaky = $"?threadId={direct}&id={direct}&thread={direct}";

        // No support conversation yet: an empty page, whatever is sent, and the direct thread's messages never appear.
        var empty = await OpsPageAsync(op, d.TenantId, sneaky);
        Assert.Empty(Bodies(empty));
        Assert.Equal(0, empty.GetProperty("lastSeq").GetInt64());
        Assert.Empty(Bodies(await OpsPageAsync(op, d.TenantId, "?after=0&threadId=" + direct)));

        // Once there is a support conversation, only its messages.
        var support = await OpenSupportAsync(d[0]);
        await DealerSentAsync(d[0], support, "Support question");
        foreach (var query in new[] { "", sneaky, "?after=0&threadId=" + direct, "?before=5&threadId=" + direct })
        {
            var response = await OpsListAsync(op, d.TenantId, query);
            var text = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain("Private between colleagues", text, StringComparison.Ordinal);
            Assert.DoesNotContain(direct.ToString(), text, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(["Support question"], Bodies(await OpsPageAsync(op, d.TenantId, sneaky)));

        // A staff post naming the direct thread lands in the support conversation; no route takes a thread id.
        await JsonAsync(await op.Client.PostAsJsonAsync($"/ops/tenants/{d.TenantId}/chat/messages?threadId={direct}",
            new { clientMessageId = Guid.NewGuid(), body = "Staff reply", threadId = direct }), HttpStatusCode.Created);
        Assert.Equal(1, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Message WHERE TenantId = @t AND ThreadId = @th", ("@t", d.TenantId), ("@th", direct)));
        Assert.Equal(2, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Message WHERE TenantId = @t AND ThreadId = @th", ("@t", d.TenantId), ("@th", support)));
        Assert.Equal(HttpStatusCode.NotFound, (await op.Client.GetAsync($"/ops/tenants/{d.TenantId}/chat/threads/{direct}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await op.Client.PostAsJsonAsync($"/ops/tenants/{d.TenantId}/chat/threads/{direct}/messages",
            new { clientMessageId = Guid.NewGuid(), body = "Into the direct thread" })).StatusCode);
        Assert.Equal(1, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Message WHERE TenantId = @t AND ThreadId = @th", ("@t", d.TenantId), ("@th", direct)));
    }

    [Fact]
    public async Task Dealers_never_receive_a_staff_identity()
    {
        var d = await DealershipAsync(2, 0);
        var support = await OpenSupportAsync(d[0]);
        await DealerSentAsync(d[0], support, "Our texts are not going out");
        var op = await OperatorAsync();
        var email = await EmailOfAsync(op);
        var reply = await OpsSentAsync(op, d.TenantId, "Looking into it now");
        var seq = reply.GetProperty("seq").GetInt64();

        var texts = new List<(string Route, string Text, bool HasMessages)>();
        async Task Keep(string route, HttpResponseMessage response, bool hasMessages, HttpStatusCode status = HttpStatusCode.OK)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(status == response.StatusCode, $"{route}: {(int)response.StatusCode} {text}");
            texts.Add((route, text, hasMessages));
        }

        var user = d[0].Client;
        await Keep("support", await user.GetAsync("/api/chat/support"), false);
        await Keep("messages", await user.GetAsync($"/api/chat/threads/{support}/messages"), true);
        await Keep("after", await user.GetAsync($"/api/chat/threads/{support}/messages?after={seq - 1}"), true);
        await Keep("before", await user.GetAsync($"/api/chat/threads/{support}/messages?before={seq + 1}"), true);
        var thanks = Guid.NewGuid();
        await Keep("send", await user.PostAsJsonAsync($"/api/chat/threads/{support}/messages", new { clientMessageId = thanks, body = "Thanks" }),
            false, HttpStatusCode.Created);
        // The replay of the dealer's own message (200, the stored message) and an error for the same thread carry no staff identity either.
        await Keep("replay", await user.PostAsJsonAsync($"/api/chat/threads/{support}/messages", new { clientMessageId = thanks, body = "Thanks" }), false);
        await Keep("invalid send", await user.PostAsJsonAsync($"/api/chat/threads/{support}/messages", new { clientMessageId = Guid.NewGuid(), body = " " }),
            false, HttpStatusCode.BadRequest);
        await Keep("messages after send", await user.GetAsync($"/api/chat/threads/{support}/messages"), true);
        await Keep("summary", await user.GetAsync("/api/chat/summary"), false);
        await Keep("colleagues", await user.GetAsync("/api/chat/colleagues"), false);
        await Keep("colleague's summary", await d[1].Client.GetAsync("/api/chat/summary"), false);

        foreach (var (route, text, hasMessages) in texts)
        {
            Assert.False(text.Contains(email, StringComparison.OrdinalIgnoreCase), $"{route} carries the staff address");
            Assert.False(text.Contains(op.AccountId.ToString("D"), StringComparison.OrdinalIgnoreCase), $"{route} carries the staff account id");
            Assert.False(text.Contains(op.AccountId.ToString("N"), StringComparison.OrdinalIgnoreCase), $"{route} carries the staff account id");
            if (hasMessages)
                Assert.True(text.Contains(Support, StringComparison.Ordinal), $"{route} does not name {Support}");
        }

        var staff = JsonDocument.Parse(texts.Single(t => t.Route == "messages").Text).RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("seq").GetInt64() == seq);
        Assert.Equal(Support, staff.GetProperty("sender").GetString());
        Assert.Equal(JsonValueKind.Null, staff.GetProperty("senderUserId").ValueKind);
        Assert.False(staff.GetProperty("mine").GetBoolean());
    }

    // ---------------------------------------------------------------- the inbox

    [Fact]
    public async Task A_staff_reply_clears_waiting_and_a_dealer_message_sets_it()
    {
        var d = await DealershipAsync(1, 0);
        var support = await OpenSupportAsync(d[0]);
        var first = await DealerSentAsync(d[0], support, "Hello?");
        var op = await OperatorAsync();

        var row = Row(await InboxAsync(op), d.TenantId);
        Assert.Equal(first.GetProperty("sentAt").GetDateTime(), row.GetProperty("waitingSince").GetDateTime());

        // Reading does not answer: still waiting, and no read marker is written for staff.
        var members = await MemberCountAsync(d.TenantId);
        await OpsPageAsync(op, d.TenantId);
        Assert.True(IsWaiting(Row(await InboxAsync(op), d.TenantId)));
        Assert.Equal(members, await MemberCountAsync(d.TenantId));

        // A second dealer message keeps the wait's start.
        _api.Time.Advance(TimeSpan.FromMinutes(2));
        await DealerSentAsync(d[0], support, "Anyone?");
        Assert.Equal(first.GetProperty("sentAt").GetDateTime(), Row(await InboxAsync(op), d.TenantId).GetProperty("waitingSince").GetDateTime());

        _api.Time.Advance(TimeSpan.FromMinutes(1));
        var reply = await OpsSentAsync(op, d.TenantId, "Here, how can we help?");
        row = Row(await InboxAsync(op), d.TenantId);
        Assert.False(IsWaiting(row));
        Assert.Equal(reply.GetProperty("sentAt").GetDateTime(), row.GetProperty("lastMessageAt").GetDateTime());
        Assert.Equal(members, await MemberCountAsync(d.TenantId));

        _api.Time.Advance(TimeSpan.FromMinutes(1));
        var again = await DealerSentAsync(d[0], support, "One more thing");
        row = Row(await InboxAsync(op), d.TenantId);
        Assert.Equal(again.GetProperty("sentAt").GetDateTime(), row.GetProperty("waitingSince").GetDateTime());
        Assert.Equal(again.GetProperty("sentAt").GetDateTime(), row.GetProperty("lastMessageAt").GetDateTime());
    }

    [Fact]
    public async Task Inbox_lists_only_dealers_with_a_support_thread_waiting_first()
    {
        var waitingLonger = await DealershipAsync(1, 0);
        var waitingShorter = await DealershipAsync(1, 0);
        var answered = await DealershipAsync(1, 0);
        var opened = await DealershipAsync(1, 0);
        var directOnly = await DealershipAsync(2, 0);
        var op = await OperatorAsync();

        await DealerSentAsync(waitingLonger[0], await OpenSupportAsync(waitingLonger[0]), "First");
        _api.Time.Advance(TimeSpan.FromMinutes(1));
        await DealerSentAsync(waitingShorter[0], await OpenSupportAsync(waitingShorter[0]), "Second");
        _api.Time.Advance(TimeSpan.FromMinutes(1));
        await DealerSentAsync(answered[0], await OpenSupportAsync(answered[0]), "Third");
        await OpsSentAsync(op, answered.TenantId, "Answered");
        await OpenSupportAsync(opened[0]); // a support thread with no message
        await DealerSentAsync(directOnly[0], await OpenDirectAsync(directOnly[0], directOnly[1].UserId), "Colleagues only");

        var inbox = await InboxAsync(op);
        var mine = Mine(inbox, waitingLonger.TenantId, waitingShorter.TenantId, answered.TenantId, opened.TenantId, directOnly.TenantId);
        Assert.Equal([waitingLonger.TenantId, waitingShorter.TenantId, answered.TenantId], mine.Select(r => r.GetProperty("tenantId").GetGuid()));
        Assert.Equal([true, true, false], mine.Select(IsWaiting));
        Assert.All(mine, r => Assert.Equal("Active", r.GetProperty("status").GetString()));
        Assert.StartsWith("Chat ", mine[0].GetProperty("name").GetString(), StringComparison.Ordinal);

        // The whole list: waiting rows first (longest wait first), then the rest newest first; the count is the waiting rows.
        var all = inbox.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(all.Count(IsWaiting), inbox.GetProperty("waiting").GetInt32());
        var waiting = all.TakeWhile(IsWaiting).ToList();
        Assert.Equal(waiting.Count, all.Count(IsWaiting));
        Assert.Equal(waiting.Select(r => r.GetProperty("waitingSince").GetDateTime()).Order(), waiting.Select(r => r.GetProperty("waitingSince").GetDateTime()));
        var rest = all.Skip(waiting.Count).Select(r => r.GetProperty("lastMessageAt").GetDateTime()).ToList();
        Assert.Equal(rest.OrderDescending(), rest);
    }

    [Fact]
    public async Task A_closed_dealer_is_listed_but_never_waiting()
    {
        var d = await DealershipAsync(1, 0);
        await DealerSentAsync(d[0], await OpenSupportAsync(d[0]), "Please call us back");
        var op = await OperatorAsync();
        var before = await InboxAsync(op);
        Assert.True(IsWaiting(Row(before, d.TenantId)));

        await SetStatusAsync(op, d.TenantId, "Closed");
        var inbox = await InboxAsync(op);
        var row = Row(inbox, d.TenantId);
        Assert.Equal("Closed", row.GetProperty("status").GetString());
        Assert.False(IsWaiting(row));
        var all = inbox.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(all.Count(IsWaiting), inbox.GetProperty("waiting").GetInt32());
        var index = all.FindIndex(r => r.GetProperty("tenantId").GetGuid() == d.TenantId);
        Assert.All(all.Skip(index), r => Assert.False(IsWaiting(r)));
    }

    // ---------------------------------------------------------------- conversations

    [Fact]
    public async Task Staff_can_start_the_conversation()
    {
        var d = await DealershipAsync(1, 0);
        var op = await OperatorAsync();
        var email = await EmailOfAsync(op);
        Assert.Equal(0, await ThreadCountAsync(d.TenantId));

        var id = Guid.NewGuid();
        var sent = await OpsSentAsync(op, d.TenantId, "  Welcome to DealerDynamo  ", id);
        Assert.Equal(1, sent.GetProperty("seq").GetInt64());
        Assert.Equal("Staff", sent.GetProperty("senderKind").GetString());
        Assert.Equal(email, sent.GetProperty("sender").GetString());
        Assert.True(sent.GetProperty("mine").GetBoolean());
        Assert.Equal("Welcome to DealerDynamo", sent.GetProperty("body").GetString());
        Assert.Equal(1, await ThreadCountAsync(d.TenantId));
        Assert.Equal(0, await MemberCountAsync(d.TenantId)); // a staff post writes no member row
        var nudge = Assert.Single(_nudges.Entries, e => e.TenantId == d.TenantId);
        Assert.Equal((true, true, 1L), (nudge.FromStaff, nudge.Committed, nudge.Seq));

        // The same client id again: the stored message, nothing new, no nudge.
        var replay = await JsonAsync(await OpsSendAsync(op, d.TenantId, id, "Welcome to DealerDynamo"));
        Assert.Equal(1, replay.GetProperty("seq").GetInt64());
        Assert.Equal(sent.GetProperty("sentAt").GetDateTime(), replay.GetProperty("sentAt").GetDateTime());
        Assert.Equal(1, await MessageCountAsync(d.TenantId));
        Assert.Single(_nudges.Entries, e => e.TenantId == d.TenantId);

        var page = await OpsPageAsync(op, d.TenantId);
        Assert.Equal(1, page.GetProperty("lastSeq").GetInt64());
        Assert.False(page.GetProperty("closed").GetBoolean());
        Assert.False(page.GetProperty("hasEarlier").GetBoolean());
        Assert.Equal(0, await MemberCountAsync(d.TenantId)); // nor does a staff read

        // Started by staff: listed, answered. The dealer finds the same conversation.
        Assert.False(IsWaiting(Row(await InboxAsync(op), d.TenantId)));
        var thread = await JsonAsync(await d[0].Client.GetAsync("/api/chat/support"));
        Assert.Equal(1, thread.GetProperty("lastSeq").GetInt64());
        Assert.Equal(1, await ThreadCountAsync(d.TenantId));
    }

    [Fact]
    public async Task Staff_see_their_own_messages_as_mine_and_others_by_address()
    {
        var d = await DealershipAsync(1, 0);
        await DealerSentAsync(d[0], await OpenSupportAsync(d[0]), "From the dealer");
        var me = await OperatorAsync();
        var other = await OperatorAsync();
        var myEmail = await EmailOfAsync(me);
        var otherEmail = await EmailOfAsync(other);
        await OpsSentAsync(me, d.TenantId, "From me");
        await OpsSentAsync(other, d.TenantId, "From a colleague");

        var items = (await OpsPageAsync(me, d.TenantId)).GetProperty("items").EnumerateArray()
            .Select(i => (Kind: i.GetProperty("senderKind").GetString(), Sender: i.GetProperty("sender").GetString(), Mine: i.GetProperty("mine").GetBoolean(),
                Body: i.GetProperty("body").GetString()))
            .ToList();
        Assert.Equal(
            [("User", ChatTestUsers.DisplayName(0), false, "From the dealer"), ("Staff", myEmail, true, "From me"), ("Staff", otherEmail, false, "From a colleague")],
            items);
        var theirs = (await OpsPageAsync(other, d.TenantId)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("mine").GetBoolean());
        Assert.Equal([false, false, true], theirs);

        // An account that no longer exists is shown as DealerDynamo staff.
        await using (var scope = _api.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            var account = await users.FindByIdAsync(other.AccountId.ToString("D"));
            Assert.True((await users.DeleteAsync(account!)).Succeeded);
        }
        var senders = (await OpsPageAsync(me, d.TenantId)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("sender").GetString());
        Assert.Equal([ChatTestUsers.DisplayName(0), myEmail, FormerStaff], senders);
    }

    [Fact]
    public async Task A_suspended_dealer_can_be_read_and_written()
    {
        var d = await DealershipAsync(1, 0);
        await DealerSentAsync(d[0], await OpenSupportAsync(d[0]), "Before the suspension");
        var op = await OperatorAsync();
        await SetStatusAsync(op, d.TenantId, "Suspended");

        var inbox = await InboxAsync(op);
        var row = Row(inbox, d.TenantId);
        Assert.Equal("Suspended", row.GetProperty("status").GetString());
        Assert.True(IsWaiting(row));

        var page = await OpsPageAsync(op, d.TenantId);
        Assert.False(page.GetProperty("closed").GetBoolean());
        Assert.Equal(["Before the suspension"], Bodies(page));
        await OpsSentAsync(op, d.TenantId, "Seen when you are back");
        Assert.Equal(["Before the suspension", "Seen when you are back"], Bodies(await OpsPageAsync(op, d.TenantId)));
        Assert.False(IsWaiting(Row(await InboxAsync(op), d.TenantId)));
    }

    [Fact]
    public async Task A_closed_dealer_is_read_only()
    {
        var d = await DealershipAsync(1, 0);
        await DealerSentAsync(d[0], await OpenSupportAsync(d[0]), "Last words");
        var never = await DealershipAsync(1, 0);
        var op = await OperatorAsync();
        await SetStatusAsync(op, d.TenantId, "Closed");
        await SetStatusAsync(op, never.TenantId, "Closed");

        var page = await OpsPageAsync(op, d.TenantId);
        Assert.True(page.GetProperty("closed").GetBoolean());
        Assert.Equal(["Last words"], Bodies(page));
        var problem = await ProblemAsync(await OpsSendAsync(op, d.TenantId, Guid.NewGuid(), "Too late"), HttpStatusCode.Conflict, TenantClosedType);
        Assert.DoesNotContain("Too late", problem.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, await MessageCountAsync(d.TenantId));

        // A closed dealer without a conversation gets none.
        var empty = await OpsPageAsync(op, never.TenantId);
        Assert.True(empty.GetProperty("closed").GetBoolean());
        Assert.Empty(Bodies(empty));
        await ProblemAsync(await OpsSendAsync(op, never.TenantId, Guid.NewGuid(), "Hello"), HttpStatusCode.Conflict, TenantClosedType);
        Assert.Equal(0, await ThreadCountAsync(never.TenantId));
        foreach (var t in new[] { d.TenantId, never.TenantId })
            Assert.Equal(0, await ScalarAsync(t, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:ChatMessage'", ("@t", t)));
    }

    [Fact]
    public async Task A_staff_message_is_audited_without_its_text()
    {
        var d = await DealershipAsync(1, 0);
        var op = await OperatorAsync();
        var marker = "chat-audit-marker-" + Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid();
        var sent = await OpsSentAsync(op, d.TenantId, marker, id);
        await JsonAsync(await OpsSendAsync(op, d.TenantId, id, marker)); // a replay writes nothing more
        await OpsPageAsync(op, d.TenantId);

        var message = Assert.Single(await QueryAsync(d.TenantId, "SELECT Id, ThreadId FROM chat.Message WHERE TenantId = @t", ("@t", d.TenantId)));
        var row = Assert.Single(await QueryAsync(d.TenantId,
            "SELECT EntityType, EntityId, ActorTier, OperatorSubject, AfterJson FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:ChatMessage'",
            ("@t", d.TenantId)));
        Assert.Equal("ChatMessage", row[0]);
        Assert.Equal(message[0], row[1]);
        Assert.Equal("Operator", row[2]);
        Assert.Equal(op.AccountId.ToString("D"), row[3]);
        var json = JsonDocument.Parse((string)row[4]!).RootElement;
        Assert.Equal(op.AccountId.ToString("D"), json.GetProperty("Operator").GetString());
        Assert.Equal((Guid)message[1]!, json.GetProperty("ThreadId").GetGuid());
        Assert.Equal(sent.GetProperty("seq").GetInt64(), json.GetProperty("Seq").GetInt64());

        Assert.Equal(0, await ScalarAsync(d.TenantId,
            "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND (AfterJson LIKE @m OR BeforeJson LIKE @m OR Reason LIKE @m)",
            ("@t", d.TenantId), ("@m", "%" + marker + "%")));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(marker, StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- rules

    [Fact]
    public async Task Ops_chat_refuses_the_view_as_header()
    {
        var d = await DealershipAsync(1, 0);
        var op = await OperatorAsync();
        var requests = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Get, "/ops/chat/inbox"),
            (HttpMethod.Get, $"/ops/tenants/{d.TenantId}/chat/messages"),
            (HttpMethod.Post, $"/ops/tenants/{d.TenantId}/chat/messages"),
        };
        foreach (var (method, path) in requests)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("X-Impersonate-Tenant", d.TenantId.ToString());
            if (method == HttpMethod.Post)
                request.Content = JsonContent.Create(new { clientMessageId = Guid.NewGuid(), body = "As the dealer" });
            await ProblemAsync(await op.Client.SendAsync(request), HttpStatusCode.Forbidden, ForbiddenType);
        }
        Assert.Equal(0, await ThreadCountAsync(d.TenantId));
        Assert.Empty(Mine(await InboxAsync(op), d.TenantId));
    }

    [Fact]
    public async Task Ops_chat_validates_and_answers_unknown_dealers_with_not_found()
    {
        var d = await DealershipAsync(1, 0);
        var op = await OperatorAsync();
        var unknown = Guid.NewGuid();
        await ProblemAsync(await OpsListAsync(op, unknown), HttpStatusCode.NotFound, NotFoundType);
        await ProblemAsync(await OpsSendAsync(op, unknown, Guid.NewGuid(), "Hello"), HttpStatusCode.NotFound, NotFoundType);

        async Task Invalid(HttpResponseMessage response, string field) =>
            Assert.True((await ProblemAsync(response, HttpStatusCode.BadRequest, ValidationType)).GetProperty("errors").TryGetProperty(field, out _), field);
        await Invalid(await OpsSendAsync(op, d.TenantId, null, "Hello"), "clientMessageId");
        await Invalid(await OpsSendAsync(op, d.TenantId, Guid.Empty, "Hello"), "clientMessageId");
        await Invalid(await OpsSendAsync(op, d.TenantId, Guid.NewGuid(), null), "body");
        await Invalid(await OpsSendAsync(op, d.TenantId, Guid.NewGuid(), " ​﻿ "), "body");
        await Invalid(await OpsSendAsync(op, d.TenantId, Guid.NewGuid(), new string('x', 4001)), "body");
        await Invalid(await OpsListAsync(op, d.TenantId, "?take=0"), "take");
        await Invalid(await OpsListAsync(op, d.TenantId, "?take=101"), "take");
        await Invalid(await OpsListAsync(op, d.TenantId, "?before=1&after=0"), "before");
        await Invalid(await OpsListAsync(op, d.TenantId, "?before=0"), "before");
        await Invalid(await OpsListAsync(op, d.TenantId, "?after=-1"), "after");
        Assert.Equal(0, await ThreadCountAsync(d.TenantId));

        await OpsSentAsync(op, d.TenantId, new string('x', 4000));
        await OpsSentAsync(op, d.TenantId, "Second");
        var page = await OpsPageAsync(op, d.TenantId, "?take=1");
        Assert.Equal(["Second"], Bodies(page));
        Assert.True(page.GetProperty("hasEarlier").GetBoolean());
        Assert.Equal(2, page.GetProperty("lastSeq").GetInt64());
        Assert.Single(Bodies(await OpsPageAsync(op, d.TenantId, "?before=2")));
        Assert.Equal(["Second"], Bodies(await OpsPageAsync(op, d.TenantId, "?after=1")));
    }

    [Fact]
    public async Task Staff_sends_are_limited_per_staff_account()
    {
        var d = await DealershipAsync(1, 0);
        var e = await DealershipAsync(1, 0);
        var op = await OperatorAsync();
        for (var i = 0; i < ChatRateLimit.Limit; i++)
            await OpsSentAsync(op, i % 2 == 0 ? d.TenantId : e.TenantId, $"Message {i}");

        // Per staff account across dealerships: the next one is refused wherever it goes, with Retry-After.
        var refused = await OpsSendAsync(op, d.TenantId, Guid.NewGuid(), "One too many");
        await ProblemAsync(refused, HttpStatusCode.TooManyRequests, RateLimitedType);
        Assert.NotNull(refused.Headers.RetryAfter);
        await ProblemAsync(await OpsSendAsync(op, e.TenantId, Guid.NewGuid(), "One too many"), HttpStatusCode.TooManyRequests, RateLimitedType);
        Assert.Equal(ChatRateLimit.Limit, await MessageCountAsync(d.TenantId) + await MessageCountAsync(e.TenantId));

        // Another staff member is not limited by it.
        await OpsSentAsync(await OperatorAsync(), d.TenantId, "From a colleague");
    }

    /// <summary>The host's rate limiter with every window stretched to an hour: a test's count cannot expire however slow the runner.</summary>
    private sealed class HourWindows(IRateLimiter inner) : IRateLimiter
    {
        public Task<RateLimitResult> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct) => inner.HitAsync(key, limit, TimeSpan.FromHours(1), ct);

        public Task<RateLimitResult> PeekAsync(string key, int limit, CancellationToken ct) => inner.PeekAsync(key, limit, ct);
    }

    [Fact]
    public async Task A_staff_replay_is_not_counted_against_the_limit()
    {
        await using var api = new ApiFactory(_platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IChatNudges>(_nudges);
                services.AddSingleton<IRateLimiter>(sp => new HourWindows(ActivatorUtilities.CreateInstance<RedisRateLimiter>(sp)));
            },
        };
        var d = await ChatTestUsers.CreateDealershipAsync(api, Sql, 1, 0);
        var op = await OperatorSignIn.CreateAsync(api.Services, api.NewClient, api.Time);

        // All but two of the allowance, the first of them under an id that is then replayed.
        var replayed = Guid.NewGuid();
        await OpsSentAsync(op, d.TenantId, "Message 0", replayed);
        for (var i = 1; i < ChatRateLimit.Limit - 2; i++)
            await OpsSentAsync(op, d.TenantId, $"Message {i}");

        // More replays than the allowance left: each answers the stored message (200) and spends nothing.
        for (var i = 0; i < 3; i++)
            Assert.Equal(1, (await JsonAsync(await OpsSendAsync(op, d.TenantId, replayed, "Message 0"))).GetProperty("seq").GetInt64());

        // The two left are intact: both are sent, then the next is refused.
        for (var i = ChatRateLimit.Limit - 2; i < ChatRateLimit.Limit; i++)
            await OpsSentAsync(op, d.TenantId, $"Message {i}");
        await ProblemAsync(await OpsSendAsync(op, d.TenantId, Guid.NewGuid(), "One too many"), HttpStatusCode.TooManyRequests, RateLimitedType);
        Assert.Equal(ChatRateLimit.Limit, await MessageCountAsync(d.TenantId));
    }

    [Fact]
    public async Task Ops_chat_is_documented()
    {
        using var client = _api.NewClient();
        var root = await JsonAsync(await client.GetAsync("/openapi/v1.json"));
        var operations = root.GetProperty("paths").EnumerateObject()
            .Where(p => p.Name.StartsWith("/ops/chat", StringComparison.Ordinal) || p.Name.StartsWith("/ops/tenants/{tenantId}/chat", StringComparison.Ordinal))
            .SelectMany(p => p.Value.EnumerateObject().Select(o => $"{o.Name} {p.Name} {o.Value.GetProperty("operationId").GetString()}"))
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            ["get /ops/chat/inbox opsListChatInbox", "get /ops/tenants/{tenantId}/chat/messages opsListChatMessages",
                "post /ops/tenants/{tenantId}/chat/messages opsSendChatMessage"],
            operations);
        var schemas = root.GetProperty("components").GetProperty("schemas");
        Assert.Equal(["Trial", "Active", "Suspended", "Closed"],
            schemas.GetProperty("OpsChatInboxRow").GetProperty("properties").GetProperty("status").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["User", "Staff"],
            schemas.GetProperty("OpsChatMessageView").GetProperty("properties").GetProperty("senderKind").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.True(schemas.TryGetProperty("OpsSendChatMessage", out _));
    }

    // ---------------------------------------------------------------- people data encryption, Task 5

    /// <summary>
    /// E12: staff still see the dealership users' names on the support conversation, read through the people directory (the encrypted name of
    /// a converted user, even when the plain column says otherwise); a user whose name does not decrypt is "Name unavailable".
    /// </summary>
    [Fact]
    public async Task The_staff_chat_views_still_name_colleagues()
    {
        var d = await DealershipAsync(2, 0, 1);
        var support = await OpenSupportAsync(d[0]);
        await DealerSentAsync(d[0], support, "First question");
        await DealerSentAsync(d[1], support, "Second question");
        await TestPeople.DriftPlainNameAsync(Sql, d.TenantId, d[0].UserId, "Drifted Plain");
        await TestPeople.BreakAsync(Sql, d.TenantId, d[1].UserId);

        var items = (await OpsPageAsync(await OperatorAsync(), d.TenantId)).GetProperty("items");
        Assert.Equal([(ChatTestUsers.DisplayName(0), "First question"), ("Name unavailable", "Second question")],
            items.EnumerateArray().Select(i => (i.GetProperty("sender").GetString(), i.GetProperty("body").GetString())).ToList());
        Assert.All(items.EnumerateArray(), i => Assert.Equal("User", i.GetProperty("senderKind").GetString()));
    }
}

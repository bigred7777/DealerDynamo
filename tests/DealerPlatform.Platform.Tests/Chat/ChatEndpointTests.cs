using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Chat;
using DealerPlatform.Data.Platform;
using DealerPlatform.Platform.Tests.Infrastructure;
using DealerPlatform.Platform.Tests.Security;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Chat;

/// <summary>
/// Chat plan Task 2: the conversation endpoints for dealership users (<c>/api/chat</c>). A thread or user that is not the caller's to see
/// answers 404 exactly like one that does not exist; the support conversation needs <c>chat.support</c>; sends are idempotent per client
/// message id, gap-free in sequence, limited to 30 a minute, and never put their text in a log or a problem; nothing here works under
/// "view as dealer", and staff appear to dealers only as "DealerDynamo support".
/// </summary>
[Collection("platform")]
public sealed class ChatEndpointTests : IAsyncLifetime
{
    private const string NotFoundType = "https://dealer-platform/errors/not-found";
    private const string ForbiddenType = "https://dealer-platform/errors/forbidden";
    private const string TenantAccessDeniedType = "https://dealer-platform/errors/tenant-access-denied";
    private const string ConflictType = "https://dealer-platform/errors/conflict";
    private const string ValidationType = "https://dealer-platform/errors/validation-failed";
    private const string RateLimitedType = "https://dealer-platform/errors/rate-limited";
    private const string Support = "DealerDynamo support";

    private readonly PlatformFixture _platform;
    private readonly RecordingChatNudges _nudges = new();
    private readonly SwitchableKek _kek = new(TestPeople.KekProvider());
    private readonly ApiFactory _api;

    public ChatEndpointTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IChatNudges>(_nudges);
                services.AddSingleton<IKeyEncryptionKeyProvider>(_kek);
            },
        };
        _nudges.IsCommitted = IsCommittedAsync;
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- helpers

    private Task<ChatDealership> DealershipAsync(int users, params int[] withSupport) =>
        ChatTestUsers.CreateDealershipAsync(_api, Sql, users, withSupport);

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

    /// <summary>What a caller can tell two problems apart by (the correlation id aside).</summary>
    private static (int Status, string? Type, string? Title, string? Detail) Shape(JsonElement problem) => (
        problem.GetProperty("status").GetInt32(), problem.GetProperty("type").GetString(), problem.GetProperty("title").GetString(),
        problem.TryGetProperty("detail", out var detail) ? detail.GetString() : null);

    private static Task<HttpResponseMessage> PutDirectAsync(SignedInUser user, Guid other) =>
        user.Client.PutAsync($"/api/chat/direct/{other}", null);

    private static async Task<Guid> OpenDirectAsync(SignedInUser user, Guid other) =>
        (await JsonAsync(await PutDirectAsync(user, other))).GetProperty("id").GetGuid();

    private static async Task<Guid> OpenSupportAsync(SignedInUser user) =>
        (await JsonAsync(await user.Client.GetAsync("/api/chat/support"))).GetProperty("id").GetGuid();

    private static Task<HttpResponseMessage> PostAsync(SignedInUser user, Guid threadId, object body) =>
        user.Client.PostAsJsonAsync($"/api/chat/threads/{threadId}/messages", body);

    private static Task<HttpResponseMessage> SendAsync(SignedInUser user, Guid threadId, Guid? clientMessageId, string? body) =>
        PostAsync(user, threadId, new { clientMessageId, body });

    private static async Task<JsonElement> SentAsync(SignedInUser user, Guid threadId, string body, Guid? clientMessageId = null) =>
        await JsonAsync(await SendAsync(user, threadId, clientMessageId ?? Guid.NewGuid(), body), HttpStatusCode.Created);

    private static Task<HttpResponseMessage> ListAsync(SignedInUser user, Guid threadId, string query = "") =>
        user.Client.GetAsync($"/api/chat/threads/{threadId}/messages{query}");

    private static async Task<JsonElement> PageAsync(SignedInUser user, Guid threadId, string query = "") =>
        await JsonAsync(await ListAsync(user, threadId, query));

    private static long[] Seqs(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("seq").GetInt64())];

    private static Task<HttpResponseMessage> MarkReadAsync(SignedInUser user, Guid threadId, long? seq) =>
        user.Client.PutAsJsonAsync($"/api/chat/threads/{threadId}/read", new { seq });

    private async Task<List<object?[]>> QueryAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.QueryAsync(admin, sql, args);
    }

    private async Task<long> ScalarAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return Convert.ToInt64(await Db.ScalarAsync(admin, sql, args), System.Globalization.CultureInfo.InvariantCulture);
    }

    private Task<long> MessageCountAsync(Guid tenantId, Guid threadId) =>
        ScalarAsync(tenantId, "SELECT COUNT(*) FROM chat.Message WHERE TenantId = @t AND ThreadId = @th", ("@t", tenantId), ("@th", threadId));

    private Task<long> LastSeqAsync(Guid tenantId, Guid threadId) =>
        ScalarAsync(tenantId, "SELECT LastSeq FROM chat.Thread WHERE TenantId = @t AND Id = @th", ("@t", tenantId), ("@th", threadId));

    /// <summary>Whether the message is committed: READPAST skips a row still locked by an open transaction instead of waiting for it.</summary>
    private async Task<bool> IsCommittedAsync(Guid tenantId, Guid threadId, long seq) =>
        await ScalarAsync(tenantId, "SELECT COUNT(*) FROM chat.Message WITH (READPAST) WHERE TenantId = @t AND ThreadId = @th AND Seq = @s",
            ("@t", tenantId), ("@th", threadId), ("@s", seq)) == 1;

    /// <summary>The 404 a random (non-existent) thread id gets on each thread route, to compare "not yours" against.</summary>
    private static async Task<(int, string?, string?, string?)[]> ThreadRoutesAsync(SignedInUser user, Guid threadId, HttpStatusCode status, string type) =>
    [
        Shape(await ProblemAsync(await ListAsync(user, threadId), status, type)),
        Shape(await ProblemAsync(await ListAsync(user, threadId, "?after=0"), status, type)),
        Shape(await ProblemAsync(await SendAsync(user, threadId, Guid.NewGuid(), "Are you there?"), status, type)),
        Shape(await ProblemAsync(await MarkReadAsync(user, threadId, 1), status, type)),
    ];

    // ---------------------------------------------------------------- Review Focus

    [Fact]
    public async Task Other_dealerships_ids_are_not_found_everywhere()
    {
        var a = await DealershipAsync(2, 0);
        var b = await DealershipAsync(2, 0);
        var bDirect = await OpenDirectAsync(b[0], b[1].UserId);
        await SentAsync(b[0], bDirect, "Lot inventory for Tuesday");
        var bSupport = await OpenSupportAsync(b[0]);
        await SentAsync(b[0], bSupport, "Our texts are not going out");

        var unknown = await ThreadRoutesAsync(a[0], Guid.NewGuid(), HttpStatusCode.NotFound, NotFoundType);
        Assert.Equal(unknown, await ThreadRoutesAsync(a[0], bDirect, HttpStatusCode.NotFound, NotFoundType));
        Assert.Equal(unknown, await ThreadRoutesAsync(a[0], bSupport, HttpStatusCode.NotFound, NotFoundType));

        var unknownUser = Shape(await ProblemAsync(await PutDirectAsync(a[0], Guid.NewGuid()), HttpStatusCode.NotFound, NotFoundType));
        Assert.Equal(unknownUser, Shape(await ProblemAsync(await PutDirectAsync(a[0], b[1].UserId), HttpStatusCode.NotFound, NotFoundType)));

        // A's own support conversation is its own, and empty: nothing of B leaks into it.
        var aSupport = await OpenSupportAsync(a[0]);
        Assert.NotEqual(bSupport, aSupport);
        var page = await PageAsync(a[0], aSupport);
        Assert.Empty(page.GetProperty("items").EnumerateArray());
        Assert.Equal(0, page.GetProperty("lastSeq").GetInt64());

        // B is untouched: still one message per thread, nobody of A became a member, and only B's two sends nudged.
        Assert.Equal(1, await MessageCountAsync(b.TenantId, bDirect));
        Assert.Equal(1, await MessageCountAsync(b.TenantId, bSupport));
        Assert.Equal(0, await ScalarAsync(b.TenantId, "SELECT COUNT(*) FROM chat.ThreadMember WHERE UserId = @u", ("@u", a[0].UserId)));
        Assert.Equal(0, await ScalarAsync(a.TenantId, "SELECT COUNT(*) FROM chat.Message WHERE TenantId = @t", ("@t", a.TenantId)));
        Assert.All(_nudges.Entries, n => Assert.Equal(b.TenantId, n.TenantId));
        Assert.Equal(2, _nudges.Entries.Count);
    }

    [Fact]
    public async Task A_direct_thread_is_closed_to_a_third_colleague()
    {
        var d = await DealershipAsync(3);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);
        await SentAsync(d[0], thread, "Can you cover the floor at noon?");

        var unknown = await ThreadRoutesAsync(d[2], Guid.NewGuid(), HttpStatusCode.NotFound, NotFoundType);
        Assert.Equal(unknown, await ThreadRoutesAsync(d[2], thread, HttpStatusCode.NotFound, NotFoundType));

        Assert.Equal(1, await MessageCountAsync(d.TenantId, thread));
        Assert.Equal(0, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.ThreadMember WHERE ThreadId = @th AND UserId = @u",
            ("@th", thread), ("@u", d[2].UserId)));
        Assert.Single(_nudges.Messages(thread));
        // The two members still read it.
        Assert.Equal(new[] { 1L }, Seqs(await PageAsync(d[1], thread)));
    }

    [Fact]
    public async Task Support_needs_the_permission()
    {
        var d = await DealershipAsync(2, 0);
        await ProblemAsync(await d[1].Client.GetAsync("/api/chat/support"), HttpStatusCode.Forbidden, ForbiddenType);
        Assert.Equal(0, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Thread WHERE TenantId = @t", ("@t", d.TenantId)));

        var support = await JsonAsync(await d[0].Client.GetAsync("/api/chat/support"));
        Assert.Equal("Support", support.GetProperty("kind").GetString());
        var thread = support.GetProperty("id").GetGuid();
        await SentAsync(d[0], thread, "Please call us about the invoice");

        // On the thread routes the support conversation is simply not there for someone without the permission.
        var unknown = await ThreadRoutesAsync(d[1], Guid.NewGuid(), HttpStatusCode.NotFound, NotFoundType);
        Assert.Equal(unknown, await ThreadRoutesAsync(d[1], thread, HttpStatusCode.NotFound, NotFoundType));
        Assert.Equal(1, await MessageCountAsync(d.TenantId, thread));
        Assert.Equal(0, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.ThreadMember WHERE ThreadId = @th AND UserId = @u",
            ("@th", thread), ("@u", d[1].UserId)));
        Assert.Single(_nudges.Messages(thread));
    }

    [Fact]
    public async Task Replaying_a_client_message_id_returns_the_stored_message()
    {
        var d = await DealershipAsync(2, 0, 1);
        var thread = await OpenSupportAsync(d[0]);
        var id = Guid.NewGuid();

        var first = await SentAsync(d[0], thread, "The first words", id);
        Assert.Equal(1, first.GetProperty("seq").GetInt64());
        var nudge = Assert.Single(_nudges.Messages(thread));
        Assert.Equal((d.TenantId, 1L, false, true), (nudge.TenantId, nudge.Seq!.Value, nudge.FromStaff!.Value, nudge.Committed));
        var inbox = await QueryAsync(d.TenantId, "SELECT LastMessageAt, WaitingSince FROM chat.SupportInbox WHERE TenantId = @t", ("@t", d.TenantId));

        // Later, the same id with another text (a retry after an edit, or a bug): the stored message, unchanged, and nothing else moves.
        _api.Time.Advance(TimeSpan.FromMinutes(2));
        var replay = await JsonAsync(await SendAsync(d[0], thread, id, "Different words"), HttpStatusCode.OK);
        Assert.Equal(first.GetRawText(), replay.GetRawText());
        Assert.Equal(1, await MessageCountAsync(d.TenantId, thread));
        Assert.Equal(1, await LastSeqAsync(d.TenantId, thread));
        Assert.Equal(inbox[0], (await QueryAsync(d.TenantId, "SELECT LastMessageAt, WaitingSince FROM chat.SupportInbox WHERE TenantId = @t", ("@t", d.TenantId)))[0]);
        Assert.Single(_nudges.Messages(thread));

        // The id is the sender's: a colleague using the same id writes a message of their own.
        var other = await SentAsync(d[1], thread, "Another sender", id);
        Assert.Equal(2, other.GetProperty("seq").GetInt64());
        Assert.Equal(2, _nudges.Messages(thread).Count);

        // Two presses of one new id at once: one message.
        var twice = Guid.NewGuid();
        var responses = await Task.WhenAll(SendAsync(d[0], thread, twice, "Pressed twice"), SendAsync(d[0], thread, twice, "Pressed twice"));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], responses.Select(r => r.StatusCode).Order());
        var seqs = await Task.WhenAll(responses.Select(async r => (await JsonAsync(r, r.StatusCode)).GetProperty("seq").GetInt64()));
        Assert.Equal(3, Assert.Single(seqs.Distinct()));
        Assert.Equal(3, await MessageCountAsync(d.TenantId, thread));
        Assert.Equal(3, _nudges.Messages(thread).Count);
    }

    [Fact]
    public async Task Concurrent_sends_get_distinct_consecutive_sequences()
    {
        var d = await DealershipAsync(2);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);

        var sends = Enumerable.Range(0, 10).SelectMany(i => new[] { (d[0], i), (d[1], i) })
            .Select(async x => (await SentAsync(x.Item1, thread, $"Message {x.i}")).GetProperty("seq").GetInt64())
            .ToList();
        var seqs = await Task.WhenAll(sends);

        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), seqs.Order());
        var stored = (await QueryAsync(d.TenantId, "SELECT Seq FROM chat.Message WHERE TenantId = @t AND ThreadId = @th ORDER BY Seq",
            ("@t", d.TenantId), ("@th", thread))).Select(r => (long)r[0]!);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), stored);
        Assert.Equal(20, await LastSeqAsync(d.TenantId, thread));
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), _nudges.Messages(thread).Select(n => n.Seq!.Value).Order());
        Assert.All(_nudges.Messages(thread), n => Assert.True(n.Committed));
    }

    [Fact]
    public async Task Message_times_never_run_against_sequence_order()
    {
        var d = await DealershipAsync(3, 0, 1, 2);
        var thread = await OpenSupportAsync(d[0]);
        async Task<List<(long Seq, DateTime SentAt)>> StoredAsync() =>
            [.. (await QueryAsync(d.TenantId, "SELECT Seq, SentAt FROM chat.Message WHERE TenantId = @t AND ThreadId = @th ORDER BY Seq",
                ("@t", d.TenantId), ("@th", thread))).Select(r => ((long)r[0]!, (DateTime)r[1]!))];
        async Task<(DateTime Thread, DateTime Inbox)> LastAtAsync()
        {
            var threadAt = (await QueryAsync(d.TenantId, "SELECT LastMessageAt FROM chat.Thread WHERE TenantId = @t AND Id = @th", ("@t", d.TenantId), ("@th", thread)))[0][0];
            var inboxAt = (await QueryAsync(d.TenantId, "SELECT LastMessageAt FROM chat.SupportInbox WHERE TenantId = @t", ("@t", d.TenantId)))[0][0];
            return ((DateTime)threadAt!, (DateTime)inboxAt!);
        }

        // The host's clock moves back between two sends (another host with a slower clock): the later message is not dated earlier.
        var first = await SentAsync(d[0], thread, "Before the clock moved");
        _api.Time.Advance(TimeSpan.FromMinutes(-5));
        var second = await SentAsync(d[1], thread, "After the clock moved");
        Assert.True(second.GetProperty("sentAt").GetDateTime() >= first.GetProperty("sentAt").GetDateTime(),
            $"{second.GetProperty("sentAt")} is earlier than {first.GetProperty("sentAt")}");

        // Many senders at once: times follow the sequence, and the thread and the inbox hold the last message's time.
        await Task.WhenAll(Enumerable.Range(0, 5).SelectMany(i => new[] { d[0], d[1], d[2] }.Select(u => SentAsync(u, thread, $"Burst {i}"))));
        var stored = await StoredAsync();
        Assert.Equal(17, stored.Count);
        for (var i = 1; i < stored.Count; i++)
            Assert.True(stored[i].SentAt >= stored[i - 1].SentAt, $"seq {stored[i].Seq} at {stored[i].SentAt:O} is earlier than seq {stored[i - 1].Seq} at {stored[i - 1].SentAt:O}");
        Assert.Equal((stored[^1].SentAt, stored[^1].SentAt), await LastAtAsync());
    }

    /// <summary>
    /// Final fix A1: the test database runs with read-committed snapshot OFF (the harsher mode), where a user's send (thread lock, then
    /// their member row) can deadlock with their own summary and colleague reads (member row, then thread). A deadlock victim (1205) is run
    /// again, so no request fails and the sequences stay gap-free, each message nudged once.
    /// </summary>
    [Fact]
    public async Task A_users_sends_and_own_reads_never_fail_on_a_deadlock()
    {
        var d = await DealershipAsync(2, 0);
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        var support = await OpenSupportAsync(d[0]);
        Assert.Equal(0, await ScalarAsync(d.TenantId, "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE name = DB_NAME()"));

        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var done = new CancellationTokenSource();
        async Task LoopAsync(string path)
        {
            while (!done.IsCancellationRequested)
            {
                using var response = await d[0].Client.GetAsync(path);
                if (!response.IsSuccessStatusCode)
                    failures.Enqueue($"GET {path}: {(int)response.StatusCode}");
            }
        }
        var readers = new[]
        {
            "/api/chat/summary", "/api/chat/colleagues", "/api/chat/summary", "/api/chat/colleagues",
            $"/api/chat/threads/{direct}/messages", $"/api/chat/threads/{support}/messages",
        }.Select(p => Task.Run(() => LoopAsync(p))).ToList();

        const int Each = 14; // 28 sends: under the 30 a minute per user.
        for (var i = 1; i <= Each; i++)
        {
            foreach (var thread in new[] { direct, support })
            {
                using var response = await SendAsync(d[0], thread, Guid.NewGuid(), $"Message {i}");
                if (response.StatusCode != HttpStatusCode.Created)
                    failures.Enqueue($"POST {thread}: {(int)response.StatusCode}");
            }
        }
        await done.CancelAsync();
        await Task.WhenAll(readers);

        Assert.Empty(failures);
        foreach (var thread in new[] { direct, support })
        {
            var stored = (await QueryAsync(d.TenantId, "SELECT Seq FROM chat.Message WHERE TenantId = @t AND ThreadId = @th ORDER BY Seq",
                ("@t", d.TenantId), ("@th", thread))).Select(r => (long)r[0]!);
            Assert.Equal(Enumerable.Range(1, Each).Select(i => (long)i), stored);
            Assert.Equal(Each, await LastSeqAsync(d.TenantId, thread));
            Assert.Equal(Enumerable.Range(1, Each).Select(i => (long)i), _nudges.Messages(thread).Select(n => n.Seq!.Value).Order());
        }
    }

    // ---------------------------------------------------------------- conversations

    [Fact]
    public async Task A_direct_thread_is_created_once_from_either_side()
    {
        var d = await DealershipAsync(3);
        var opened = await JsonAsync(await PutDirectAsync(d[0], d[1].UserId));
        Assert.Equal("Direct", opened.GetProperty("kind").GetString());
        Assert.Equal(0, opened.GetProperty("lastSeq").GetInt64());
        Assert.Equal(0, opened.GetProperty("lastReadSeq").GetInt64());
        Assert.Equal(opened.GetProperty("id").GetGuid(), await OpenDirectAsync(d[1], d[0].UserId));
        Assert.Equal(opened.GetProperty("id").GetGuid(), await OpenDirectAsync(d[0], d[1].UserId));

        // Both sides at once, twice each: still one thread.
        var ids = await Task.WhenAll(
            OpenDirectAsync(d[1], d[2].UserId), OpenDirectAsync(d[2], d[1].UserId), OpenDirectAsync(d[1], d[2].UserId), OpenDirectAsync(d[2], d[1].UserId));
        Assert.Single(ids.Distinct());
        Assert.NotEqual(opened.GetProperty("id").GetGuid(), ids[0]);

        Assert.Equal(2, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Thread WHERE TenantId = @t AND Kind = N'Direct'", ("@t", d.TenantId)));
        Assert.Equal(2, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.ThreadMember WHERE TenantId = @t AND ThreadId = @th",
            ("@t", d.TenantId), ("@th", ids[0])));
    }

    [Fact]
    public async Task Opening_a_thread_with_oneself_is_not_found()
    {
        var d = await DealershipAsync(1);
        var unknown = Shape(await ProblemAsync(await PutDirectAsync(d[0], Guid.NewGuid()), HttpStatusCode.NotFound, NotFoundType));
        Assert.Equal(unknown, Shape(await ProblemAsync(await PutDirectAsync(d[0], d[0].UserId), HttpStatusCode.NotFound, NotFoundType)));
        Assert.Equal(0, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Thread WHERE TenantId = @t", ("@t", d.TenantId)));
    }

    [Fact]
    public async Task A_disabled_colleague_cannot_be_written_to_but_history_stays_readable()
    {
        var d = await DealershipAsync(2);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);
        await SentAsync(d[1], thread, "Last day on Friday");
        await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, d[1].UserId, UserStatus.Disabled);

        var refused = await ProblemAsync(await PutDirectAsync(d[0], d[1].UserId), HttpStatusCode.Conflict, ConflictType);
        Assert.Equal("chat-user-disabled", refused.GetProperty("reasonCode").GetString());
        var send = await ProblemAsync(await SendAsync(d[0], thread, Guid.NewGuid(), "Are you still there?"), HttpStatusCode.Conflict, ConflictType);
        Assert.Equal("chat-user-disabled", send.GetProperty("reasonCode").GetString());
        Assert.Equal(1, await MessageCountAsync(d.TenantId, thread));

        var page = await PageAsync(d[0], thread);
        Assert.Equal([1L], Seqs(page));
        Assert.Equal(ChatTestUsers.DisplayName(1), page.GetProperty("items")[0].GetProperty("sender").GetString());
        await JsonAsync(await MarkReadAsync(d[0], thread, 1), HttpStatusCode.NoContent);

        // An invited user who never signed in is not Active either.
        var (invited, _) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId);
        var notYet = await ProblemAsync(await PutDirectAsync(d[0], invited), HttpStatusCode.Conflict, ConflictType);
        Assert.Equal("chat-user-disabled", notYet.GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Messages_page_backwards_and_catch_up_forwards()
    {
        var d = await DealershipAsync(2);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);
        for (var i = 1; i <= 7; i++)
            await SentAsync(d[i % 2], thread, $"Note {i}");

        var newest = await PageAsync(d[0], thread, "?take=3");
        Assert.Equal([5L, 6L, 7L], Seqs(newest));
        Assert.True(newest.GetProperty("hasEarlier").GetBoolean());
        Assert.Equal(7, newest.GetProperty("lastSeq").GetInt64());

        var earlier = await PageAsync(d[0], thread, "?before=5&take=3");
        Assert.Equal([2L, 3L, 4L], Seqs(earlier));
        Assert.True(earlier.GetProperty("hasEarlier").GetBoolean());
        var first = await PageAsync(d[0], thread, "?before=2&take=3");
        Assert.Equal([1L], Seqs(first));
        Assert.False(first.GetProperty("hasEarlier").GetBoolean());

        Assert.Equal(new[] { 5L, 6L }, Seqs(await PageAsync(d[0], thread, "?after=4&take=2")));
        var caughtUp = await PageAsync(d[0], thread, "?after=7");
        Assert.Empty(Seqs(caughtUp));
        Assert.Equal(7, caughtUp.GetProperty("lastSeq").GetInt64());
        Assert.Equal(Enumerable.Range(1, 7).Select(i => (long)i), Seqs(await PageAsync(d[0], thread)));
        Assert.Equal("Note 7", (await PageAsync(d[0], thread, "?take=1")).GetProperty("items")[0].GetProperty("body").GetString());

        foreach (var (query, field) in new[]
                 {
                     ("?take=0", "take"), ("?take=101", "take"), ("?before=3&after=1", "before"), ("?before=0", "before"), ("?after=-1", "after"),
                 })
        {
            var problem = await ProblemAsync(await ListAsync(d[0], thread, query), HttpStatusCode.BadRequest, ValidationType);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{query}: {problem}");
        }

        // Final fix S2: a value of the wrong type is a 400 validation-failed too (not a 500), with the fixed detail and no Error logged. The
        // echo checks look for text that cannot occur in the body's own random ids (lowercase hex correlation and trace ids): upper case and
        // letters past f.
        foreach (var (query, value) in new[]
                 {
                     ("?take=not-a-number-ZZ", "not-a-number-ZZ"), ("?before=XQ-ZZ", "XQ-ZZ"), ("?after=9999999999999999999999", null),
                 })
        {
            var response = await ListAsync(d[0], thread, query);
            var text = await response.Content.ReadAsStringAsync();
            var problem = await ProblemAsync(response, HttpStatusCode.BadRequest, ValidationType);
            Assert.Equal("The request is not valid.", problem.GetProperty("title").GetString());
            Assert.Equal(DealerPlatform.Api.Hosting.BadRequestExceptionHandler.Detail, problem.GetProperty("detail").GetString());
            Assert.False(problem.TryGetProperty("errors", out _), text);
            if (value is not null)
                Assert.DoesNotContain(value, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Int", text, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task Sender_names_are_display_names_and_mine_is_set()
    {
        var d = await DealershipAsync(2, 0, 1);
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        var mine = await SentAsync(d[0], direct, "From me");
        Assert.Equal((ChatTestUsers.DisplayName(0), true), (mine.GetProperty("sender").GetString(), mine.GetProperty("mine").GetBoolean()));
        await SentAsync(d[1], direct, "From my colleague");

        var items = (await PageAsync(d[0], direct)).GetProperty("items");
        Assert.Equal((ChatTestUsers.DisplayName(0), d[0].UserId, true),
            (items[0].GetProperty("sender").GetString(), items[0].GetProperty("senderUserId").GetGuid(), items[0].GetProperty("mine").GetBoolean()));
        Assert.Equal((ChatTestUsers.DisplayName(1), d[1].UserId, false),
            (items[1].GetProperty("sender").GetString(), items[1].GetProperty("senderUserId").GetGuid(), items[1].GetProperty("mine").GetBoolean()));
        Assert.Equal(items[1].GetProperty("mine").GetBoolean(), !(await PageAsync(d[1], direct)).GetProperty("items")[1].GetProperty("mine").GetBoolean());

        // A staff reply (written the way Task 4's staff path will store it): dealers see only "DealerDynamo support", never who wrote it.
        var support = await OpenSupportAsync(d[0]);
        await SentAsync(d[1], support, "Hello support");
        var staffSubject = Guid.NewGuid().ToString("D");
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, d.TenantId))
            await Db.ExecAsync(admin, """
                UPDATE chat.Thread SET LastSeq = 2, LastStaffSeq = 2 WHERE TenantId = @t AND Id = @th;
                INSERT chat.Message (Id, TenantId, ThreadId, Seq, SenderKind, SenderUserId, StaffSubject, Body, SentAt, ClientMessageId, CreatedAt, UpdatedAt)
                VALUES (NEWID(), @t, @th, 2, N'Staff', NULL, @s, N'Happy to help', SYSUTCDATETIME(), NEWID(), SYSUTCDATETIME(), SYSUTCDATETIME());
                """, ("@t", d.TenantId), ("@th", support), ("@s", staffSubject));
        var raw = await (await ListAsync(d[0], support)).Content.ReadAsStringAsync();
        var staff = JsonDocument.Parse(raw).RootElement.GetProperty("items")[1];
        Assert.Equal(Support, staff.GetProperty("sender").GetString());
        Assert.Equal(JsonValueKind.Null, staff.GetProperty("senderUserId").ValueKind);
        Assert.False(staff.GetProperty("mine").GetBoolean());
        Assert.DoesNotContain(staffSubject, raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_body_is_trimmed_and_bounded()
    {
        var d = await DealershipAsync(2);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);

        Assert.Equal("Trim me", (await SentAsync(d[0], thread, "  \n Trim me \t ")).GetProperty("body").GetString());
        var longest = new string('x', 4000);
        Assert.Equal(longest, (await SentAsync(d[0], thread, "   " + longest + "   ")).GetProperty("body").GetString());

        var tooLong = "secret-" + new string('y', 4000);
        foreach (var (clientMessageId, body, field) in new (Guid?, string?, string)[]
                 {
                     (Guid.NewGuid(), tooLong, "body"), (Guid.NewGuid(), "   \t ", "body"), (Guid.NewGuid(), null, "body"), (Guid.NewGuid(), "", "body"),
                     (Guid.NewGuid(), "\u200B", "body"), (Guid.NewGuid(), "\uFEFF", "body"), (Guid.NewGuid(), " \u200B\uFEFF\u200D\u0007 \u2060 ", "body"),
                     (null, "No id", "clientMessageId"), (Guid.Empty, "Empty id", "clientMessageId"),
                 })
        {
            var response = await SendAsync(d[0], thread, clientMessageId, body);
            var text = await response.Content.ReadAsStringAsync();
            var problem = await ProblemAsync(response, HttpStatusCode.BadRequest, ValidationType);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{field}: {text}");
            Assert.DoesNotContain("secret-", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Empty id", text, StringComparison.Ordinal);
        }
        // Invisible characters inside a real message are kept as they are (a zero-width joiner in an emoji sequence).
        var family = "Family \U0001F468\u200D\U0001F469\u200D\U0001F467";
        Assert.Equal(family, (await SentAsync(d[0], thread, family)).GetProperty("body").GetString());
        Assert.Equal(family, (string)(await QueryAsync(d.TenantId, "SELECT Body FROM chat.Message WHERE TenantId = @t AND ThreadId = @th AND Seq = 3",
            ("@t", d.TenantId), ("@th", thread)))[0][0]!);
        Assert.Equal(3, await MessageCountAsync(d.TenantId, thread));
        Assert.Equal(4000, await ScalarAsync(d.TenantId, "SELECT LEN(Body) FROM chat.Message WHERE TenantId = @t AND ThreadId = @th AND Seq = 2",
            ("@t", d.TenantId), ("@th", thread)));
    }

    [Fact]
    public async Task The_thirty_first_message_in_a_minute_is_refused()
    {
        var d = await DealershipAsync(2);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);
        var firstId = Guid.NewGuid();
        await SentAsync(d[0], thread, "Message 1", firstId);
        for (var i = 2; i <= 30; i++)
            await SentAsync(d[0], thread, $"Message {i}");

        var refused = await SendAsync(d[0], thread, Guid.NewGuid(), "Message 31");
        var retryAfter = refused.Headers.RetryAfter?.Delta;
        await ProblemAsync(refused, HttpStatusCode.TooManyRequests, RateLimitedType);
        Assert.NotNull(retryAfter);
        Assert.InRange(retryAfter!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
        Assert.Equal(30, await MessageCountAsync(d.TenantId, thread));

        // A replay is not a new message: still answered. The limit is per user: the colleague still writes.
        Assert.Equal(1, (await JsonAsync(await SendAsync(d[0], thread, firstId, "Message 1"), HttpStatusCode.OK)).GetProperty("seq").GetInt64());
        Assert.Equal(31, (await SentAsync(d[1], thread, "Slow down")).GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task Mark_read_never_moves_backwards()
    {
        var d = await DealershipAsync(2);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);
        for (var i = 1; i <= 5; i++)
            await SentAsync(d[0], thread, $"Item {i}");
        long ReadSeq(JsonElement page) => page.GetProperty("lastReadSeq").GetInt64();

        // Sending reads your own messages.
        Assert.Equal(5, ReadSeq(await PageAsync(d[0], thread)));
        Assert.Equal(0, ReadSeq(await PageAsync(d[1], thread)));

        await JsonAsync(await MarkReadAsync(d[1], thread, 3), HttpStatusCode.NoContent);
        Assert.Equal(3, ReadSeq(await PageAsync(d[1], thread)));
        await JsonAsync(await MarkReadAsync(d[1], thread, 2), HttpStatusCode.NoContent);
        Assert.Equal(3, ReadSeq(await PageAsync(d[1], thread)));
        await JsonAsync(await MarkReadAsync(d[1], thread, 99), HttpStatusCode.NoContent);
        Assert.Equal(5, ReadSeq(await PageAsync(d[1], thread)));
        Assert.Equal(5, (await JsonAsync(await PutDirectAsync(d[1], d[0].UserId))).GetProperty("lastReadSeq").GetInt64());

        await SentAsync(d[0], thread, "Item 6");
        await JsonAsync(await MarkReadAsync(d[1], thread, null), HttpStatusCode.NoContent);
        Assert.Equal(6, ReadSeq(await PageAsync(d[1], thread)));

        var problem = await ProblemAsync(await MarkReadAsync(d[1], thread, -1), HttpStatusCode.BadRequest, ValidationType);
        Assert.True(problem.GetProperty("errors").TryGetProperty("seq", out _));
        Assert.Equal(6, ReadSeq(await PageAsync(d[1], thread)));
    }

    [Fact]
    public async Task Support_thread_is_shared_by_every_permitted_user()
    {
        var d = await DealershipAsync(3, 0, 1);
        var opened = await Task.WhenAll(OpenSupportAsync(d[0]), OpenSupportAsync(d[1]), OpenSupportAsync(d[0]), OpenSupportAsync(d[1]));
        var thread = Assert.Single(opened.Distinct());
        Assert.Equal(1, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Thread WHERE TenantId = @t", ("@t", d.TenantId)));
        Assert.Equal(2, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.ThreadMember WHERE TenantId = @t AND ThreadId = @th",
            ("@t", d.TenantId), ("@th", thread)));

        await SentAsync(d[0], thread, "We need a second number");
        await SentAsync(d[1], thread, "For the service desk");
        var page = await PageAsync(d[1], thread);
        Assert.Equal([1L, 2L], Seqs(page));
        Assert.Equal([ChatTestUsers.DisplayName(0), ChatTestUsers.DisplayName(1)],
            page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("sender").GetString()));
        Assert.Equal((2L, 2L), (await LastSeqAsync(d.TenantId, thread),
            await ScalarAsync(d.TenantId, "SELECT LastDealerSeq FROM chat.Thread WHERE TenantId = @t AND Id = @th", ("@t", d.TenantId), ("@th", thread))));

        // The inbox shows the dealership waiting since its first unanswered message.
        var inbox = Assert.Single(await QueryAsync(d.TenantId, "SELECT LastMessageAt, WaitingSince FROM chat.SupportInbox WHERE TenantId = @t", ("@t", d.TenantId)));
        Assert.NotNull(inbox[1]);
        Assert.True((DateTime)inbox[1]! <= (DateTime)inbox[0]!);

        await ProblemAsync(await d[2].Client.GetAsync("/api/chat/support"), HttpStatusCode.Forbidden, ForbiddenType);
    }

    [Fact]
    public async Task A_dealership_user_can_never_post_as_staff()
    {
        var d = await DealershipAsync(2, 0);
        var support = await OpenSupportAsync(d[0]);
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        foreach (var thread in new[] { support, direct })
        {
            var sent = await JsonAsync(await PostAsync(d[0], thread, new
            {
                clientMessageId = Guid.NewGuid(), body = "Posing as staff", senderKind = "Staff", staffSubject = Guid.NewGuid().ToString("D"),
                senderUserId = d[1].UserId, sender = Support, mine = false, seq = 99,
            }), HttpStatusCode.Created);
            Assert.Equal((1L, ChatTestUsers.DisplayName(0), true, d[0].UserId),
                (sent.GetProperty("seq").GetInt64(), sent.GetProperty("sender").GetString(), sent.GetProperty("mine").GetBoolean(), sent.GetProperty("senderUserId").GetGuid()));
            var row = Assert.Single(await QueryAsync(d.TenantId, "SELECT SenderKind, SenderUserId, StaffSubject FROM chat.Message WHERE TenantId = @t AND ThreadId = @th",
                ("@t", d.TenantId), ("@th", thread)));
            Assert.Equal(("User", (object?)d[0].UserId, (object?)DBNull.Value), ((string)row[0]!, row[1], row[2] ?? DBNull.Value));
        }
        Assert.Equal(0, await ScalarAsync(d.TenantId, "SELECT LastStaffSeq FROM chat.Thread WHERE TenantId = @t AND Id = @th", ("@t", d.TenantId), ("@th", support)));
        Assert.All(_nudges.Entries, n => Assert.False(n.FromStaff));

        // The dealership endpoints never build a staff sender: only the /ops side may.
        var source = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src", "DealerPlatform.Api", "Endpoints", "Chat", "ChatEndpoints.cs"));
        Assert.DoesNotContain("ChatSender.Staff", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ChatSenderKind.Staff", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_nudge_does_not_fail_the_send()
    {
        var d = await DealershipAsync(2);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);
        _nudges.Throw = new InvalidOperationException("The backplane is down");

        Assert.Equal(1, (await SentAsync(d[0], thread, "Sent anyway")).GetProperty("seq").GetInt64());
        Assert.Equal(1, await MessageCountAsync(d.TenantId, thread));
        Assert.Contains(_api.Logs.Entries, e => e.Category == typeof(ChatService).FullName && e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- rules that stay true

    public static TheoryData<string, string> Routes => new()
    {
        { "PUT", "/api/chat/direct/{user}" },
        { "GET", "/api/chat/support" },
        { "GET", "/api/chat/threads/{thread}/messages" },
        { "POST", "/api/chat/threads/{thread}/messages" },
        { "PUT", "/api/chat/threads/{thread}/read" },
        { "GET", "/api/chat/colleagues" },
        { "GET", "/api/chat/summary" },
        { "PUT", "/api/chat/presence" },
        { "DELETE", "/api/chat/presence" },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Every_chat_endpoint_refuses_view_as(string method, string route)
    {
        var d = await DealershipAsync(2, 0);
        var thread = await OpenDirectAsync(d[0], d[1].UserId);
        await SentAsync(d[0], thread, "Before the visit");
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var (sessionId, _) = await ImpersonationTestSessions.StartSessionAsync(op, d.TenantId);
        var path = route.Replace("{user}", d[1].UserId.ToString(), StringComparison.Ordinal).Replace("{thread}", thread.ToString(), StringComparison.Ordinal);
        var expected = method == "GET" ? TenantAccessDeniedType : ForbiddenType;

        foreach (var session in new[] { sessionId.ToString("D"), null })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Add("X-Impersonate-Tenant", d.TenantId.ToString());
            if (session is not null)
                request.Headers.Add("X-Impersonation-Session", session);
            if (method != "GET")
                request.Content = JsonContent.Create(new { clientMessageId = Guid.NewGuid(), body = "From the operator", seq = 1, state = "active" });
            await ProblemAsync(await op.Client.SendAsync(request), HttpStatusCode.Forbidden, expected);
        }
        // Without the header an operator has no dealership at all.
        await ProblemAsync(await op.Client.GetAsync("/api/chat/support"), HttpStatusCode.Forbidden, TenantAccessDeniedType);

        Assert.Equal(1, await ScalarAsync(d.TenantId, "SELECT COUNT(*) FROM chat.Thread WHERE TenantId = @t", ("@t", d.TenantId)));
        Assert.Equal(1, await MessageCountAsync(d.TenantId, thread));
        Assert.Equal(1, await ScalarAsync(d.TenantId, "SELECT SUM(LastReadSeq) FROM chat.ThreadMember WHERE TenantId = @t", ("@t", d.TenantId)));
        Assert.Single(_nudges.Entries);
    }

    [Fact]
    public async Task Chat_endpoints_are_documented_without_impersonation_headers()
    {
        using var client = _api.NewClient();
        var root = await JsonAsync(await client.GetAsync("/openapi/v1.json"));
        var operations = root.GetProperty("paths").EnumerateObject()
            .Where(p => p.Name.StartsWith("/api/chat", StringComparison.Ordinal))
            .SelectMany(p => p.Value.EnumerateObject().Select(o => (Path: p.Name, Method: o.Name, Op: o.Value)))
            .ToList();

        Assert.Equal(
            new[]
            {
                "delete /api/chat/presence clearChatPresence", "get /api/chat/colleagues listChatColleagues",
                "get /api/chat/summary getChatSummary",
                "get /api/chat/support openSupportThread", "get /api/chat/threads/{threadId}/messages listChatMessages",
                "post /api/chat/threads/{threadId}/messages sendChatMessage", "put /api/chat/direct/{userId} openDirectThread",
                "put /api/chat/presence setChatPresence", "put /api/chat/threads/{threadId}/read markChatRead",
            },
            operations.Select(o => $"{o.Method} {o.Path} {o.Op.GetProperty("operationId").GetString()}").Order(StringComparer.Ordinal));
        foreach (var (_, _, op) in operations)
        {
            var headers = op.TryGetProperty("parameters", out var parameters)
                ? parameters.EnumerateArray().Where(p => p.GetProperty("in").GetString() == "header").Select(p => p.GetProperty("name").GetString()).ToList()
                : [];
            Assert.DoesNotContain("X-Impersonate-Tenant", headers);
            Assert.DoesNotContain("X-Impersonation-Session", headers);
        }

        var kind = root.GetProperty("components").GetProperty("schemas").GetProperty("ChatThreadView").GetProperty("properties").GetProperty("kind");
        Assert.Equal(["Support", "Direct"], kind.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));

        // Task 3: what colleagues see, and what a heartbeat may say.
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var status = schemas.GetProperty("ChatColleagueView").GetProperty("properties").GetProperty("status");
        Assert.Equal(["Online", "Away", "Offline"], status.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        var state = schemas.GetProperty("SetChatPresence").GetProperty("properties").GetProperty("state");
        Assert.Equal(["active", "away", null], state.GetProperty("enum").EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Null ? null : e.GetString()));
    }

    [Fact]
    public async Task No_message_text_reaches_the_logs()
    {
        var d = await DealershipAsync(3, 0);
        var marker = "chat-marker-" + Guid.NewGuid().ToString("N");
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        var support = await OpenSupportAsync(d[0]);
        var id = Guid.NewGuid();
        var texts = new List<string>();
        async Task Keep(HttpResponseMessage r) => texts.Add(await r.Content.ReadAsStringAsync());

        await Keep(await SendAsync(d[0], direct, id, marker + " direct"));
        await Keep(await SendAsync(d[0], direct, id, marker + " replay"));
        await Keep(await SendAsync(d[0], support, Guid.NewGuid(), marker + " support"));
        await Keep(await SendAsync(d[0], direct, Guid.NewGuid(), marker + new string('z', 4000)));
        await Keep(await SendAsync(d[0], direct, null, marker + " no id"));
        await Keep(await SendAsync(d[2], direct, Guid.NewGuid(), marker + " not a member"));
        await Keep(await ListAsync(d[0], direct));
        await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, d[1].UserId, UserStatus.Disabled);
        await Keep(await SendAsync(d[0], direct, Guid.NewGuid(), marker + " to a disabled colleague"));

        // The responses that are not the message itself carry no text; the log carries none at all (EF command logging included).
        Assert.Equal(4, texts.Count(t => t.Contains(marker, StringComparison.Ordinal))); // the two sends, the replay and the list
        Assert.All(texts.Where(t => t.Contains("\"type\"", StringComparison.Ordinal)), t => Assert.DoesNotContain(marker, t, StringComparison.Ordinal));
        Assert.NotEmpty(_api.Logs.Entries);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(marker, StringComparison.Ordinal));
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "DealerPlatform.sln")))
                return dir.FullName;
        throw new InvalidOperationException($"No DealerPlatform.sln above {AppContext.BaseDirectory}.");
    }

    // ---------------------------------------------------------------- people data encryption, Task 5

    /// <summary>
    /// A page reads its senders' names in one statement for the distinct senders (never one per message), through the people directory: the
    /// encrypted name of a converted sender, even when the plain column says otherwise.
    /// </summary>
    [Fact]
    public async Task A_page_of_fifty_messages_from_three_senders_reads_names_once()
    {
        var d = await DealershipAsync(3, 0, 1, 2);
        var support = await OpenSupportAsync(d[0]);
        var chat = _api.Services.GetRequiredService<ChatService>();
        for (var i = 0; i < 50; i++)
        {
            var sender = d[i % 3].UserId;
            await using var db = TenantScope.Create(Sql, d.TenantId, sender);
            await chat.PostAsync(db, support, ChatSender.User(sender), Guid.NewGuid(), $"Message {i + 1}", default);
        }
        await TestPeople.DriftPlainNameAsync(Sql, d.TenantId, d[1].UserId, "Drifted Plain");

        var recorder = new CommandRecorder();
        await using (var db = recorder.Context(Sql, d.TenantId))
        {
            recorder.Start();
            var page = await chat.ListAsync(db, support, d[0].UserId, null, null, 50, default);
            var statements = recorder.Stop();
            Assert.Equal(50, page.Items.Count);
            Assert.All(page.Items, m => Assert.Equal(ChatTestUsers.DisplayName((int)((m.Seq - 1) % 3)), m.SenderName));
            Assert.Single(statements, c => c.Contains("[platform].[User]", StringComparison.Ordinal));
            Assert.Equal(4, statements.Count); // last sequence, read marker, the page, the names
        }

        var items = (await PageAsync(d[0], support, "?take=50")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(50, items.Count);
        Assert.All(items, i => Assert.Equal(ChatTestUsers.DisplayName((int)((i.GetProperty("seq").GetInt64() - 1) % 3)), i.GetProperty("sender").GetString()));
    }

    [Fact]
    public async Task A_sender_whose_name_does_not_decrypt_is_shown_as_Name_unavailable_and_the_message_is_intact()
    {
        var d = await DealershipAsync(2);
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        await SentAsync(d[1], direct, "Still here");
        await SentAsync(d[0], direct, "Good to hear");
        await TestPeople.BreakAsync(Sql, d.TenantId, d[1].UserId);

        var items = (await PageAsync(d[0], direct)).GetProperty("items");
        Assert.Equal(("Name unavailable", d[1].UserId, false, "Still here"),
            (items[0].GetProperty("sender").GetString(), items[0].GetProperty("senderUserId").GetGuid(), items[0].GetProperty("mine").GetBoolean(),
                items[0].GetProperty("body").GetString()));
        Assert.Equal((ChatTestUsers.DisplayName(0), true, "Good to hear"),
            (items[1].GetProperty("sender").GetString(), items[1].GetProperty("mine").GetBoolean(), items[1].GetProperty("body").GetString()));

        // The unreadable sender's own send still works and names them as the directory does.
        var mine = await SentAsync(d[1], direct, "Can you read me?");
        Assert.Equal(("Name unavailable", true), (mine.GetProperty("sender").GetString(), mine.GetProperty("mine").GetBoolean()));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("Still here", StringComparison.Ordinal));
    }

    /// <summary>
    /// Ruling on Phase 1, item 3: the sender's name is read before the replay lookup, the rate limit and the post, so an unreachable
    /// key-encryption key answers 503 with nothing stored, nudged or counted: thirty refused sends leave the whole minute's allowance.
    /// </summary>
    [Fact]
    public async Task A_send_while_the_key_encryption_key_is_unreachable_stores_nothing_nudges_nothing_and_counts_nothing()
    {
        var d = await DealershipAsync(2);
        var direct = await OpenDirectAsync(d[0], d[1].UserId);
        // Under a data key this host has never unwrapped, so reading the sender's name needs the key-encryption key.
        await TestPeople.ReencryptUnderAFreshKeyAsync(Sql, d.TenantId, d[0].UserId, d[0].Email, ChatTestUsers.DisplayName(0));
        var nudges = _nudges.Entries.Count;
        _kek.Unavailable = true;

        for (var i = 0; i < 30; i++)
            await ProblemAsync(await SendAsync(d[0], direct, Guid.NewGuid(), $"Attempt {i}"), HttpStatusCode.ServiceUnavailable,
                "https://dealer-platform/errors/service-unavailable");
        Assert.Equal(0, await MessageCountAsync(d.TenantId, direct));
        Assert.Equal(nudges, _nudges.Entries.Count);

        _kek.Unavailable = false;
        _api.Time.Advance(DataKeyStore.UnavailableWindow);
        var sent = await SentAsync(d[0], direct, "Back again");
        Assert.Equal((1L, ChatTestUsers.DisplayName(0)), (sent.GetProperty("seq").GetInt64(), sent.GetProperty("sender").GetString()));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Chat;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Chat;

/// <summary>
/// Chat plan Task 3: the colleague list and the unread summary (<c>/api/chat/colleagues</c>, <c>/api/chat/summary</c>). Colleagues are the
/// other Active users of the caller's dealership, plus anyone who is not Active but already shares a conversation with the caller (listed as
/// inactive, always Offline); never a user of another dealership. Unread counts follow the read markers, and the summary's colleague total is
/// the sum of the list's counts; support unread shows only with <c>chat.support</c>.
/// </summary>
[Collection("platform")]
public sealed class ChatColleagueTests : IAsyncLifetime
{
    private readonly PlatformFixture _platform;
    private readonly RecordingChatNudges _nudges = new();
    private readonly ApiFactory _api;

    public ChatColleagueTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform) { ConfigureServices = services => services.AddSingleton<IChatNudges>(_nudges) };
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

    private static async Task<List<JsonElement>> ColleaguesAsync(SignedInUser user) =>
        [.. (await JsonAsync(await user.Client.GetAsync("/api/chat/colleagues"))).EnumerateArray()];

    private static async Task<JsonElement> ColleagueAsync(SignedInUser user, Guid colleague) =>
        (await ColleaguesAsync(user)).Single(c => c.GetProperty("userId").GetGuid() == colleague);

    private static async Task<(long Colleagues, long? Support)> SummaryAsync(SignedInUser user)
    {
        var summary = await JsonAsync(await user.Client.GetAsync("/api/chat/summary"));
        var support = summary.GetProperty("supportUnread");
        return (summary.GetProperty("colleaguesUnread").GetInt64(), support.ValueKind == JsonValueKind.Null ? null : support.GetInt64());
    }

    private static async Task<Guid> OpenDirectAsync(SignedInUser user, Guid other) =>
        (await JsonAsync(await user.Client.PutAsync($"/api/chat/direct/{other}", null))).GetProperty("id").GetGuid();

    private static async Task<Guid> OpenSupportAsync(SignedInUser user) =>
        (await JsonAsync(await user.Client.GetAsync("/api/chat/support"))).GetProperty("id").GetGuid();

    private static async Task SendAsync(SignedInUser user, Guid threadId, int count)
    {
        for (var i = 0; i < count; i++)
            await JsonAsync(await user.Client.PostAsJsonAsync($"/api/chat/threads/{threadId}/messages",
                new { clientMessageId = Guid.NewGuid(), body = $"Message {i + 1}" }), HttpStatusCode.Created);
    }

    private static async Task MarkReadAsync(SignedInUser user, Guid threadId, long? seq) =>
        await JsonAsync(await user.Client.PutAsJsonAsync($"/api/chat/threads/{threadId}/read", new { seq }), HttpStatusCode.NoContent);

    private static async Task HeartbeatAsync(SignedInUser user, string state) =>
        await JsonAsync(await user.Client.PutAsJsonAsync("/api/chat/presence", new { state }), HttpStatusCode.NoContent);

    private static Guid Id(JsonElement colleague) => colleague.GetProperty("userId").GetGuid();

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Colleagues_never_include_another_dealership()
    {
        var a = await DealershipAsync(2);
        var b = await DealershipAsync(2);
        foreach (var user in (SignedInUser[])[a[0], a[1], b[0], b[1]])
            await HeartbeatAsync(user, "active");
        var bThread = await OpenDirectAsync(b[0], b[1].UserId);
        await SendAsync(b[1], bThread, 2);

        var list = await ColleaguesAsync(a[0]);
        Assert.Equal([a[1].UserId], list.Select(Id));
        Assert.Equal("Online", list[0].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, list[0].GetProperty("threadId").ValueKind);
        Assert.Equal((0L, (long?)null), await SummaryAsync(a[0]));

        // B's own view is B's, and A's status nudges went to A only.
        Assert.Equal([b[0].UserId], (await ColleaguesAsync(b[1])).Select(Id));
        Assert.Equal((2L, (long?)null), await SummaryAsync(b[0]));
        var presence = _nudges.Entries.Where(n => n.Kind == "presence").ToList();
        Assert.All(presence.Where(n => n.TenantId == a.TenantId), n => Assert.Contains(n.UserId!.Value, new[] { a[0].UserId, a[1].UserId }));
        Assert.All(presence.Where(n => n.TenantId == b.TenantId), n => Assert.Contains(n.UserId!.Value, new[] { b[0].UserId, b[1].UserId }));
        Assert.Equal(4, presence.Count);
    }

    [Fact]
    public async Task Colleagues_exclude_oneself_and_inactive_users_without_a_conversation()
    {
        var d = await DealershipAsync(3);
        await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, d[2].UserId, UserStatus.Disabled);
        await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Invited Example");

        var list = await ColleaguesAsync(d[0]);
        var only = Assert.Single(list);
        Assert.Equal(d[1].UserId, Id(only));
        Assert.Equal(ChatTestUsers.DisplayName(1), only.GetProperty("displayName").GetString());
        Assert.True(only.GetProperty("active").GetBoolean());
        Assert.Equal("Offline", only.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, only.GetProperty("threadId").ValueKind);
        Assert.Equal(0, only.GetProperty("unread").GetInt64());
        Assert.Equal(JsonValueKind.Null, only.GetProperty("lastMessageAt").ValueKind);
        Assert.Equal([d[0].UserId], (await ColleaguesAsync(d[1])).Select(Id));
    }

    [Fact]
    public async Task An_inactive_colleague_with_a_conversation_stays_listed_as_inactive()
    {
        var d = await DealershipAsync(3);
        var thread = await OpenDirectAsync(d[1], d[0].UserId);
        await SendAsync(d[1], thread, 2);
        await HeartbeatAsync(d[1], "active");
        Assert.Equal("Online", (await ColleagueAsync(d[0], d[1].UserId)).GetProperty("status").GetString());

        await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, d[1].UserId, UserStatus.Disabled);
        await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, d[2].UserId, UserStatus.Disabled);

        var list = await ColleaguesAsync(d[0]);
        var disabled = Assert.Single(list);
        Assert.Equal(d[1].UserId, Id(disabled));
        Assert.False(disabled.GetProperty("active").GetBoolean());
        Assert.Equal("Offline", disabled.GetProperty("status").GetString()); // whatever Redis still holds
        Assert.Equal(thread, disabled.GetProperty("threadId").GetGuid());
        Assert.Equal(2, disabled.GetProperty("unread").GetInt64());
        Assert.NotEqual(JsonValueKind.Null, disabled.GetProperty("lastMessageAt").ValueKind);
        Assert.Equal((2L, (long?)null), await SummaryAsync(d[0]));
    }

    [Fact]
    public async Task Unread_counts_follow_read_markers()
    {
        var d = await DealershipAsync(3);
        var withBlake = await OpenDirectAsync(d[1], d[0].UserId);
        var withCasey = await OpenDirectAsync(d[2], d[0].UserId);
        await SendAsync(d[1], withBlake, 3);
        await SendAsync(d[2], withCasey, 2);
        Assert.Equal([d[1].UserId, d[2].UserId], (await ColleaguesAsync(d[0])).Select(Id)); // by display name

        Assert.Equal(3, (await ColleagueAsync(d[0], d[1].UserId)).GetProperty("unread").GetInt64());
        Assert.Equal(2, (await ColleagueAsync(d[0], d[2].UserId)).GetProperty("unread").GetInt64());
        Assert.Equal(0, (await ColleagueAsync(d[1], d[0].UserId)).GetProperty("unread").GetInt64()); // one's own messages never count
        Assert.Equal((5L, (long?)null), await SummaryAsync(d[0]));

        await MarkReadAsync(d[0], withBlake, 2);
        Assert.Equal(1, (await ColleagueAsync(d[0], d[1].UserId)).GetProperty("unread").GetInt64());
        Assert.Equal((3L, (long?)null), await SummaryAsync(d[0]));

        // Replying moves one's own marker to the newest message.
        await SendAsync(d[0], withCasey, 1);
        Assert.Equal(0, (await ColleagueAsync(d[0], d[2].UserId)).GetProperty("unread").GetInt64());
        Assert.Equal(1, (await ColleagueAsync(d[2], d[0].UserId)).GetProperty("unread").GetInt64());
        Assert.Equal((1L, (long?)null), await SummaryAsync(d[0]));
        Assert.Equal((1L, (long?)null), await SummaryAsync(d[2]));

        await MarkReadAsync(d[0], withBlake, null);
        Assert.Equal((0L, (long?)null), await SummaryAsync(d[0]));
        var list = await ColleaguesAsync(d[0]);
        Assert.Equal((await SummaryAsync(d[0])).Colleagues, list.Sum(c => c.GetProperty("unread").GetInt64()));
    }

    [Fact]
    public async Task Summary_hides_support_without_the_permission()
    {
        var d = await DealershipAsync(3, 0, 2);
        Assert.Equal((0L, (long?)null), await SummaryAsync(d[1]));
        Assert.Equal((0L, (long?)0), await SummaryAsync(d[0])); // permitted, no support conversation yet

        var support = await OpenSupportAsync(d[2]);
        await SendAsync(d[2], support, 2);
        Assert.Equal((0L, (long?)0), await SummaryAsync(d[2]));  // their own messages
        Assert.Equal((0L, (long?)2), await SummaryAsync(d[0]));  // never opened: all of it is unread
        Assert.Equal((0L, (long?)null), await SummaryAsync(d[1]));

        await MarkReadAsync(d[0], support, null);
        Assert.Equal((0L, (long?)0), await SummaryAsync(d[0]));
    }

    [Fact]
    public async Task The_support_thread_never_counts_as_a_colleague_conversation()
    {
        // Avery and Blake hold chat.support, Casey does not. Avery has a member row on the support thread (opened and read), so a support
        // thread taken for a direct one would pair Avery with Blake (who writes there) and count Blake's messages as a colleague's.
        var d = await DealershipAsync(3, 0, 1);
        var support = await OpenSupportAsync(d[0]);
        await MarkReadAsync(d[0], support, null);
        await SendAsync(d[1], support, 2);

        Assert.Equal((0L, (long?)2), await SummaryAsync(d[0]));
        var list = await ColleaguesAsync(d[0]);
        Assert.Equal([d[1].UserId, d[2].UserId], list.Select(Id));
        Assert.All(list, c =>
        {
            Assert.Equal(JsonValueKind.Null, c.GetProperty("threadId").ValueKind);
            Assert.Equal(0, c.GetProperty("unread").GetInt64());
            Assert.Equal(JsonValueKind.Null, c.GetProperty("lastMessageAt").ValueKind);
        });
        Assert.Equal((0L, (long?)0), await SummaryAsync(d[1]));
        Assert.All(await ColleaguesAsync(d[1]), c => Assert.Equal(JsonValueKind.Null, c.GetProperty("threadId").ValueKind));
    }
}

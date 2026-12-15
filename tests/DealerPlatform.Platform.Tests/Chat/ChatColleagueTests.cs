using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Chat;
using System.Data.SqlTypes;
using DealerPlatform.Data.Platform;
using DealerPlatform.Platform.Tests.Infrastructure;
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

    // ---------------------------------------------------------------- people data encryption, Task 5

    private static string NewAddress(string who) => $"{who}.{Guid.NewGuid():N}@example.com";

    /// <summary>
    /// Active people of the dealership whose names sort differently under different comparers (hyphen, apostrophe, case, accents); every other
    /// one converted with its plain name drifted to a value that sorts elsewhere, the rest plain only (not converted yet).
    /// </summary>
    private async Task<Dictionary<Guid, string>> ColleagueNamesAsync(Guid tenantId, int count)
    {
        string[] stems = ["Anna Lind", "Ann-Marie Holt", "Oakley Reed", "O'Brien Kate", "de Vries", "De Vries", "\u00C9mile Roux", "Zoe Park", "Smithers", "Smith-Jones"];
        var names = new Dictionary<Guid, string>();
        for (var i = 0; i < count; i++)
        {
            var name = $"{stems[i % stems.Length]} {i / stems.Length}";
            if (i % 2 == 0)
            {
                var id = await TestPeople.AddAsync(Sql, tenantId, NewAddress("conv"), name, UserStatus.Active);
                await TestPeople.DriftPlainNameAsync(Sql, tenantId, id, $"Drifted {count - i:D4}");
                names[id] = name;
            }
            else
            {
                names[await TestPeople.AddPlainAsync(Sql, tenantId, NewAddress("plain"), name, UserStatus.Active)] = name;
            }
        }
        return names;
    }

    /// <summary>The expected order, written out independently of <c>PeopleDirectory.NameOrder</c>.</summary>
    private static List<(Guid, string)> Expected(IEnumerable<KeyValuePair<Guid, string>> people) =>
        [.. people.Order(Comparer<KeyValuePair<Guid, string>>.Create((a, b) =>
        {
            var c = StringComparer.InvariantCultureIgnoreCase.Compare(a.Value, b.Value);
            if (c == 0) c = string.CompareOrdinal(a.Value, b.Value);
            return c != 0 ? c : new SqlGuid(a.Key).CompareTo(new SqlGuid(b.Key));
        })).Select(p => (p.Key, p.Value))];

    [Fact]
    public async Task Colleagues_are_in_name_order_for_converted_and_plain_people_alike()
    {
        var d = await DealershipAsync(1);
        var names = await ColleagueNamesAsync(d.TenantId, 12);

        var list = await ColleaguesAsync(d[0]);
        Assert.Equal(Expected(names), list.Select(c => (Id(c), c.GetProperty("displayName").GetString()!)).ToList());
    }

    [Fact]
    public async Task A_colleague_whose_name_does_not_decrypt_is_listed_as_Name_unavailable_and_the_rest_are_intact()
    {
        var d = await DealershipAsync(3);
        await TestPeople.BreakAsync(Sql, d.TenantId, d[1].UserId);

        var list = (await ColleaguesAsync(d[0])).ToDictionary(Id, c => c.GetProperty("displayName").GetString());
        Assert.Equal(2, list.Count);
        Assert.Equal(("Name unavailable", ChatTestUsers.DisplayName(2)), (list[d[1].UserId], list[d[2].UserId]));
        Assert.True((await ColleagueAsync(d[0], d[1].UserId)).GetProperty("active").GetBoolean());
        // Logged once per read with ids only: never a name or an address.
        Assert.Contains(_api.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains(d[1].UserId.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("@example", StringComparison.OrdinalIgnoreCase)
            || e.AllText.Contains(" Example", StringComparison.Ordinal));
    }

    /// <summary>The colleague list reads every person once and the colleagues once: two statements, whatever the size of the dealership.</summary>
    [Fact]
    public async Task The_colleague_list_issues_two_statements_whatever_the_number_of_people()
    {
        var chat = _api.Services.GetRequiredService<ChatService>();
        async Task<List<string>> StatementsAsync(int people)
        {
            var d = await DealershipAsync(1);
            await ColleagueNamesAsync(d.TenantId, people);
            var recorder = new CommandRecorder();
            await using var db = recorder.Context(Sql, d.TenantId);
            recorder.Start();
            var rows = await chat.ColleaguesAsync(db, d[0].UserId, default);
            Assert.Equal(people, rows.Count);
            return recorder.Stop();
        }

        Assert.Equal(2, (await StatementsAsync(2)).Count);
        Assert.Equal(2, (await StatementsAsync(14)).Count);
    }
}

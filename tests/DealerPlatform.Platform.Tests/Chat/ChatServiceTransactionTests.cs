using DealerPlatform.Api.Chat;
using DealerPlatform.Data;
using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Platform.Tests.Chat;

/// <summary>
/// Final fix wave: <see cref="ChatService.PostAsync(PlatformDbContext, Guid, ChatSender, Guid, string, Func{PlatformDbContext, ChatMessage, CancellationToken, Task}?, CancellationToken)"/>
/// on its own, through its <c>beforeCommit</c> seam: a failure inside the send's transaction leaves nothing behind (A2), a deadlock
/// victim is run again whole (A1), and the member rows it writes are stamped with the injected clock (A3).
/// </summary>
[Collection("platform")]
public sealed class ChatServiceTransactionTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);
    private readonly RecordingChatNudges _nudges = new();

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private ChatService Service(TimeProvider? time = null) => new(time ?? TimeProvider.System, _nudges, NullLogger<ChatService>.Instance);

    private async Task<object?[]> RowAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return Assert.Single(await Db.QueryAsync(admin, sql, args));
    }

    /// <summary>What a send changes: messages, the thread's counters, the sender's read marker, the staff inbox, chat audit rows.</summary>
    private async Task<string> StateAsync(Guid tenantId, Guid threadId, Guid userId)
    {
        var messages = await RowAsync(tenantId, "SELECT COUNT(*), ISNULL(MAX(Seq), 0) FROM chat.Message WHERE TenantId = @t AND ThreadId = @th", ("@t", tenantId), ("@th", threadId));
        var thread = await RowAsync(tenantId, "SELECT LastSeq, LastMessageAt, LastDealerSeq, LastStaffSeq FROM chat.Thread WHERE TenantId = @t AND Id = @th", ("@t", tenantId), ("@th", threadId));
        var member = await RowAsync(tenantId, "SELECT COUNT(*), ISNULL(MAX(LastReadSeq), -1) FROM chat.ThreadMember WHERE TenantId = @t AND ThreadId = @th AND UserId = @u", ("@t", tenantId), ("@th", threadId), ("@u", userId));
        var inbox = await RowAsync(tenantId, "SELECT COUNT(*), MAX(LastMessageAt), MAX(CAST(WaitingSince AS nvarchar(40))) FROM chat.SupportInbox WHERE TenantId = @t", ("@t", tenantId));
        var audit = await RowAsync(tenantId, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t AND EntityType = N'ChatMessage'", ("@t", tenantId));
        return string.Join(" | ", new[] { messages, thread, member, inbox, audit }.Select(r => string.Join(",", r.Select(v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)))));
    }

    [Fact]
    public async Task A_failure_before_commit_leaves_nothing_behind()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 1, 0);
        var me = d[0].UserId;
        var chat = Service();
        await using var db = TenantScope.Create(Sql, d.TenantId, me);
        var thread = await chat.OpenSupportAsync(db, me, default);
        Assert.Equal(1, (await chat.PostAsync(db, thread.Id, ChatSender.User(me), Guid.NewGuid(), "First", default)).Message.Seq);
        var before = await StateAsync(d.TenantId, thread.Id, me);
        var nudgesBefore = _nudges.Entries.Count;

        // The hook writes its audit row inside the send's transaction, then fails: the send fails and nothing of it stays.
        var failingId = Guid.NewGuid();
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => chat.PostAsync(db, thread.Id, ChatSender.User(me), failingId, "Second",
            async (tx, message, ct) =>
            {
                await tx.AuditActionAsync(nameof(ChatMessage), message.Id, "Ops:ChatMessage", "{}", ct);
                throw new InvalidOperationException("The audit write failed");
            }, default));
        Assert.Equal("The audit write failed", thrown.Message);
        Assert.Equal(before, await StateAsync(d.TenantId, thread.Id, me));
        Assert.Equal(nudgesBefore, _nudges.Entries.Count);
        Assert.Null(await chat.FindStoredAsync(db, thread.Id, ChatSender.User(me), failingId, default));

        // The next send takes the next sequence: none was skipped.
        var next = await chat.PostAsync(db, thread.Id, ChatSender.User(me), Guid.NewGuid(), "Third", default);
        Assert.True(next.Created);
        Assert.Equal(2, next.Message.Seq);
        Assert.Single(_nudges.Messages(thread.Id), n => n.Seq == 2);
    }

    [Fact]
    public async Task A_send_chosen_as_deadlock_victim_is_run_again_once_whole()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 2, 0);
        var me = d[0].UserId;
        var chat = Service();
        await using var db = TenantScope.Create(Sql, d.TenantId, me);
        var support = await chat.OpenSupportAsync(db, me, default);
        var other = await chat.OpenDirectAsync(db, me, d[1].UserId, default);

        var hookRuns = 0;
        var id = Guid.NewGuid();
        var (message, created) = await chat.PostAsync(db, support.Id, ChatSender.User(me), id, "Deadlocked once", async (tx, _, ct) =>
        {
            if (Interlocked.Increment(ref hookRuns) > 1)
                return;
            // A real deadlock: this transaction holds the support thread row and wants the other thread's; a second connection holds the
            // other thread's and wants the support thread's. This side gives way (low priority), so SQL Server makes it the victim (1205).
            await using var rival = await Db.OpenAsync(Sql.AdminConnectionString, d.TenantId);
            await using var rivalTx = (SqlTransaction)await rival.BeginTransactionAsync(ct);
            await using (var hold = new SqlCommand("UPDATE chat.Thread SET LastSeq = LastSeq WHERE Id = @id", rival, rivalTx))
            {
                hold.Parameters.AddWithValue("@id", other.Id);
                await hold.ExecuteNonQueryAsync(ct);
            }
            await using var want = new SqlCommand("SELECT LastSeq FROM chat.Thread WHERE Id = @id", rival, rivalTx);
            want.Parameters.AddWithValue("@id", support.Id);
            var blocked = want.ExecuteScalarAsync(ct);
            try
            {
                // The session keeps the low priority for the run again, which then meets no rival.
                await tx.Database.ExecuteSqlAsync($"SET DEADLOCK_PRIORITY LOW; UPDATE chat.Thread SET LastSeq = LastSeq WHERE Id = {other.Id}", ct);
            }
            finally
            {
                await blocked;
                await rivalTx.RollbackAsync(CancellationToken.None);
            }
        }, default);

        Assert.Equal(2, hookRuns);
        Assert.True(created);
        Assert.Equal(1, message.Seq);
        var row = await RowAsync(d.TenantId, "SELECT COUNT(*), MAX(Seq) FROM chat.Message WHERE TenantId = @t AND ThreadId = @th", ("@t", d.TenantId), ("@th", support.Id));
        Assert.Equal(1, row[0]);
        Assert.Equal(1L, row[1]);
        Assert.Equal(1L, (await RowAsync(d.TenantId, "SELECT LastSeq FROM chat.Thread WHERE Id = @th", ("@th", support.Id)))[0]);
        Assert.Single(_nudges.Messages(support.Id));
    }

    [Fact]
    public async Task Member_rows_are_stamped_with_the_injected_clock()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 2, 0);
        var me = d[0].UserId;
        var clock = new ShiftableTimeProvider();
        clock.Advance(TimeSpan.FromDays(400));
        var chat = Service(clock);
        await using var db = TenantScope.Create(Sql, d.TenantId, me);
        var support = await chat.OpenSupportAsync(db, me, default);
        var direct = await chat.OpenDirectAsync(db, me, d[1].UserId, default);
        await chat.PostAsync(db, direct.Id, ChatSender.User(me), Guid.NewGuid(), "Stamped", default);

        // The support member row is created by EnsureMember; the direct one is advanced by the send.
        foreach (var threadId in new[] { support.Id, direct.Id })
        {
            var stamps = await RowAsync(d.TenantId, "SELECT CreatedAt, UpdatedAt FROM chat.ThreadMember WHERE TenantId = @t AND ThreadId = @th AND UserId = @u",
                ("@t", d.TenantId), ("@th", threadId), ("@u", me));
            var expected = clock.GetUtcNow().UtcDateTime;
            Assert.InRange((DateTime)stamps[1]!, expected.AddMinutes(-5), expected.AddMinutes(1));
            if (threadId == support.Id)
                Assert.InRange((DateTime)stamps[0]!, expected.AddMinutes(-5), expected.AddMinutes(1));
        }
    }
}

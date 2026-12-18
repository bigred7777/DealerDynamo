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

    private ChatService Service(TimeProvider? time = null) => new(time ?? TimeProvider.System, _nudges, TestPeople.Directory(platform.Sql), NullLogger<ChatService>.Instance);

    private async Task<List<object?[]>> RowsAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        return await Db.QueryAsync(admin, sql, args);
    }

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
            await DeadlockAsync(tx, d.TenantId, support.Id, other.Id, ct);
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

    /**
     * A real deadlock inside the send's transaction (<paramref name="tx"/>, which holds <paramref name="locked"/>'s thread row): a second
     * connection takes <paramref name="other"/>'s row and asks for the locked one, and this transaction asks for the other's. This side
     * gives way (low priority, kept by the session for the run again, which then meets no rival), so SQL Server makes it the victim (1205).
     */
    private async Task DeadlockAsync(PlatformDbContext tx, Guid tenantId, Guid locked, Guid other, CancellationToken ct)
    {
        await using var rival = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        await using var rivalTx = (SqlTransaction)await rival.BeginTransactionAsync(ct);
        await using (var hold = new SqlCommand("UPDATE chat.Thread SET LastSeq = LastSeq WHERE Id = @id", rival, rivalTx))
        {
            hold.Parameters.AddWithValue("@id", other);
            await hold.ExecuteNonQueryAsync(ct);
        }
        await using var want = new SqlCommand("SELECT LastSeq FROM chat.Thread WHERE Id = @id", rival, rivalTx);
        want.Parameters.AddWithValue("@id", locked);
        var blocked = want.ExecuteScalarAsync(ct);
        try
        {
            await tx.Database.ExecuteSqlAsync($"SET DEADLOCK_PRIORITY LOW; UPDATE chat.Thread SET LastSeq = LastSeq WHERE Id = {other}", ct);
        }
        finally
        {
            await blocked;
            await rivalTx.RollbackAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_staff_send_chosen_as_deadlock_victim_after_its_audit_row_is_run_again_whole()
    {
        var d = await ChatTestUsers.CreateDealershipAsync(_api, Sql, 2, 0);
        var me = d[0].UserId;
        var chat = Service();
        await using var db = TenantScope.Create(Sql, d.TenantId, me);
        var support = await chat.OpenSupportAsync(db, me, default);
        var other = await chat.OpenDirectAsync(db, me, d[1].UserId, default);
        Assert.Equal(1, (await chat.PostAsync(db, support.Id, ChatSender.User(me), Guid.NewGuid(), "From the dealer", default)).Message.Seq);
        var staff = ChatSender.Staff(Guid.NewGuid().ToString("D"));

        // As the staff console's send: the Ops:ChatMessage row is written in the send's transaction, then (first attempt only) the deadlock.
        var hookRuns = 0;
        var audited = new List<Guid>();
        var (message, created) = await chat.PostAsync(db, support.Id, staff, Guid.NewGuid(), "From DealerDynamo", async (tx, stored, ct) =>
        {
            await tx.AuditActionAsync(nameof(ChatMessage), stored.Id, "Ops:ChatMessage", "{}", ct);
            audited.Add(stored.Id);
            if (Interlocked.Increment(ref hookRuns) == 1)
                await DeadlockAsync(tx, d.TenantId, support.Id, other.Id, ct);
        }, default);

        Assert.Equal(2, hookRuns);
        Assert.True(created);
        Assert.Equal(2, message.Seq);
        Assert.Equal(2, audited.Distinct().Count());
        var seqs = await RowsAsync(d.TenantId,
            "SELECT Seq FROM chat.Message WHERE TenantId = @t AND ThreadId = @th ORDER BY Seq", ("@t", d.TenantId), ("@th", support.Id));
        Assert.Equal([1L, 2L], seqs.Select(r => (long)r[0]!));
        var thread = await RowAsync(d.TenantId, "SELECT LastSeq, LastStaffSeq FROM chat.Thread WHERE Id = @th", ("@th", support.Id));
        Assert.Equal((2L, 2L), ((long)thread[0]!, (long)thread[1]!));
        var audit = Assert.Single(await RowsAsync(d.TenantId,
            "SELECT EntityId FROM platform.AuditLog WHERE TenantId = @t AND Action = N'Ops:ChatMessage'", ("@t", d.TenantId)));
        Assert.Equal(message.Id, (Guid)audit[0]!);
        var inbox = await RowAsync(d.TenantId, "SELECT COUNT(*), MAX(CAST(CASE WHEN WaitingSince IS NULL THEN 0 ELSE 1 END AS int)) FROM chat.SupportInbox WHERE TenantId = @t", ("@t", d.TenantId));
        Assert.Equal(1, inbox[0]);
        Assert.Equal(0, inbox[1]); // answered by the staff message
        var nudge = Assert.Single(_nudges.Messages(support.Id), n => n.FromStaff == true);
        Assert.Equal(2, nudge.Seq);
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

using System.Data;
using DealerPlatform.Data;
using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Chat;

/// <summary>
/// Who writes a chat message: a user of the dealership (<see cref="User"/>), or a DealerDynamo staff member (<see cref="Staff"/>, by their
/// sign-in subject). The database lets the application login store either kind, so this type is the guard: the dealership endpoints
/// (<c>/api/chat</c>) only ever build <see cref="User"/> from the signed-in user; <see cref="Staff"/> is for the staff console (<c>/ops</c>) only.
/// </summary>
public sealed record ChatSender
{
    private ChatSender(Guid? userId, string? staffSubject)
    {
        UserId = userId;
        StaffSubject = staffSubject;
    }

    /// <summary>The dealership user who writes; null for staff.</summary>
    public Guid? UserId { get; }

    /// <summary>The staff member's sign-in subject; null for a dealership user. Never shown to dealers.</summary>
    public string? StaffSubject { get; }

    public bool IsStaff => StaffSubject is not null;

    public ChatSenderKind Kind => IsStaff ? ChatSenderKind.Staff : ChatSenderKind.User;

    /// <summary>A dealership user: the signed-in user only.</summary>
    public static ChatSender User(Guid userId) =>
        userId == Guid.Empty ? throw new ArgumentException("A user sender needs a user id.", nameof(userId)) : new ChatSender(userId, null);

    /// <summary>A staff member, by sign-in subject. For the staff console only: never from a dealership endpoint.</summary>
    public static ChatSender Staff(string staffSubject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffSubject);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(staffSubject.Length, ChatMessage.MaxStaffSubjectLength, nameof(staffSubject));
        return new ChatSender(null, staffSubject);
    }
}

/// <summary>
/// One message as read: <see cref="SenderName"/> is the sending user's display name through the people directory
/// (<see cref="PeopleDirectory.UnavailableName"/> when their stored name does not decrypt; null for staff).
/// </summary>
public sealed record ChatMessageRow(
    long Seq, ChatSenderKind SenderKind, Guid? SenderUserId, string? StaffSubject, string? SenderName, string Body, DateTime SentAt);

/// <summary>A page of a thread, ascending by sequence, with the thread's newest sequence and the reader's last-read sequence.</summary>
public sealed record ChatPage(IReadOnlyList<ChatMessageRow> Items, bool HasEarlier, long LastSeq, long LastReadSeq);

/// <summary>
/// A colleague as listed (Task 3): <see cref="Active"/> false for a user who is not Active but with whom the reader has a direct thread;
/// <see cref="ThreadId"/> null when there is no such thread (then <see cref="Unread"/> is 0 and <see cref="LastMessageAt"/> null).
/// </summary>
public sealed record ChatColleagueRow(Guid UserId, string DisplayName, bool Active, Guid? ThreadId, long Unread, DateTime? LastMessageAt);

/// <summary>Unread totals (Task 3): every direct thread of the reader; the support thread (null when not asked for).</summary>
public sealed record ChatUnread(long Colleagues, long? Support);

/// <summary>
/// Chat plan Task 2: the conversation rules in one place, shared by the dealership endpoints and (Task 4) the staff console. Holds no
/// context: every method works on the <see cref="PlatformDbContext"/> it is given (the request's for a dealership user, an operator
/// connection's for staff), so the tenant is always the context's (RLS). Message text is never logged, audited or put in an exception.
/// Names come from the <see cref="PeopleDirectory"/> (people data encryption, Task 5), cached on the given context: a page of messages reads
/// the names of its distinct senders in one statement, the colleague list reads the dealership once. While the key-encryption key cannot be
/// reached (past the key cache), a page with a sender and the colleague list answer 503 (the global handler); accepted. Names only: no
/// address is decrypted here (final review C M2).
/// <list type="bullet">
/// <item>Who may read a thread: <see cref="FindReadableAsync"/> (a direct thread's two members; the support thread for holders of
/// <c>chat.support</c>). Anything else, of this dealership or another, is "not there".</item>
/// <item>Sending: <see cref="PostAsync(PlatformDbContext, Guid, ChatSender, Guid, string, Func{PlatformDbContext, ChatMessage, CancellationToken, Task}?, CancellationToken)"/>,
/// one transaction under the thread row's update lock, so sequences are gap-free and strictly increasing and a client message id is stored
/// once per sender; <see cref="IChatNudges.MessagePostedAsync"/> after the commit.</item>
/// </list>
/// </summary>
public sealed partial class ChatService(TimeProvider time, IChatNudges nudges, PeopleDirectory people, ILogger<ChatService> logger)
{
    /// <summary>The permission that opens the dealership's support conversation (held at any rooftop).</summary>
    public const string SupportPermission = "chat.support";

    public const int MaxBodyLength = ChatMessage.MaxBodyLength;

    /// <summary>
    /// Whether <paramref name="text"/> has a visible character: one that is not whitespace, a control character or a Unicode format character
    /// (category Cf: zero-width space, BOM, joiners). Only the emptiness test uses this; such characters inside a real message are kept.
    /// </summary>
    public static bool HasVisibleText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Any(c => !char.IsWhiteSpace(c) && !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format);
    }

    /// <summary>
    /// The thread if <paramref name="userId"/> may read it: a direct thread they are a member of, or the support thread when
    /// <paramref name="hasSupportPermission"/>. Null otherwise, and for an id that does not exist or belongs to another dealership (RLS).
    /// Run again when chosen as a deadlock victim (<see cref="ReadAsync"/>).
    /// </summary>
    public Task<ChatThread?> FindReadableAsync(PlatformDbContext db, Guid threadId, Guid userId, bool hasSupportPermission, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return ReadAsync(db, threadId, "find", c => FindReadableOnceAsync(db, threadId, userId, hasSupportPermission, c), ct);
    }

    private static async Task<ChatThread?> FindReadableOnceAsync(PlatformDbContext db, Guid threadId, Guid userId, bool hasSupportPermission, CancellationToken ct)
    {
        var thread = await db.Set<ChatThread>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == threadId, ct);
        if (thread is null)
            return null;
        if (thread.Kind == ChatThreadKind.Support)
            return hasSupportPermission ? thread : null;
        return await db.Set<ChatThreadMember>().AnyAsync(m => m.ThreadId == threadId && m.UserId == userId, ct) ? thread : null;
    }

    /// <summary>
    /// The direct thread between <paramref name="userId"/> and <paramref name="otherUserId"/>, created with both members if there is none.
    /// The caller has checked that the other user is someone else of this dealership and Active. Two first opens at once meet on
    /// <c>UX_Thread_DirectKey</c>: the loser reads the winner's thread. Returned untracked.
    /// </summary>
    public async Task<ChatThread> OpenDirectAsync(PlatformDbContext db, Guid userId, Guid otherUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (userId == otherUserId)
            throw new ArgumentException("A direct thread needs two different users.", nameof(otherUserId));
        var key = ChatThread.DirectKeyFor(userId, otherUserId);
        if (await FindDirectAsync(db, key, ct) is { } existing)
            return existing;

        var tenantId = TenantOf(db);
        var thread = new ChatThread { TenantId = tenantId, Kind = ChatThreadKind.Direct, DirectKey = key };
        db.Add(thread);
        var members = new[] { userId, otherUserId }
            .Select(u => new ChatThreadMember { TenantId = tenantId, ThreadId = thread.Id, UserId = u })
            .ToList();
        db.AddRange(members);
        try
        {
            await db.SaveChangesAsync(ct);
            return thread;
        }
        catch (DbUpdateException e) when (IsUniqueViolation(e, "UX_Thread_DirectKey"))
        {
            Detach(db, [thread, .. members]);
            return await FindDirectAsync(db, key, ct) ?? throw new InvalidOperationException("The direct thread vanished after a concurrent create.", e);
        }
        finally
        {
            Detach(db, [thread, .. members]);
        }
    }

    /// <summary>
    /// The dealership's support thread, created if there is none (two first opens meet on <c>UX_Thread_Support</c>). With
    /// <paramref name="memberUserId"/> (a dealership user opening it) that user gets a member row, which holds their last-read sequence;
    /// staff pass null. Returned untracked.
    /// </summary>
    public async Task<ChatThread> OpenSupportAsync(PlatformDbContext db, Guid? memberUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var thread = await FindSupportAsync(db, ct);
        if (thread is null)
        {
            var created = new ChatThread { TenantId = TenantOf(db), Kind = ChatThreadKind.Support };
            db.Add(created);
            try
            {
                await db.SaveChangesAsync(ct);
                thread = created;
            }
            catch (DbUpdateException e) when (IsUniqueViolation(e, "UX_Thread_Support"))
            {
                Detach(db, [created]);
                thread = await FindSupportAsync(db, ct) ?? throw new InvalidOperationException("The support thread vanished after a concurrent create.", e);
            }
            finally
            {
                Detach(db, [created]);
            }
        }
        if (memberUserId is { } userId)
            await EnsureMemberAsync(db, thread.Id, userId, ct);
        return thread;
    }

    /// <summary>
    /// Task 4: the dealership's support thread, or null when there is none; never creates one and never returns a direct thread. The staff
    /// console finds a dealership's conversation only through this (untracked). Run again when chosen as a deadlock victim.
    /// </summary>
    public Task<ChatThread?> FindSupportAsync(PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return ReadAsync(db, null, "find-support",
            c => db.Set<ChatThread>().AsNoTracking().SingleOrDefaultAsync(t => t.Kind == ChatThreadKind.Support, c), ct);
    }

    /// <summary>
    /// The newest sequence <paramref name="userId"/> has read in the thread; 0 when they have no member row. Run again when chosen as a
    /// deadlock victim.
    /// </summary>
    public Task<long> LastReadSeqAsync(PlatformDbContext db, Guid threadId, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return ReadAsync(db, threadId, "last-read", c => LastReadSeqOnceAsync(db, threadId, userId, c), ct);
    }

    private static Task<long> LastReadSeqOnceAsync(PlatformDbContext db, Guid threadId, Guid userId, CancellationToken ct) =>
        db.Set<ChatThreadMember>().AsNoTracking().Where(m => m.ThreadId == threadId && m.UserId == userId)
            .Select(m => m.LastReadSeq).FirstOrDefaultAsync(ct);

    /// <summary>
    /// The message <paramref name="sender"/> stored in the thread under <paramref name="clientMessageId"/>, if any (untracked). Outside a
    /// transaction it is run again when chosen as a deadlock victim.
    /// </summary>
    public Task<ChatMessage?> FindStoredAsync(PlatformDbContext db, Guid threadId, ChatSender sender, Guid clientMessageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sender);
        return ReadAsync(db, threadId, "find-stored", c => FindStoredOnceAsync(db, threadId, sender, clientMessageId, c), ct);
    }

    private static Task<ChatMessage?> FindStoredOnceAsync(PlatformDbContext db, Guid threadId, ChatSender sender, Guid clientMessageId, CancellationToken ct)
    {
        var kind = sender.Kind;
        var userId = sender.UserId;
        var subject = sender.StaffSubject;
        return db.Set<ChatMessage>().AsNoTracking()
            .Where(m => m.ThreadId == threadId && m.ClientMessageId == clientMessageId && m.SenderKind == kind
                        && m.SenderUserId == userId && m.StaffSubject == subject)
            .SingleOrDefaultAsync(ct);
    }

    /// <inheritdoc cref="PostAsync(PlatformDbContext, Guid, ChatSender, Guid, string, Func{PlatformDbContext, ChatMessage, CancellationToken, Task}?, CancellationToken)"/>
    public Task<(ChatMessage Message, bool Created)> PostAsync(
        PlatformDbContext db, Guid threadId, ChatSender sender, Guid clientMessageId, string body, CancellationToken ct) =>
        PostAsync(db, threadId, sender, clientMessageId, body, null, ct);

    /// <summary>
    /// Stores a message, or returns the one <paramref name="sender"/> already stored under <paramref name="clientMessageId"/> in this thread
    /// (<c>Created</c> false: nothing is written, the sequence does not move, nobody is nudged). One transaction of its own (the context must
    /// have none open): the thread row is read under an update lock, which serialises every send to the thread; the client id is checked under
    /// it; the next sequence is <c>LastSeq + 1</c>; the thread's counters and the message are saved together; a user sender's own last-read
    /// sequence moves to the new message; a support message touches the staff inbox (<c>chat.usp_TouchSupportInbox</c>, inside this
    /// transaction, so touches arrive in sequence order); then <paramref name="beforeCommit"/> (Task 4: the staff audit row), then the commit.
    /// Any failure rolls everything back, so no sequence is ever skipped; a deadlock victim (1205) is run again whole, at most
    /// <see cref="MaxDeadlockRetries"/> more times (<paramref name="beforeCommit"/> then runs again in the new transaction). After the commit, <see cref="IChatNudges.MessagePostedAsync"/>;
    /// its failure is logged (type only) and never fails the send. The caller has checked access (<see cref="FindReadableAsync"/>) and
    /// validated <paramref name="body"/>; this re-checks the bounds, and refuses a staff sender on a direct thread.
    /// </summary>
    public async Task<(ChatMessage Message, bool Created)> PostAsync(
        PlatformDbContext db, Guid threadId, ChatSender sender, Guid clientMessageId, string body,
        Func<PlatformDbContext, ChatMessage, CancellationToken, Task>? beforeCommit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(body);
        if (clientMessageId == Guid.Empty)
            throw new ArgumentException("A client message id is required.", nameof(clientMessageId));
        var text = body.Trim();
        if (text.Length > MaxBodyLength || !HasVisibleText(text))
            throw new ArgumentException($"The message text must have a visible character and at most {MaxBodyLength} characters after trimming.", nameof(body));
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("PostAsync runs its own transaction; pass work that must share it as beforeCommit.");

        var tenantId = TenantOf(db);
        // A thread this context already tracks (it opened it) would shadow the locked read below with stale counters.
        Detach(db, [.. db.ChangeTracker.Entries<ChatThread>().Where(e => e.Entity.Id == threadId).Select(e => e.Entity)]);

        ChatThread thread;
        ChatMessage message;
        for (var attempt = 0; ; attempt++)
        {
            // Final fix A1: a deadlock victim (1205) has had its whole transaction rolled back by the server, so the attempt is run again
            // from the start, at most MaxDeadlockRetries more times. Nothing of a failed attempt survives (beforeCommit's writes share the
            // transaction), the replay check makes a repeat of a committed id harmless, and the nudge below runs once, after the commit.
            var tracked = db.ChangeTracker.Entries().Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
            try
            {
                var stored = await PostOnceAsync(db, tenantId, threadId, sender, clientMessageId, text, beforeCommit, ct);
                if (stored.Replayed is { } replayed)
                    return (replayed, false);
                (thread, message) = (stored.Thread!, stored.Message!);
                break;
            }
            catch (Exception e) when (IsDeadlock(e) && attempt < MaxDeadlockRetries)
            {
                Detach(db, [.. db.ChangeTracker.Entries().Select(x => x.Entity).Where(x => !tracked.Contains(x))]);
                LogDeadlockRetry(logger, threadId, tenantId, "send", attempt + 1);
                await Task.Delay(Backoff(attempt), time, ct);
            }
        }

        try
        {
            await nudges.MessagePostedAsync(tenantId, thread, message.Seq, sender.IsStaff, ct);
        }
#pragma warning disable CA1031 // A failed nudge must never fail the send: the client catches up on its next read.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogNudgeFailed(logger, thread.Id, tenantId, e.GetType().Name);
        }
        return (message, true);
    }

    /// <summary>The outcome of one attempt of <see cref="PostAsync(PlatformDbContext, Guid, ChatSender, Guid, string, Func{PlatformDbContext, ChatMessage, CancellationToken, Task}?, CancellationToken)"/>: the committed message, or the stored one it replays.</summary>
    private sealed record PostAttempt(ChatThread? Thread, ChatMessage? Message, ChatMessage? Replayed);

    /// <summary>One attempt of a send, in its own transaction (see <see cref="PostAsync(PlatformDbContext, Guid, ChatSender, Guid, string, Func{PlatformDbContext, ChatMessage, CancellationToken, Task}?, CancellationToken)"/>).</summary>
    private async Task<PostAttempt> PostOnceAsync(
        PlatformDbContext db, Guid tenantId, Guid threadId, ChatSender sender, Guid clientMessageId, string text,
        Func<PlatformDbContext, ChatMessage, CancellationToken, Task>? beforeCommit, CancellationToken ct)
    {
        ChatThread thread;
        ChatMessage message;
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            thread = await db.Set<ChatThread>()
                .FromSql($"SELECT * FROM chat.Thread WITH (UPDLOCK, ROWLOCK) WHERE TenantId = {tenantId} AND Id = {threadId}")
                .SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("The chat thread does not exist in this context's dealership.");
            // The time is taken under the lock, and never before the thread's last message: within a thread SentAt never decreases as Seq
            // increases, even when hosts' clocks disagree, so LastMessageAt and the inbox touch (which trusts sequence order) never go back.
            var now = Milliseconds(time.GetUtcNow().UtcDateTime);
            var sentAt = thread.LastMessageAt is { } last && last > now ? DateTime.SpecifyKind(last, DateTimeKind.Utc) : now;
            try
            {
                if (sender.IsStaff && thread.Kind != ChatThreadKind.Support)
                    throw new InvalidOperationException("Staff write only to a dealership's support conversation.");

                // Authoritative replay check: a concurrent first send of this id held the thread lock until it committed.
                if (await FindStoredOnceAsync(db, threadId, sender, clientMessageId, ct) is { } stored)
                {
                    await tx.RollbackAsync(ct);
                    return new PostAttempt(null, null, stored);
                }

                var seq = thread.LastSeq + 1;
                thread.LastSeq = seq;
                thread.LastMessageAt = sentAt;
                if (thread.Kind == ChatThreadKind.Support)
                {
                    if (sender.IsStaff)
                        thread.LastStaffSeq = seq;
                    else
                        thread.LastDealerSeq = seq;
                }
                message = new ChatMessage
                {
                    TenantId = tenantId, ThreadId = threadId, Seq = seq, SenderKind = sender.Kind, SenderUserId = sender.UserId,
                    StaffSubject = sender.StaffSubject, Body = text, SentAt = sentAt, ClientMessageId = clientMessageId,
                };
                db.Add(message);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException e) when (IsUniqueViolation(e, "UX_Message_ClientMessage"))
                {
                    // Only reachable if something wrote this id without the thread lock; the stored message is the answer all the same.
                    await tx.RollbackAsync(ct);
                    Detach(db, [message]);
                    return new PostAttempt(null, null, await FindStoredOnceAsync(db, threadId, sender, clientMessageId, ct)
                        ?? throw new InvalidOperationException("A duplicate client message id could not be read back.", e));
                }
                finally
                {
                    Detach(db, [message]);
                }

                if (sender.UserId is { } userId)
                {
                    if (thread.Kind == ChatThreadKind.Support)
                        await EnsureMemberAsync(db, threadId, userId, ct);
                    await AdvanceReadAsync(db, threadId, userId, seq, ct);
                }
                if (thread.Kind == ChatThreadKind.Support)
                    await TouchSupportInboxAsync(db, sentAt, fromDealer: !sender.IsStaff, ct);
                if (beforeCommit is not null)
                    await beforeCommit(db, message, ct);
                await tx.CommitAsync(ct);
            }
            finally
            {
                Detach(db, [thread]);
            }
        }
        return new PostAttempt(thread, message, null);
    }

    /// <summary>
    /// Moves <paramref name="userId"/>'s last-read sequence to <paramref name="seq"/> (null: the newest message), clamped to the thread's
    /// newest sequence; never backwards. On the support thread a reader without a member row gets one. Each statement stands alone and
    /// repeating them changes nothing more, so a deadlock victim (1205) is run again whole, as a read is (<see cref="ReadAsync"/>).
    /// </summary>
    public Task MarkReadAsync(PlatformDbContext db, ChatThread thread, Guid userId, long? seq, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(thread);
        if (seq is < 0)
            throw new ArgumentOutOfRangeException(nameof(seq), "A sequence is never negative.");
        return ReadAsync(db, thread.Id, "mark-read", async c =>
        {
            await MarkReadOnceAsync(db, thread, userId, seq, c);
            return true;
        }, ct);
    }

    private async Task MarkReadOnceAsync(PlatformDbContext db, ChatThread thread, Guid userId, long? seq, CancellationToken ct)
    {
        // LastSeq only grows, so a value read now never clamps above what the thread holds.
        var lastSeq = await db.Set<ChatThread>().AsNoTracking().Where(t => t.Id == thread.Id).Select(t => t.LastSeq).SingleAsync(ct);
        var target = Math.Min(seq ?? lastSeq, lastSeq);
        if (thread.Kind == ChatThreadKind.Support)
            await EnsureMemberAsync(db, thread.Id, userId, ct);
        if (target > 0)
            await AdvanceReadAsync(db, thread.Id, userId, target, ct);
    }

    /// <summary>
    /// A page of the thread for <paramref name="userId"/>: by default the newest <paramref name="take"/> messages; with
    /// <paramref name="before"/> the newest ones below that sequence; with <paramref name="after"/> the oldest ones above it (catching up).
    /// Items ascend by sequence. Sequences are gap-free from 1, so there is an earlier message exactly when the lowest item is above 1.
    /// A null <paramref name="userId"/> (staff, Task 4) reads no read marker: <see cref="ChatPage.LastReadSeq"/> is then 0 and means nothing.
    /// </summary>
    public async Task<ChatPage> ListAsync(PlatformDbContext db, Guid threadId, Guid? userId, long? before, long? after, int take, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (before is not null && after is not null)
            throw new ArgumentException("Use before or after, not both.", nameof(before));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
        return await ReadAsync(db, threadId, "list", c => ListOnceAsync(db, threadId, userId, before, after, take, c), ct);
    }

    private async Task<ChatPage> ListOnceAsync(PlatformDbContext db, Guid threadId, Guid? userId, long? before, long? after, int take, CancellationToken ct)
    {
        var lastSeq = await db.Set<ChatThread>().AsNoTracking().Where(t => t.Id == threadId).Select(t => t.LastSeq).SingleAsync(ct);
        var lastRead = userId is { } reader ? await LastReadSeqOnceAsync(db, threadId, reader, ct) : 0;
        var messages = db.Set<ChatMessage>().AsNoTracking().Where(m => m.ThreadId == threadId);
        var page = after is { } a
            ? messages.Where(m => m.Seq > a).OrderBy(m => m.Seq).Take(take)
            : (before is { } b ? messages.Where(m => m.Seq < b) : messages).OrderByDescending(m => m.Seq).Take(take);
        var stored = await page
            .Select(m => new { m.Seq, m.SenderKind, m.SenderUserId, m.StaffSubject, m.Body, m.SentAt })
            .ToListAsync(ct);
        // The senders' names in one read for the page (never one per message); staff messages have no user.
        var senderIds = stored.Where(m => m.SenderKind == ChatSenderKind.User && m.SenderUserId is not null)
            .Select(m => m.SenderUserId!.Value).Distinct().ToList();
        var names = senderIds.Count == 0 ? new Dictionary<Guid, string>() : await people.NamesOfAsync(db, senderIds, ct);
        var rows = stored.Select(m => new ChatMessageRow(m.Seq, m.SenderKind, m.SenderUserId, m.StaffSubject,
                m.SenderUserId is { } sender && names.TryGetValue(sender, out var name) ? name : null, m.Body, m.SentAt))
            .ToList();
        rows.Sort((x, y) => x.Seq.CompareTo(y.Seq));
        // HasEarlier: a message exists below the lowest item. An empty page (for example "after" the newest message) says false, whatever
        // lies before its cursor: a client catching up already holds the earlier messages.
        return new ChatPage(rows, rows.Count > 0 && rows[0].Seq > 1, Math.Max(lastSeq, rows.Count > 0 ? rows[^1].Seq : 0), lastRead);
    }

    /// <summary>
    /// Task 3: the colleagues of <paramref name="userId"/>: every other Active user of the dealership (RLS), plus any user who is not Active but
    /// shares a direct thread with them, each with that thread, its unread count (<c>LastSeq - LastReadSeq</c> of the reader's member row) and
    /// its last message time. Names come from the people directory (every person's name, read first, in
    /// <see cref="PeopleDirectory.NamesOrder"/>; names only), then the colleagues are queried without any people column (one statement); a person added
    /// between the two reads is left out of this answer. Status is not here: it lives in Redis (<see cref="ChatPresence"/>).
    /// </summary>
    public Task<IReadOnlyList<ChatColleagueRow>> ColleaguesAsync(PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return ReadAsync(db, null, "colleagues", c => ColleaguesOnceAsync(db, userId, c), ct);
    }

    private async Task<IReadOnlyList<ChatColleagueRow>> ColleaguesOnceAsync(PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        var everyone = await people.AllNamesAsync(db, ct);
        var rows = await (
                from u in db.Set<User>().AsNoTracking()
                join d in DirectThreadsOf(db, userId) on u.Id equals d.OtherUserId into threads
                from d in threads.DefaultIfEmpty()
                where u.Id != userId && (u.Status == UserStatus.Active || d!.ThreadId != null)
                select new { u.Id, Active = u.Status == UserStatus.Active, d!.ThreadId, d.Unread, d.LastMessageAt })
            .ToDictionaryAsync(r => r.Id, ct);
        return [.. everyone.Where(p => rows.ContainsKey(p.Id)).Select(p => (Person: p, Row: rows[p.Id]))
            .Select(x => new ChatColleagueRow(x.Person.Id, x.Person.DisplayName, x.Row.Active, x.Row.ThreadId, Math.Max(0, x.Row.Unread ?? 0), x.Row.LastMessageAt))];
    }

    /// <summary>
    /// Task 3: unread totals for <paramref name="userId"/>. Colleagues: every direct thread of theirs, whatever the other member's status, so
    /// the total equals the sum of <see cref="ColleaguesAsync"/>. Support (only when <paramref name="includeSupport"/>): 0 without a support
    /// thread, else its <c>LastSeq</c> less the reader's last-read sequence (0 without a member row: never opened means all unread).
    /// </summary>
    public Task<ChatUnread> UnreadAsync(PlatformDbContext db, Guid userId, bool includeSupport, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return ReadAsync(db, null, "summary", c => UnreadOnceAsync(db, userId, includeSupport, c), ct);
    }

    private static async Task<ChatUnread> UnreadOnceAsync(PlatformDbContext db, Guid userId, bool includeSupport, CancellationToken ct)
    {
        var colleagues = await DirectThreadsOf(db, userId).Select(d => d.Unread > 0 ? d.Unread : 0).SumAsync(ct) ?? 0;
        if (!includeSupport)
            return new ChatUnread(colleagues, null);
        var support = await (
                from t in db.Set<ChatThread>().AsNoTracking()
                where t.Kind == ChatThreadKind.Support
                join m in db.Set<ChatThreadMember>().AsNoTracking().Where(m => m.UserId == userId) on t.Id equals m.ThreadId into members
                from m in members.DefaultIfEmpty()
                select (long?)(t.LastSeq - ((long?)m!.LastReadSeq ?? 0)))
            .FirstOrDefaultAsync(ct) ?? 0;
        return new ChatUnread(colleagues, Math.Max(0, support));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// How many times a deadlock victim (SQL error 1205) is run again, on a send and on the reads above (so at most 1 + this attempts).
    /// With read-committed snapshot off, a user's send (thread lock, then their member row) and their own summary or colleague read (member
    /// row, then thread) can deadlock; production runs with snapshot on, where reads take no shared locks, but neither mode answers 500.
    /// </summary>
    public const int MaxDeadlockRetries = 3;

    /// <summary>
    /// Runs a read, again when it was chosen as a deadlock victim (at most <see cref="MaxDeadlockRetries"/> more times). Only outside a
    /// transaction: inside a caller's, the 1205 has rolled back the caller's work, which only the caller can redo. Internal so the chat
    /// endpoints run their own reads on the same request paths through it (final fix S1: a bare read chosen as victim answered 500).
    /// </summary>
    internal async Task<T> ReadAsync<T>(PlatformDbContext db, Guid? threadId, string operation, Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await read(ct);
            }
            catch (Exception e) when (IsDeadlock(e) && attempt < MaxDeadlockRetries && db.Database.CurrentTransaction is null)
            {
                LogDeadlockRetry(logger, threadId ?? Guid.Empty, db.Tenant.TenantId ?? Guid.Empty, operation, attempt + 1);
                await Task.Delay(Backoff(attempt), time, ct);
            }
        }
    }

    /// <summary>SQL Server error 1205 (chosen as deadlock victim), directly or wrapped (EF's <c>DbUpdateException</c>).</summary>
    internal static bool IsDeadlock(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is SqlException { Number: 1205 })
                return true;
        }
        return false;
    }

    /// <summary>25 to 75 ms, then 50 to 150 ms, then 100 to 300 ms: long enough for the winner to commit.</summary>
    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds((25 << attempt) * (1 + Random.Shared.NextDouble() * 2));

    /// <summary>A direct thread of the reader as seen from their member row: the other member, the thread, and the reader's unread count.</summary>
    private sealed class DirectThreadRow
    {
        public Guid OtherUserId { get; init; }
        public Guid? ThreadId { get; init; }
        public long? Unread { get; init; }
        public DateTime? LastMessageAt { get; init; }
    }

    /// <summary>
    /// The reader's direct threads: their member rows (seek on <c>IX_ThreadMember_TenantId_UserId</c>), the thread, and the other member row
    /// (seek on <c>UX_ThreadMember_Thread_User</c>). A direct thread always has exactly its two members, so one row per colleague.
    /// </summary>
    private static IQueryable<DirectThreadRow> DirectThreadsOf(PlatformDbContext db, Guid userId) =>
        from mine in db.Set<ChatThreadMember>().AsNoTracking()
        where mine.UserId == userId
        join t in db.Set<ChatThread>().AsNoTracking() on mine.ThreadId equals t.Id
        where t.Kind == ChatThreadKind.Direct
        join other in db.Set<ChatThreadMember>().AsNoTracking() on t.Id equals other.ThreadId
        where other.UserId != userId
        select new DirectThreadRow { OtherUserId = other.UserId, ThreadId = t.Id, Unread = t.LastSeq - mine.LastReadSeq, LastMessageAt = t.LastMessageAt };

    private static Task<ChatThread?> FindDirectAsync(PlatformDbContext db, string key, CancellationToken ct) =>
        db.Set<ChatThread>().AsNoTracking().SingleOrDefaultAsync(t => t.DirectKey == key, ct);

    /// <summary>
    /// Inserts the member row unless it exists, as one statement batch on the context's connection (and transaction, when one is open). A
    /// concurrent insert of the same row is a 2601/2627 absorbed inside the batch (statement-level: an open transaction survives), the
    /// <c>Conversations.GetOrCreateAsync</c> pattern.
    /// </summary>
    private Task<int> EnsureMemberAsync(PlatformDbContext db, Guid threadId, Guid userId, CancellationToken ct)
    {
        var tenantId = TenantOf(db);
        var actor = db.Tenant.UserId;
        var now = Milliseconds(time.GetUtcNow().UtcDateTime);
        return db.Database.ExecuteSqlAsync($"""
            IF NOT EXISTS (SELECT 1 FROM chat.ThreadMember WHERE TenantId = {tenantId} AND ThreadId = {threadId} AND UserId = {userId})
            BEGIN
            BEGIN TRY
                INSERT chat.ThreadMember (Id, TenantId, ThreadId, UserId, LastReadSeq, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({Guid.NewGuid()}, {tenantId}, {threadId}, {userId}, 0, {now}, {now}, {actor}, {actor});
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
            END CATCH
            END
            """, ct);
    }

    /// <summary>One set-based UPDATE, so it never moves backwards and never meets another writer's row version.</summary>
    private Task<int> AdvanceReadAsync(PlatformDbContext db, Guid threadId, Guid userId, long seq, CancellationToken ct)
    {
        var actor = db.Tenant.UserId;
        var now = Milliseconds(time.GetUtcNow().UtcDateTime);
        return db.Set<ChatThreadMember>()
            .Where(m => m.ThreadId == threadId && m.UserId == userId && m.LastReadSeq < seq)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.LastReadSeq, seq).SetProperty(m => m.UpdatedAt, now).SetProperty(m => m.UpdatedBy, actor), ct);
    }

    private static Task<int> TouchSupportInboxAsync(PlatformDbContext db, DateTime at, bool fromDealer, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            "EXEC chat.usp_TouchSupportInbox @LastMessageAt = @at, @FromDealer = @fromDealer",
            [
                new SqlParameter("@at", SqlDbType.DateTime2) { Scale = 3, Value = at },
                new SqlParameter("@fromDealer", SqlDbType.Bit) { Value = fromDealer },
            ],
            ct);

    private static Guid TenantOf(PlatformDbContext db) =>
        db.Tenant.TenantId ?? throw new InvalidOperationException("Chat needs a context with a tenant.");

    private static void Detach(PlatformDbContext db, IEnumerable<object> entities)
    {
        foreach (var entity in entities)
            db.Entry(entity).State = EntityState.Detached;
    }

    /// <summary>The instant as stored (<c>datetime2(3)</c>), so what a send returns equals what a later read returns.</summary>
    private static DateTime Milliseconds(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static bool IsUniqueViolation(DbUpdateException e, string index) =>
        e.InnerException is SqlException { Number: 2601 or 2627 } sql && sql.Message.Contains(index, StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Chat {Operation} for thread {ThreadId} of tenant {TenantId} was a deadlock victim; attempt {Attempt} runs again")]
    private static partial void LogDeadlockRetry(ILogger logger, Guid threadId, Guid tenantId, string operation, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat nudge for thread {ThreadId} of tenant {TenantId} failed ({ErrorType}); dropped")]
    private static partial void LogNudgeFailed(ILogger logger, Guid threadId, Guid tenantId, string errorType);
}

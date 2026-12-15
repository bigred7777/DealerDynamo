using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Chat;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Chat;

/// <summary>
/// Chat plan Task 2: conversations for dealership users, <c>/api/chat</c>; Task 3 adds colleagues, status (presence) and the unread summary. Every route is about the signed-in user (<c>RequireTenant</c>), so
/// none works under "view as dealer" and none is marked for impersonated writes. Rules:
/// <list type="bullet">
/// <item>A thread or user that is not the caller's to see answers 404 <c>not-found</c>, exactly like one that does not exist: another
/// dealership's (RLS), a direct thread the caller is not in, the support thread without <c>chat.support</c>, oneself. Only
/// <c>GET /support</c> answers 403 without the permission.</item>
/// <item>Messages are sent as the signed-in user only (<see cref="ChatSender.User"/>); this file never builds a staff sender. Staff appear
/// as exactly <see cref="SupportName"/>, with no user id and no address.</item>
/// <item>Message text is never logged and never put in a problem; validation names the field, never the value.</item>
/// <item>Names come from the people directory (people data encryption, Task 5): a user whose stored name does not decrypt is
/// <see cref="PeopleDirectory.UnavailableName"/>. A send reads the sender's name before anything else changes, so a key-encryption key that
/// cannot be reached answers 503 with nothing stored, nudged or counted.</item>
/// </list>
/// </summary>
public static partial class ChatEndpoints
{
    /// <summary>What dealers see as the sender of every staff message.</summary>
    public const string SupportName = "DealerDynamo support";

    /// <summary>The <c>reasonCode</c> of the 409 for a colleague who is not Active (disabled, or invited and never signed in).</summary>
    public const string UserDisabledReason = "chat-user-disabled";

    public const int DefaultTake = 50;

    public const int MaxTake = 100;

    /// <summary>A conversation: <c>Kind</c> is <c>Support</c> or <c>Direct</c>; <c>LastReadSeq</c> is the caller's.</summary>
    public sealed record ChatThreadView(Guid Id, string Kind, long LastSeq, long LastReadSeq);

    /// <summary>A message as a dealer sees it: <c>Sender</c> is the user's display name, or exactly "DealerDynamo support".</summary>
    public sealed record ChatMessageView(long Seq, string Sender, Guid? SenderUserId, bool Mine, string Body, DateTime SentAt);

    /// <summary>A page ascending by sequence. <c>HasEarlier</c>: a message exists below the lowest item; false on an empty page (an empty
    /// <c>after</c> page included).</summary>
    public sealed record ChatMessagePage(IReadOnlyList<ChatMessageView> Items, bool HasEarlier, long LastSeq, long LastReadSeq);

    public sealed record SendChatMessage(Guid? ClientMessageId, string? Body);

    public sealed record MarkChatRead(long? Seq);

    /// <summary>A status heartbeat: <c>State</c> is <c>active</c> (the app is in use) or <c>away</c> (idle or hidden).</summary>
    public sealed record SetChatPresence(string? State);

    /// <summary>
    /// A colleague (Task 3): every other Active user of the dealership, and any user who is not Active (<c>Active</c> false) with whom the
    /// caller has a conversation. <c>Status</c> is <c>Online</c>, <c>Away</c> or <c>Offline</c> (always Offline when not Active);
    /// <c>ThreadId</c> is the conversation with them, if any; <c>Unread</c> counts its messages after the caller's read marker.
    /// </summary>
    public sealed record ChatColleagueView(
        Guid UserId, string DisplayName, bool Active, string Status, Guid? ThreadId, long Unread, DateTime? LastMessageAt);

    /// <summary>Unread totals (Task 3): all colleague conversations; the support conversation, null without <c>chat.support</c>.</summary>
    public sealed record ChatSummaryView(long ColleaguesUnread, long? SupportUnread);

    public static IEndpointRouteBuilder MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        var chat = app.MapGroup("/api/chat").WithTags("Chat").RequireTenant();
        chat.MapPut("/direct/{userId:guid}", OpenDirectAsync).WithName("openDirectThread").Produces<ChatThreadView>();
        chat.MapGet("/support", OpenSupportAsync).RequirePermission(ChatService.SupportPermission).WithName("openSupportThread").Produces<ChatThreadView>();
        chat.MapGet("/threads/{threadId:guid}/messages", ListAsync).WithName("listChatMessages").Produces<ChatMessagePage>();
        chat.MapPost("/threads/{threadId:guid}/messages", SendAsync).WithName("sendChatMessage")
            .Produces<ChatMessageView>(StatusCodes.Status201Created).Produces<ChatMessageView>();
        chat.MapPut("/threads/{threadId:guid}/read", MarkReadAsync).WithName("markChatRead").Produces(StatusCodes.Status204NoContent);
        chat.MapGet("/colleagues", ListColleaguesAsync).WithName("listChatColleagues").Produces<List<ChatColleagueView>>();
        chat.MapGet("/summary", SummaryAsync).WithName("getChatSummary").Produces<ChatSummaryView>();
        chat.MapPut("/presence", SetPresenceAsync).WithName("setChatPresence").Produces(StatusCodes.Status204NoContent);
        chat.MapDelete("/presence", ClearPresenceAsync).WithName("clearChatPresence").Produces(StatusCodes.Status204NoContent);
        return app;
    }

    // ---------------------------------------------------------------- Task 3: colleagues, status, summary

    private static async Task<IResult> ListColleaguesAsync(
        RequestTenantContext request, PlatformDbContext db, ChatService chat, ChatPresence presence, CancellationToken ct)
    {
        var rows = await chat.ColleaguesAsync(db, request.UserId!.Value, ct);
        // Only Active colleagues have a status worth reading; a disabled user's entry (if one has not aged out yet) is ignored.
        var statuses = await presence.GetAsync(request.TenantId!.Value, [.. rows.Where(r => r.Active).Select(r => r.UserId)], ct);
        return TypedResults.Ok(rows.Select(r => new ChatColleagueView(
                r.UserId, r.DisplayName, r.Active,
                (r.Active && statuses.TryGetValue(r.UserId, out var status) ? status : ChatStatus.Offline).ToString(),
                r.ThreadId, r.Unread, r.LastMessageAt))
            .ToList());
    }

    private static async Task<IResult> SummaryAsync(
        RequestTenantContext request, PlatformDbContext db, IPermissionService permissions, ChatService chat, CancellationToken ct)
    {
        var me = request.UserId!.Value;
        var unread = await chat.UnreadAsync(db, me, await HasSupportAsync(permissions, me, ct), ct);
        return TypedResults.Ok(new ChatSummaryView(unread.Colleagues, unread.Support));
    }

    private static async Task<IResult> SetPresenceAsync(
        SetChatPresence body, HttpContext context, RequestTenantContext request, ChatPresence presence, ChatRateLimit limit, IChatNudges nudges,
        ILoggerFactory loggers, CancellationToken ct)
    {
        ChatPresenceState? state = body.State?.Trim().ToLowerInvariant() switch
        {
            "active" => ChatPresenceState.Active,
            "away" => ChatPresenceState.Away,
            _ => null,
        };
        if (state is null)
            return Invalid(new Dictionary<string, string>(StringComparer.Ordinal) { ["state"] = "Must be active or away." });

        var tenantId = request.TenantId!.Value;
        var me = request.UserId!.Value;
        if (await limit.HitPresenceAsync(tenantId, me, ct) is { Allowed: false } refused)
            return ChatRateLimit.Refused(context, refused.RetryAfter, "Too many status updates. Try again in a moment.");
        if (await presence.SetAsync(tenantId, me, state.Value, ct))
            await NudgePresenceAsync(nudges, loggers, tenantId, me, ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ClearPresenceAsync(
        RequestTenantContext request, ChatPresence presence, IChatNudges nudges, ILoggerFactory loggers, CancellationToken ct)
    {
        var tenantId = request.TenantId!.Value;
        var me = request.UserId!.Value;
        if (await presence.ClearAsync(tenantId, me, ct))
            await NudgePresenceAsync(nudges, loggers, tenantId, me, ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Tells the dealership's connections that a user's status changed. A failed nudge is logged (type only) and dropped: colleague lists
    /// also re-read every minute. Shared with sign-out (<c>AccountEndpoints</c>).
    /// </summary>
    internal static async Task NudgePresenceAsync(IChatNudges nudges, ILoggerFactory loggers, Guid tenantId, Guid userId, CancellationToken ct)
    {
        try
        {
            await nudges.PresenceChangedAsync(tenantId, userId, ct);
        }
#pragma warning disable CA1031 // A failed nudge must never fail the heartbeat.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogPresenceNudgeFailed(loggers.CreateLogger(typeof(ChatEndpoints).FullName!), tenantId, e.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat status nudge for tenant {TenantId} failed ({ErrorType}); dropped")]
    private static partial void LogPresenceNudgeFailed(ILogger logger, Guid tenantId, string errorType);

    private static async Task<IResult> OpenDirectAsync(Guid userId, RequestTenantContext request, PlatformDbContext db, ChatService chat, CancellationToken ct)
    {
        var me = request.UserId!.Value;
        if (userId == me)
            return UserNotFound();
        var status = await db.Set<User>().AsNoTracking().Where(u => u.Id == userId).Select(u => (UserStatus?)u.Status).SingleOrDefaultAsync(ct);
        if (status is null)
            return UserNotFound();
        if (status != UserStatus.Active)
            return UserDisabled();
        var thread = await chat.OpenDirectAsync(db, me, userId, ct);
        return TypedResults.Ok(await ViewAsync(db, chat, thread, me, ct));
    }

    private static async Task<IResult> OpenSupportAsync(RequestTenantContext request, PlatformDbContext db, ChatService chat, CancellationToken ct)
    {
        var me = request.UserId!.Value;
        var thread = await chat.OpenSupportAsync(db, me, ct);
        return TypedResults.Ok(await ViewAsync(db, chat, thread, me, ct));
    }

    private static async Task<IResult> ListAsync(
        Guid threadId, long? before, long? after, int? take, RequestTenantContext request, PlatformDbContext db, IPermissionService permissions,
        ChatService chat, CancellationToken ct)
    {
        var me = request.UserId!.Value;
        if (await chat.FindReadableAsync(db, threadId, me, await HasSupportAsync(permissions, me, ct), ct) is not { } thread)
            return ThreadNotFound();

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var size = take ?? DefaultTake;
        if (size is < 1 or > MaxTake)
            errors["take"] = $"Must be between 1 and {MaxTake}.";
        if (before is not null && after is not null)
            errors["before"] = "Use before or after, not both.";
        else if (before is < 1)
            errors["before"] = "Must be a sequence of 1 or more.";
        else if (after is < 0)
            errors["after"] = "Must be a sequence of 0 or more.";
        if (errors.Count > 0)
            return Invalid(errors);

        var page = await chat.ListAsync(db, thread.Id, me, before, after, size, ct);
        return TypedResults.Ok(new ChatMessagePage([.. page.Items.Select(row => View(row, me))], page.HasEarlier, page.LastSeq, page.LastReadSeq));
    }

    private static async Task<IResult> SendAsync(
        Guid threadId, SendChatMessage body, HttpContext context, RequestTenantContext request, PlatformDbContext db,
        IPermissionService permissions, ChatService chat, ChatRateLimit limit, PeopleDirectory people, CancellationToken ct)
    {
        var tenantId = request.TenantId!.Value;
        var me = request.UserId!.Value;
        if (await chat.FindReadableAsync(db, threadId, me, await HasSupportAsync(permissions, me, ct), ct) is not { } thread)
            return ThreadNotFound();

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.ClientMessageId is not { } clientMessageId || clientMessageId == Guid.Empty)
            errors["clientMessageId"] = "Required: a new id for each message, the same id when sending it again.";
        var text = body.Body?.Trim() ?? "";
        if (!ChatService.HasVisibleText(text))
            errors["body"] = "Required.";
        else if (text.Length > ChatService.MaxBodyLength)
            errors["body"] = $"At most {ChatService.MaxBodyLength:N0} characters.";
        if (errors.Count > 0)
            return Invalid(errors);

        // Read before the replay lookup, the rate limit and the post (cached on the request's context for MessageViewAsync): an
        // unreachable key-encryption key answers 503 here, before anything is stored, nudged or counted.
        await SenderNameAsync(db, chat, people, thread.Id, me, ct);
        var sender = ChatSender.User(me);
        var id = body.ClientMessageId!.Value;
        if (await chat.FindStoredAsync(db, thread.Id, sender, id, ct) is { } replayed)
            return TypedResults.Ok(await MessageViewAsync(db, chat, people, replayed, me, ct));
        if (thread.Kind == ChatThreadKind.Direct && !await OtherMemberActiveAsync(db, chat, thread.Id, me, ct))
            return UserDisabled();
        if (await limit.HitAsync(tenantId, me, ct) is { Allowed: false } refused)
            return ChatRateLimit.Refused(context, refused.RetryAfter);

        var (message, created) = await chat.PostAsync(db, thread.Id, sender, id, text, ct);
        var view = await MessageViewAsync(db, chat, people, message, me, ct);
        return created ? TypedResults.Created($"/api/chat/threads/{thread.Id:D}/messages", view) : TypedResults.Ok(view);
    }

    private static async Task<IResult> MarkReadAsync(
        Guid threadId, MarkChatRead body, RequestTenantContext request, PlatformDbContext db, IPermissionService permissions, ChatService chat,
        CancellationToken ct)
    {
        var me = request.UserId!.Value;
        if (await chat.FindReadableAsync(db, threadId, me, await HasSupportAsync(permissions, me, ct), ct) is not { } thread)
            return ThreadNotFound();
        if (body.Seq is < 0)
            return Invalid(new Dictionary<string, string>(StringComparer.Ordinal) { ["seq"] = "Must be a sequence of 0 or more, or empty for the newest." });
        await chat.MarkReadAsync(db, thread, me, body.Seq, ct);
        return TypedResults.NoContent();
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<bool> HasSupportAsync(IPermissionService permissions, Guid userId, CancellationToken ct) =>
        (await permissions.GetAsync(userId, ct)).HasAnywhere(ChatService.SupportPermission);

    /// <summary>Whether the other member of a direct thread can still receive messages (Active). Run again as a deadlock victim.</summary>
    private static Task<bool> OtherMemberActiveAsync(PlatformDbContext db, ChatService chat, Guid threadId, Guid me, CancellationToken ct) =>
        chat.ReadAsync(db, threadId, "other-member", c =>
            (from member in db.Set<ChatThreadMember>().AsNoTracking()
             join user in db.Set<User>().AsNoTracking() on member.UserId equals user.Id
             where member.ThreadId == threadId && member.UserId != me
             select user.Status).AnyAsync(s => s == UserStatus.Active, c), ct);

    private static async Task<ChatThreadView> ViewAsync(PlatformDbContext db, ChatService chat, ChatThread thread, Guid me, CancellationToken ct) =>
        new(thread.Id, thread.Kind.ToString(), thread.LastSeq, await chat.LastReadSeqAsync(db, thread.Id, me, ct));

    private static ChatMessageView View(ChatMessageRow row, Guid me) => row.SenderKind == ChatSenderKind.User
        ? new ChatMessageView(row.Seq, row.SenderName ?? "", row.SenderUserId, row.SenderUserId == me, row.Body, row.SentAt)
        : new ChatMessageView(row.Seq, SupportName, null, false, row.Body, row.SentAt);

    /// <summary>The caller's own message (a send or its replay), named with the caller's display name (read again as a deadlock victim).</summary>
    private static async Task<ChatMessageView> MessageViewAsync(
        PlatformDbContext db, ChatService chat, PeopleDirectory people, ChatMessage message, Guid me, CancellationToken ct)
    {
        var name = await SenderNameAsync(db, chat, people, message.ThreadId, me, ct);
        return View(new ChatMessageRow(message.Seq, message.SenderKind, message.SenderUserId, null, name, message.Body, message.SentAt), me);
    }

    /// <summary>The caller's name through the people directory (cached on the request's context); run again as a deadlock victim.</summary>
    private static Task<string?> SenderNameAsync(PlatformDbContext db, ChatService chat, PeopleDirectory people, Guid threadId, Guid me, CancellationToken ct) =>
        chat.ReadAsync(db, threadId, "sender-name", c => people.NameOfAsync(db, me, c), ct);

    private static IResult Invalid(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
            "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });

    private static IResult ThreadNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The conversation was not found.");

    private static IResult UserNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The user was not found.");

    private static IResult UserDisabled() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "This colleague can no longer receive messages.", null,
            new Dictionary<string, object?> { ["reasonCode"] = UserDisabledReason });
}

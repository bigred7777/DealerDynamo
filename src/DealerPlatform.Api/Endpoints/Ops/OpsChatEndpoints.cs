using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Chat;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Api.Endpoints.Chat;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// Chat plan Task 4: the staff side of each dealership's support conversation (design C1, C3, C7, C14, C16; 5.2, 6.4). Same conventions as
/// <see cref="OpsEndpoints"/>: a full operator session, the platform login (dp_platform) on a connection of its own, and the "view as"
/// header refused (403, <see cref="OpsSettingsEndpoints.OperatorGroup"/>).
/// <list type="bullet">
/// <item><c>GET /ops/chat/inbox</c>: every dealership with at least one support message (<c>chat.usp_ListSupportInbox</c>, on a connection
/// with NO tenant pinned, joined in the same batch to <c>platform.Tenant</c>). Waiting rows first, longest wait first, then the rest newest
/// first. A Closed dealer is listed with its status but never waiting (nobody can answer it): <c>waitingSince</c> null, not counted.</item>
/// <item><c>GET /ops/tenants/{id}/chat/messages?before=&amp;after=&amp;take=</c>: a page of that dealership's support conversation, read as
/// the dealership (RLS, tenant pinned). The thread is found only as the support thread (<see cref="ChatService.FindSupportAsync"/>); no
/// route or parameter names a thread, so no direct conversation is reachable. Dealership messages carry the user's name; staff messages
/// the staff member's sign-in address (<see cref="AdminEndpoints.StaffActor"/> once the account is gone) and whether it is the caller's.
/// Reading marks nothing. Unknown dealer: 404; no conversation yet: an empty page.</item>
/// <item><c>POST /ops/tenants/{id}/chat/messages</c>: reply, or start the conversation. Unknown dealer 404, invalid body 400, Closed dealer 409
/// <c>tenant-closed</c>, a stored client message id 200 with the stored message (not counted), more than
/// <see cref="ChatRateLimit.Limit"/> a minute per staff account 429; then 201. Sent through <see cref="ChatService.PostAsync(PlatformDbContext, Guid, ChatSender, Guid, string, Func{PlatformDbContext, ChatMessage, CancellationToken, Task}?, CancellationToken)"/>
/// as <see cref="ChatSender.Staff"/> of the signed-in operator (never from request data), with the <c>Ops:ChatMessage</c> audit row
/// (operator, thread, sequence: never the text) in the same transaction.</item>
/// </list>
/// Message text and staff addresses are never logged.
/// </summary>
public static partial class OpsChatEndpoints
{
    /// <summary>The inbox: <see cref="Waiting"/> counts the rows with <c>WaitingSince</c>.</summary>
    public sealed record OpsChatInbox(int Waiting, IReadOnlyList<OpsChatInboxRow> Items);

    /// <summary>A dealership with a support conversation. <c>WaitingSince</c>: its unanswered message's time, null when answered or Closed.</summary>
    public sealed record OpsChatInboxRow(Guid TenantId, string Name, string Status, DateTime LastMessageAt, DateTime? WaitingSince);

    /// <summary>A page ascending by sequence; <c>Closed</c>: the dealer is Closed, so the conversation is read only.</summary>
    public sealed record OpsChatMessagePage(IReadOnlyList<OpsChatMessageView> Items, bool HasEarlier, long LastSeq, bool Closed);

    /// <summary>
    /// A message as staff see it. <c>SenderKind</c> <c>User</c>: <c>Sender</c> is the dealership user's name. <c>Staff</c>: the staff
    /// member's sign-in address, or "DealerDynamo staff" when the account no longer exists; <c>Mine</c> when it is the caller's.
    /// </summary>
    public sealed record OpsChatMessageView(long Seq, string SenderKind, string Sender, bool Mine, string Body, DateTime SentAt);

    /// <summary>The same body as a dealership user's send: a client message id (the same one when sending again) and the text.</summary>
    public sealed record OpsSendChatMessage(Guid? ClientMessageId, string? Body);

    /// <summary>The waiting rows first by wait, then the rest newest first; a Closed dealer is never waiting.</summary>
    private const string InboxSql = """
        CREATE TABLE #inbox (TenantId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY, LastMessageAt DATETIME2(3) NOT NULL, WaitingSince DATETIME2(3) NULL);
        INSERT #inbox (TenantId, LastMessageAt, WaitingSince) EXEC chat.usp_ListSupportInbox;
        SELECT i.TenantId, t.Name, t.Status, i.LastMessageAt, w.WaitingSince
        FROM #inbox AS i
        JOIN platform.Tenant AS t ON t.Id = i.TenantId
        CROSS APPLY (SELECT CASE WHEN t.Status <> N'Closed' THEN i.WaitingSince END AS WaitingSince) AS w
        ORDER BY CASE WHEN w.WaitingSince IS NULL THEN 1 ELSE 0 END, w.WaitingSince, i.LastMessageAt DESC, i.TenantId;
        DROP TABLE #inbox;
        """;

    public static IEndpointRouteBuilder MapOpsChatEndpoints(this IEndpointRouteBuilder app)
    {
        var inbox = OpsSettingsEndpoints.OperatorGroup(app, "/ops/chat", "Dealer chat");
        inbox.MapGet("/inbox", InboxAsync).WithName("opsListChatInbox").Produces<OpsChatInbox>();

        var chat = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/chat", "Dealer chat");
        chat.MapGet("/messages", ListAsync).WithName("opsListChatMessages").Produces<OpsChatMessagePage>();
        chat.MapPost("/messages", SendAsync).WithName("opsSendChatMessage")
            .Produces<OpsChatMessageView>(StatusCodes.Status201Created).Produces<OpsChatMessageView>();
        return app;
    }

    private static async Task<IResult> InboxAsync(HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, CancellationToken ct)
    {
        var rows = new List<OpsChatInboxRow>();
        // No tenant in SESSION_CONTEXT: the inbox procedure is dp_platform's, and platform.Tenant's filter shows dp_platform every tenant.
        await using (var connection = await OpsEndpoints.OpenAsync(connections, null, OpsEndpoints.Subject(context), request, ct))
        await using (var command = new SqlCommand(InboxSql, connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                rows.Add(new OpsChatInboxRow(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), Utc(reader.GetDateTime(3)),
                    reader.IsDBNull(4) ? null : Utc(reader.GetDateTime(4))));
        }
        return TypedResults.Ok(new OpsChatInbox(rows.Count(r => r.WaitingSince is not null), rows));
    }

    private static async Task<IResult> ListAsync(
        Guid tenantId, long? before, long? after, int? take, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ChatService chat, UserManager<IdentityAccount> accounts, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (await StatusAsync(db, tenantId, ct) is not { } status)
            return OpsSettingsEndpoints.TenantNotFound();

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var size = take ?? ChatEndpoints.DefaultTake;
        if (size is < 1 or > ChatEndpoints.MaxTake)
            errors["take"] = $"Must be between 1 and {ChatEndpoints.MaxTake}.";
        if (before is not null && after is not null)
            errors["before"] = "Use before or after, not both.";
        else if (before is < 1)
            errors["before"] = "Must be a sequence of 1 or more.";
        else if (after is < 0)
            errors["after"] = "Must be a sequence of 0 or more.";
        if (errors.Count > 0)
            return Invalid(errors);

        var closed = status == TenantStatus.Closed;
        if (await chat.FindSupportAsync(db, ct) is not { } thread)
            return TypedResults.Ok(new OpsChatMessagePage([], false, 0, closed));
        var page = await chat.ListAsync(db, thread.Id, null, before, after, size, ct);
        var addresses = await AddressesAsync(accounts, page.Items.Select(r => r.StaffSubject), ct);
        return TypedResults.Ok(new OpsChatMessagePage([.. page.Items.Select(r => View(r, subject, addresses))], page.HasEarlier, page.LastSeq, closed));
    }

    private static async Task<IResult> SendAsync(
        Guid tenantId, OpsSendChatMessage body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, ChatService chat,
        ChatRateLimit limit, UserManager<IdentityAccount> accounts, ILoggerFactory loggers, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        // The audit row names the operator in its OperatorSubject column too (on /ops the request carries no operator of its own).
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, new OperatorAudit(request.IpAddress, subject));
        if (await StatusAsync(db, tenantId, ct) is not { } status)
            return OpsSettingsEndpoints.TenantNotFound();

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
        if (status == TenantStatus.Closed)
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.TenantClosed, "The tenant is closed.",
                "A closed dealership can only be viewed, never changed.");

        // The only place a staff sender is made: from the signed-in operator, never from the request.
        var sender = ChatSender.Staff(subject);
        var id = body.ClientMessageId!.Value;
        var existing = await chat.FindSupportAsync(db, ct);
        if (existing is not null && await chat.FindStoredAsync(db, existing.Id, sender, id, ct) is { } replayed)
            return TypedResults.Ok(await OwnViewAsync(accounts, replayed, subject, ct));
        if (await limit.HitStaffAsync(subject, ct) is { Allowed: false } refused)
            return ChatRateLimit.Refused(context, refused.RetryAfter);

        var thread = existing ?? await chat.OpenSupportAsync(db, null, ct);
        var (message, created) = await chat.PostAsync(db, thread.Id, sender, id, text, (tx, stored, c) => AuditAsync(tx, stored, subject, c), ct);
        var view = await OwnViewAsync(accounts, message, subject, ct);
        if (!created)
            return TypedResults.Ok(view);
        LogSent(loggers.CreateLogger(typeof(OpsChatEndpoints).FullName!), subject, tenantId, message.Seq);
        return TypedResults.Created($"/ops/tenants/{tenantId:D}/chat/messages", view);
    }

    // ---------------------------------------------------------------- helpers

    private static Task<TenantStatus?> StatusAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct) =>
        db.Set<Tenant>().Where(t => t.Id == tenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct);

    /// <summary>The <c>Ops:ChatMessage</c> row, inside the send's transaction: who, which thread, which sequence. Never the text.</summary>
    private static async Task AuditAsync(PlatformDbContext db, ChatMessage message, string subject, CancellationToken ct)
    {
        using (db.BeginAuditActor(new AuditActor(OperatorTier, null)))
            await db.AuditActionAsync(nameof(ChatMessage), message.Id, AuditSettings.OpsPrefix + "ChatMessage",
                JsonSerializer.Serialize(new { Operator = subject, message.ThreadId, message.Seq }, AuditSettings.Json), ct);
    }

    private const string OperatorTier = "Operator";

    /// <summary>
    /// The sign-in addresses of the staff subjects, in one read through the identity login (the addresses are protected at rest; Identity's
    /// converters decrypt them). A subject that is not an account id, or an account that no longer exists, is absent.
    /// </summary>
    private static async Task<Dictionary<Guid, string>> AddressesAsync(UserManager<IdentityAccount> accounts, IEnumerable<string?> subjects, CancellationToken ct)
    {
        var ids = subjects.Select(s => Guid.TryParse(s, out var id) ? id : (Guid?)null).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
            return [];
        var rows = await accounts.Users.AsNoTracking().Where(a => ids.Contains(a.Id)).Select(a => new { a.Id, a.Email }).ToListAsync(ct);
        return rows.Where(r => !string.IsNullOrEmpty(r.Email)).ToDictionary(r => r.Id, r => r.Email!);
    }

    private static string Address(string? subject, Dictionary<Guid, string> addresses) =>
        Guid.TryParse(subject, out var id) && addresses.TryGetValue(id, out var email) ? email : AdminEndpoints.StaffActor;

    private static OpsChatMessageView View(ChatMessageRow row, string me, Dictionary<Guid, string> addresses) => row.SenderKind == ChatSenderKind.Staff
        ? new(row.Seq, nameof(ChatSenderKind.Staff), Address(row.StaffSubject, addresses), string.Equals(row.StaffSubject, me, StringComparison.Ordinal),
            row.Body, row.SentAt)
        : new(row.Seq, nameof(ChatSenderKind.User), row.SenderName ?? "", false, row.Body, row.SentAt);

    /// <summary>The caller's own message (a send or its replay).</summary>
    private static async Task<OpsChatMessageView> OwnViewAsync(UserManager<IdentityAccount> accounts, ChatMessage message, string me, CancellationToken ct) =>
        View(new ChatMessageRow(message.Seq, message.SenderKind, null, message.StaffSubject, null, message.Body, Utc(message.SentAt)), me,
            await AddressesAsync(accounts, [message.StaffSubject], ct));

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static IResult Invalid(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
            "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });

    /// <summary>The request's IP plus the operator, so audit rows of this context name the operator in their <c>OperatorSubject</c> column.</summary>
    internal sealed record OperatorAudit(string? IpAddress, string? OperatorSubject) : IRequestInfo;

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} sent support message {Seq} to tenant {TenantId}")]
    private static partial void LogSent(ILogger logger, string operatorId, Guid tenantId, long seq);
}

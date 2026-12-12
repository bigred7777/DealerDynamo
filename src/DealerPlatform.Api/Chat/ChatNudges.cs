using DealerPlatform.Api.Realtime;
using DealerPlatform.Data.Chat;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Api.Chat;

/// <summary>
/// Chat plan: the live "something changed" signals. A nudge carries identifiers and counters only, never message text or a staff member's
/// identity (C10). Called after the change has committed; a failed nudge is logged and dropped, never failing the change: a client catches
/// up on its next read (reconnect, focus, next send).
/// </summary>
public interface IChatNudges
{
    /// <summary>Message <paramref name="seq"/> was stored in <paramref name="thread"/> of <paramref name="tenantId"/>.</summary>
    Task MessagePostedAsync(Guid tenantId, ChatThread thread, long seq, bool fromStaff, CancellationToken ct);

    /// <summary>The status (Online, Away, Offline) of <paramref name="userId"/> of <paramref name="tenantId"/> changed.</summary>
    Task PresenceChangedAsync(Guid tenantId, Guid userId, CancellationToken ct);
}

/// <summary>The <c>message</c> nudge on the dealership hub: message <paramref name="Seq"/> of thread <paramref name="ThreadId"/> was stored.</summary>
public sealed record ChatMessageNudge(Guid ThreadId, long Seq);

/// <summary>The <c>presence</c> nudge on the dealership hub: the status of user <paramref name="UserId"/> changed.</summary>
public sealed record ChatPresenceNudge(Guid UserId);

/// <summary>The <c>support</c> nudge on the staff hub: message <paramref name="Seq"/> of dealership <paramref name="TenantId"/>'s support conversation was stored.</summary>
public sealed record ChatSupportNudge(Guid TenantId, long Seq);

/// <summary>
/// Chat plan Task 5: the nudges, sent by the API itself through the hubs' contexts (the Redis backplane reaches every API instance's
/// connections), as <c>chat(type, payload)</c>:
/// <list type="bullet">
/// <item>a direct message: <c>message</c> <see cref="ChatMessageNudge"/> to <see cref="NotificationsHub.UserGroup"/> of each of the two
/// members, read from the thread's <see cref="ChatThread.DirectKey"/> (no query; the key is the pair, checked by the database);</item>
/// <item>a support message, whoever sent it: <c>message</c> to <see cref="NotificationsHub.SupportGroup"/>, and <c>support</c>
/// <see cref="ChatSupportNudge"/> to <see cref="StaffHub.StaffGroup"/> (every staff inbox and open conversation);</item>
/// <item>a status change: <c>presence</c> <see cref="ChatPresenceNudge"/> to <see cref="NotificationsHub.TenantGroup"/>.</item>
/// </list>
/// The sends of one call start together and are awaited, so a send that returns has published its nudges, but never longer than
/// <see cref="SendBound"/> (on the injected clock): a Redis outage adds at most that to a send. The request's cancellation is not passed on:
/// a sender who goes away after the commit does not take the other members' nudge with them. A timeout does not cancel a publish that is
/// still under way. Never throws: each failed target is logged (the thread and the dealership, or the dealership alone for a status
/// change, and the error type; never text, names or addresses) and dropped.
/// </summary>
public sealed partial class ChatNudges(
    IHubContext<NotificationsHub> dealers, IHubContext<StaffHub> staff, TimeProvider time, ILogger<ChatNudges> logger) : IChatNudges
{
    public const string MessageType = "message";
    public const string PresenceType = "presence";
    public const string SupportType = "support";

    /// <summary>The longest a call waits for its sends.</summary>
    public static readonly TimeSpan SendBound = TimeSpan.FromSeconds(1);

    public async Task MessagePostedAsync(Guid tenantId, ChatThread thread, long seq, bool fromStaff, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var message = new ChatMessageNudge(thread.Id, seq);
        if (thread.Kind == ChatThreadKind.Support)
        {
            await Task.WhenAll(
                SendAsync("support", thread.Id, tenantId, () => dealers.Clients.Group(NotificationsHub.SupportGroup(tenantId))
                    .SendAsync(NotificationsHub.ChatMethod, MessageType, message, CancellationToken.None)),
                SendAsync("staff", thread.Id, tenantId, () => staff.Clients.Group(StaffHub.StaffGroup)
                    .SendAsync(StaffHub.ChatMethod, SupportType, new ChatSupportNudge(tenantId, seq), CancellationToken.None)));
            return;
        }

        if (!TryMembers(thread.DirectKey, out var first, out var second))
        {
            LogNoMembers(logger, thread.Id, tenantId);
            return;
        }
        await SendAsync("direct", thread.Id, tenantId, () => dealers.Clients.Groups([NotificationsHub.UserGroup(first), NotificationsHub.UserGroup(second)])
            .SendAsync(NotificationsHub.ChatMethod, MessageType, message, CancellationToken.None));
    }

    public Task PresenceChangedAsync(Guid tenantId, Guid userId, CancellationToken ct) =>
        SendAsync("presence", null, tenantId, () => dealers.Clients.Group(NotificationsHub.TenantGroup(tenantId))
            .SendAsync(NotificationsHub.ChatMethod, PresenceType, new ChatPresenceNudge(userId), CancellationToken.None));

    /// <summary>The two users of a direct thread, from its key (two "D" format ids joined by a colon).</summary>
    internal static bool TryMembers(string? directKey, out Guid first, out Guid second)
    {
        first = second = Guid.Empty;
        return directKey is { Length: ChatThread.DirectKeyLength } key && key[36] == ':'
            && Guid.TryParseExact(key.AsSpan(0, 36), "D", out first) && Guid.TryParseExact(key.AsSpan(37), "D", out second);
    }

    /// <summary>Runs one send within <see cref="SendBound"/>; logs and swallows its failure.</summary>
    private async Task SendAsync(string target, Guid? threadId, Guid tenantId, Func<Task> send)
    {
        try
        {
            await Observed(send).WaitAsync(SendBound, time, CancellationToken.None);
        }
#pragma warning disable CA1031 // A failed nudge must never fail the change: the client catches up on its next read.
        catch (Exception e)
#pragma warning restore CA1031
        {
            if (threadId is { } thread)
                LogFailed(logger, target, thread, tenantId, e.GetType().Name);
            else
                LogPresenceFailed(logger, target, tenantId, e.GetType().Name);
        }
    }

    /// <summary>The send's task, its fault observed even when nobody waits for it any more (a timed-out send that fails later).</summary>
    private static Task Observed(Func<Task> send)
    {
        Task task;
        try
        {
            task = send();
        }
#pragma warning disable CA1031 // Turned into a faulted task, logged by the caller.
        catch (Exception e)
#pragma warning restore CA1031
        {
            return Task.FromException(e);
        }
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat nudge ({Target}) for thread {ThreadId} of tenant {TenantId} failed ({ErrorType}); dropped")]
    private static partial void LogFailed(ILogger logger, string target, Guid threadId, Guid tenantId, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat nudge ({Target}) for tenant {TenantId} failed ({ErrorType}); dropped")]
    private static partial void LogPresenceFailed(ILogger logger, string target, Guid tenantId, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Chat nudge for thread {ThreadId} of tenant {TenantId}: the direct thread's members cannot be read from its key; dropped")]
    private static partial void LogNoMembers(ILogger logger, Guid threadId, Guid tenantId);
}

public static class ChatServiceCollectionExtensions
{
    /// <summary>
    /// The chat services: <see cref="ChatService"/>, <see cref="ChatRateLimit"/>, <see cref="ChatPresence"/>, <see cref="ChatSignOut"/> and (unless already registered)
    /// <see cref="IChatNudges"/> as <see cref="ChatNudges"/> (needs the API's SignalR, <see cref="RealtimeSetup.AddPlatformRealtime"/>).
    /// </summary>
    public static IServiceCollection AddChat(this IServiceCollection services)
    {
        services.AddSingleton<ChatService>();
        services.AddSingleton<ChatRateLimit>();
        services.AddSingleton<ChatPresence>();
        services.AddSingleton(sp => new ChatSignOut(
            sp.GetRequiredService<Auth.IdentityResolver>().ResolveAsync, sp.GetRequiredService<ChatPresence>(), sp.GetRequiredService<IChatNudges>(),
            sp.GetRequiredService<ILoggerFactory>(), ChatSignOut.DefaultTimeout));
        services.TryAddSingleton<IChatNudges, ChatNudges>();
        return services;
    }
}

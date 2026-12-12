using DealerPlatform.Data.Chat;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Api.Chat;

/// <summary>
/// Chat plan: the live "something changed" signals. A nudge carries identifiers and counters only, never message text or a staff member's
/// identity (C10). Called after the change has committed; a failed nudge is logged by the caller and dropped, never failing the change: a
/// client catches up on its next read (reconnect, focus, next send).
/// </summary>
public interface IChatNudges
{
    /// <summary>Message <paramref name="seq"/> was stored in <paramref name="thread"/> of <paramref name="tenantId"/>.</summary>
    Task MessagePostedAsync(Guid tenantId, ChatThread thread, long seq, bool fromStaff, CancellationToken ct);

    /// <summary>The status (Online, Away, Offline) of <paramref name="userId"/> of <paramref name="tenantId"/> changed.</summary>
    Task PresenceChangedAsync(Guid tenantId, Guid userId, CancellationToken ct);
}

/// <summary>Task 2's placeholder: nudges nobody. Task 5 replaces the registration with the realtime implementation.</summary>
public sealed class NoChatNudges : IChatNudges
{
    public Task MessagePostedAsync(Guid tenantId, ChatThread thread, long seq, bool fromStaff, CancellationToken ct) => Task.CompletedTask;

    public Task PresenceChangedAsync(Guid tenantId, Guid userId, CancellationToken ct) => Task.CompletedTask;
}

public static class ChatServiceCollectionExtensions
{
    /// <summary>
    /// The chat services: <see cref="ChatService"/>, <see cref="ChatRateLimit"/>, <see cref="ChatPresence"/>, <see cref="ChatSignOut"/> and (unless already registered)
    /// <see cref="IChatNudges"/>.
    /// </summary>
    public static IServiceCollection AddChat(this IServiceCollection services)
    {
        services.AddSingleton<ChatService>();
        services.AddSingleton<ChatRateLimit>();
        services.AddSingleton<ChatPresence>();
        services.AddSingleton(sp => new ChatSignOut(
            sp.GetRequiredService<Auth.IdentityResolver>().ResolveAsync, sp.GetRequiredService<ChatPresence>(), sp.GetRequiredService<IChatNudges>(),
            sp.GetRequiredService<ILoggerFactory>(), ChatSignOut.DefaultTimeout));
        services.TryAddSingleton<IChatNudges, NoChatNudges>();
        return services;
    }
}

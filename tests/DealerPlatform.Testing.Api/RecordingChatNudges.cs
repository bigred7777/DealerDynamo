using System.Collections.Concurrent;
using DealerPlatform.Api.Chat;
using DealerPlatform.Data.Chat;

namespace DealerPlatform.Testing.Api;

/// <summary>One recorded nudge: what was nudged, and whether the message's transaction had committed when it was sent.</summary>
public sealed record RecordedChatNudge(string Kind, Guid TenantId, Guid? ThreadId, long? Seq, bool? FromStaff, Guid? UserId, bool Committed);

/// <summary>
/// Chat plan Task 2: an <see cref="IChatNudges"/> that records every call (register it through <see cref="ApiFactory.ConfigureServices"/>).
/// For a message nudge it also records whether the message row was already visible to another connection (<see cref="Committed"/>),
/// through <see cref="IsCommitted"/>, so a test can tell a nudge sent after the commit from one sent inside the transaction.
/// </summary>
public sealed class RecordingChatNudges : IChatNudges
{
    private readonly ConcurrentQueue<RecordedChatNudge> _entries = new();

    /// <summary>Asked for each message nudge: (tenant, thread, seq) → is the message committed? Unset: recorded as false.</summary>
    public Func<Guid, Guid, long, Task<bool>>? IsCommitted { get; set; }

    /// <summary>Thrown by every call when set (a failed nudge must never fail the send).</summary>
    public Exception? Throw { get; set; }

    public IReadOnlyList<RecordedChatNudge> Entries => [.. _entries];

    public IReadOnlyList<RecordedChatNudge> Messages(Guid threadId) =>
        [.. _entries.Where(e => e.Kind == "message" && e.ThreadId == threadId)];

    public async Task MessagePostedAsync(Guid tenantId, ChatThread thread, long seq, bool fromStaff, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var committed = IsCommitted is { } check && await check(tenantId, thread.Id, seq);
        _entries.Enqueue(new RecordedChatNudge("message", tenantId, thread.Id, seq, fromStaff, null, committed));
        if (Throw is { } e)
            throw e;
    }

    public Task PresenceChangedAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        _entries.Enqueue(new RecordedChatNudge("presence", tenantId, null, null, null, userId, true));
        return Throw is { } e ? Task.FromException(e) : Task.CompletedTask;
    }
}

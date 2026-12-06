using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The one live conversation per (customer, channel, rooftop) (Task 12, R35; unique index <c>UX_Conversation_Customer_Channel_Rooftop</c>).
/// </summary>
public static class Conversations
{
    /// <summary>
    /// The id of the live conversation for (<paramref name="customerId"/>, <paramref name="channel"/>, <paramref name="rooftopId"/>),
    /// inserting it when there is none. Concurrency: the insert is one statement guarded by the unique index; a concurrent
    /// first message that inserted the same key first (the insert waits on its key lock until it commits) makes this insert a 2601/2627,
    /// which is absorbed inside the batch (statement-level, the caller's transaction survives: XACT_ABORT is off), and both callers then
    /// read the same row. Written immediately on the caller's connection and transaction (when there is one); with no transaction the
    /// insert commits at once, which at worst leaves an empty thread behind a failed send.
    /// </summary>
    public static async Task<Guid> GetOrCreateAsync(
        PlatformDbContext db, Guid customerId, ContactChannel channel, Guid rooftopId, string? subject, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var existing = await Find(db, customerId, channel, rooftopId).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);
        if (existing is { } id)
            return id;

        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A conversation needs a tenant context.");
        var actor = db.Tenant.UserId;
        var channelText = channel.ToString();
        var cappedSubject = subject is { Length: > 200 } ? subject[..200] : subject;
        await db.Database.ExecuteSqlAsync($"""
            IF NOT EXISTS (SELECT 1 FROM crm.Conversation WHERE TenantId = {tenantId} AND CustomerId = {customerId} AND Channel = {channelText}
                           AND RooftopId = {rooftopId} AND IsDeleted = 0)
            BEGIN
            BEGIN TRY
                INSERT crm.Conversation (Id, TenantId, CustomerId, Channel, Subject, RooftopId, LastMessageAt, IsDeleted, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({Guid.NewGuid()}, {tenantId}, {customerId}, {channelText}, {cappedSubject}, {rooftopId}, NULL, 0, {now}, {now}, {actor}, {actor});
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
            END CATCH
            END
            """, ct);
        return await Find(db, customerId, channel, rooftopId).Select(c => c.Id).FirstAsync(ct);
    }

    /// <summary>
    /// Moves the conversation's <c>LastMessageAt</c> forward to <paramref name="at"/> (never back), as one set-based UPDATE written
    /// immediately: concurrent messages on one thread never fail each other's optimistic concurrency check (a tracked update would carry
    /// the RowVersion), and the latest instant wins whatever the commit order.
    /// </summary>
    public static Task<int> TouchAsync(PlatformDbContext db, Guid conversationId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var actor = db.Tenant.UserId;
        return db.Set<Conversation>()
            .Where(c => c.Id == conversationId && (c.LastMessageAt == null || c.LastMessageAt < at))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.LastMessageAt, at).SetProperty(c => c.UpdatedAt, at).SetProperty(c => c.UpdatedBy, actor), ct);
    }

    private static IQueryable<Conversation> Find(PlatformDbContext db, Guid customerId, ContactChannel channel, Guid rooftopId) =>
        db.Set<Conversation>().AsNoTracking().Where(c => c.CustomerId == customerId && c.Channel == channel && c.RooftopId == rooftopId);
}

using DealerPlatform.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Intake;

/// <summary>
/// The unit of work of lead intake and processing: one short transaction on the caller's <see cref="PlatformDbContext"/> (READ
/// COMMITTED, never SNAPSHOT: <see cref="LeadRouter"/> relies on its UPDLOCKs), retried when SQL Server picks it as a deadlock victim.
/// <para>
/// Lead processing locks in a fixed order (raw payload row, lead source, the customer's contact points sorted by value, the customer
/// row, routing rules by priority), but the rule order comes from a candidate snapshot and a passed-over rule keeps its U lock until
/// commit, so a deadlock (1205) is still possible under load. The victim's transaction is already rolled back by the server; the work
/// is repeated from scratch with a cleared change tracker.
/// </para>
/// <list type="bullet">
/// <item><b>No ambient transaction</b> (the context has none): begins one, runs <c>work</c>, saves, commits. On 1205 it rolls back,
/// clears the change tracker and runs again, at most <see cref="MaxDeadlockRetries"/> more times, after a short jittered pause;
/// after that the 1205 propagates.</item>
/// <item><b>Ambient transaction</b> (a consumer's message transaction, a job's, or an endpoint that also stored the raw payload): runs
/// <c>work</c> and saves inside it, once. A deadlock there has rolled back the CALLER's whole transaction (for a consumer, its inbox
/// row too), which this method cannot redo, so the 1205 propagates for the owner to retry: <c>ConsumerHost</c> classifies 1205 as
/// transient and redelivers the message through its first retry queue without consuming a retry; an endpoint can wrap its whole unit in
/// <see cref="RunAsync{T}"/> instead.</item>
/// </list>
/// Keep external I/O (HTTP, Redis, settings that may miss the cache) out of <c>work</c>: every lock taken is held until commit.
/// </summary>
public static class LeadTransaction
{
    /// <summary>How many times a deadlock victim is run again (so at most 1 + this attempts).</summary>
    public const int MaxDeadlockRetries = 3;

    /// <summary>Runs <paramref name="work"/> as described on <see cref="LeadTransaction"/>.</summary>
    public static async Task<T> RunAsync<T>(PlatformDbContext db, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(work);

        if (db.Database.CurrentTransaction is not null)
        {
            var joined = await work(ct);
            await db.SaveChangesAsync(ct);
            return joined;
        }

        for (var attempt = 0; ; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var result = await work(ct);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return result;
            }
            catch (Exception ex) when (IsDeadlock(ex) && attempt < MaxDeadlockRetries)
            {
                await RollBackQuietlyAsync(tx);
                db.ChangeTracker.Clear();
                await Task.Delay(Backoff(attempt), ct);
            }
            catch
            {
                await RollBackQuietlyAsync(tx);
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    /// <summary>SQL Server error 1205 (chosen as deadlock victim), directly or wrapped (EF's <c>DbUpdateException</c>).</summary>
    public static bool IsDeadlock(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SqlException { Number: 1205 })
                return true;
        }

        return false;
    }

    /// <summary>25-75 ms, then 50-150 ms, then 100-300 ms: enough for the winner to commit, short enough to keep intake latency low.</summary>
    private static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds((25 << attempt) * (1 + Random.Shared.NextDouble() * 2));

    private static async Task RollBackQuietlyAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            // A deadlock victim's transaction is already rolled back by the server; nothing left to undo.
        }
    }
}

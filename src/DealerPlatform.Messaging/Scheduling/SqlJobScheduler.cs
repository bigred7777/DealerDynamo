using System.Data;
using DealerPlatform.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Messaging.Scheduling;

/// <summary>
/// <see cref="IJobScheduler"/> over <c>platform.usp_ScheduleJob</c> / <c>usp_CancelJob</c> (EXECUTE for dp_app; the tenant comes from
/// SESSION_CONTEXT, never a parameter). The commands go through <see cref="PlatformDbContext.Database"/>, i.e. on
/// <c>db.Database.GetDbConnection()</c> enlisted in <c>db.Database.CurrentTransaction</c>; EF opens the connection if needed, so the
/// tenant interceptor sets SESSION_CONTEXT exactly as for any other command of this context.
/// </summary>
public sealed class SqlJobScheduler(PlatformDbContext db) : IJobScheduler
{
    /// <summary>Maximum length of a job kind (platform.ScheduledJob.Kind).</summary>
    public const int MaxKindLength = 64;

    public Task ScheduleAsync(string kind, Guid refId, DateTime dueAtUtc, CancellationToken ct)
    {
        ValidateKind(kind);
        if (dueAtUtc.Kind == DateTimeKind.Local)
            throw new ArgumentException("The due time must be UTC.", nameof(dueAtUtc));

        return db.Database.ExecuteSqlRawAsync(
            "EXEC platform.usp_ScheduleJob @Kind = @kind, @RefId = @refId, @DueAt = @dueAt;",
            [KindParameter(kind), new SqlParameter("@refId", SqlDbType.UniqueIdentifier) { Value = refId },
             new SqlParameter("@dueAt", SqlDbType.DateTime2) { Scale = 3, Value = DateTime.SpecifyKind(dueAtUtc, DateTimeKind.Unspecified) }],
            ct);
    }

    public Task CancelAsync(string kind, Guid refId, CancellationToken ct)
    {
        ValidateKind(kind);
        return db.Database.ExecuteSqlRawAsync(
            "EXEC platform.usp_CancelJob @Kind = @kind, @RefId = @refId;",
            [KindParameter(kind), new SqlParameter("@refId", SqlDbType.UniqueIdentifier) { Value = refId }],
            ct);
    }

    private static SqlParameter KindParameter(string kind) => new("@kind", SqlDbType.NVarChar, MaxKindLength) { Value = kind };

    private static void ValidateKind(string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (kind.Length > MaxKindLength)
            throw new ArgumentException($"A job kind is at most {MaxKindLength} characters.", nameof(kind));
    }
}

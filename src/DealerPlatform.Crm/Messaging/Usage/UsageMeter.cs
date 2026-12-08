using System.Data;
using System.Data.Common;
using System.Text.Json;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Usage;

/// <summary>Which allowance threshold one <see cref="UsageMeter.AddAsync"/> crossed: none, 80%, or 100% (which wins when one add crosses both).</summary>
public enum UsageCrossing { None, Crossed80, Crossed100 }

/// <summary>
/// Meters sent units (Plan 4 Task 7, spec 7.6) into <c>crm.MessageUsage</c>, in the caller's transaction: the one that settles a send as
/// Sent (<see cref="Sending.MessageSender.MarkSentAsync"/> for messages, the outcome and reaper of system texts), so every Sent send is
/// counted exactly once and nothing else is (never a claim, a failure or an unknown outcome). Units: SMS segments, email 1.
/// <para>
/// <b>Period:</b> the calendar month in the rooftop's zone (<see cref="RooftopClock"/>; the tenant's zone for tenant-level usage), stored
/// as its first day.
/// </para>
/// <para>
/// <b>Atomicity and alerts (Review Focus 5):</b> one batch, <c>UPDATE … WITH (UPDLOCK, HOLDLOCK) … OUTPUT deleted.*, inserted.*</c>, or the
/// period's first <c>INSERT</c> (the range lock keeps a concurrent first insert out; a duplicate key is absorbed and the update rerun). The
/// same statement stamps <c>Alerted80At</c> / <c>Alerted100At</c> when the new total reaches the threshold (80% rounded up, and the
/// allowance itself) and the threshold is armed: never stamped this period, or stamped but the units before this add were below it under
/// the current allowance (user decision 2: after an allowance raise puts usage back below a threshold, crossing it again warns again and
/// re-stamps it; a dealer still at or past it after the raise is not alerted again). The OUTPUT's before and after values (units and
/// stamps) decide which sender crossed: the row lock serialises concurrent adds, so for each arming exactly one add goes from below to at
/// or past the threshold. An unlimited allowance (<see cref="AllowanceTerms.Unlimited"/>) and unreadable terms have no thresholds.
/// </para>
/// <para>
/// <b>Alert</b> per crossed threshold, in the same transaction (so it exists only if the send's settle commits): one outbox event
/// <see cref="CrmEvents.UsageThreshold"/> (the realtime layer pushes it to the tenant's browsers) and one ops note, an
/// <c>platform.AuditLog</c> row with action <see cref="ThresholdAuditAction"/> on the usage row (rooftop, channel, threshold, period).
/// Ids only; no personal data. Stateless (a singleton).
/// </para>
/// </summary>
public sealed partial class UsageMeter(ITenantSettingsCache settings, ILogger<UsageMeter> logger)
{
    /// <summary>The ops note's <c>platform.AuditLog.Action</c>.</summary>
    public const string ThresholdAuditAction = "Usage:Threshold";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The first day of the month containing <paramref name="nowUtc"/> in <paramref name="zone"/>.</summary>
    public static DateOnly PeriodStart(TimeZoneInfo zone, DateTime nowUtc)
    {
        var local = RooftopClock.ToLocal(zone, nowUtc);
        return new DateOnly(local.Year, local.Month, 1);
    }

    /// <summary>
    /// The period of <paramref name="nowUtc"/> at <paramref name="rooftopId"/> (null: the tenant's zone). Fix round 1 (M2): with no zone
    /// configured (or an unknown one), the UTC month, with a Warning (ids only): metering must never block a Sent transition.
    /// </summary>
    public async Task<DateOnly> PeriodStartAsync(Guid tenantId, Guid? rooftopId, DateTime nowUtc, CancellationToken ct)
    {
        var snapshot = await settings.GetAsync(tenantId, ct);
        TimeZoneInfo zone;
        try
        {
            zone = RooftopClock.Zone(snapshot, tenantId, rooftopId);
        }
        catch (InvalidOperationException)
        {
            LogNoZone(logger, tenantId, rooftopId);
            zone = TimeZoneInfo.Utc;
        }

        return PeriodStart(zone, nowUtc);
    }

    /// <summary>
    /// The allowance terms (<see cref="EntitlementService.AllowanceAsync"/>), or null when a stored value cannot be read (malformed), with a
    /// Warning (ids and key names only). Fix round 1 (M2): a bad entitlement never blocks a send or its Sent transition; database errors
    /// still propagate.
    /// </summary>
    internal async Task<AllowanceTerms?> TryTermsAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, ProviderChannel channel, DateTime nowUtc, CancellationToken ct)
    {
        try
        {
            return await EntitlementService.AllowanceAsync(db, tenantId, rooftopId, channel == ProviderChannel.Sms, nowUtc, ct);
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            LogUnreadableTerms(logger, tenantId, rooftopId, channel, e.GetType().Name);
            return null;
        }
    }

    /// <summary>The 80% threshold of <paramref name="allowance"/>, rounded up (at least 1).</summary>
    public static int Threshold80(int allowance) => (int)Math.Max(1, ((long)allowance * 4 + 4) / 5);

    /// <summary>The units sent this period at <paramref name="rooftopId"/> on <paramref name="channel"/> (0 when there is no row yet).</summary>
    public async Task<int> UnitsAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, ProviderChannel channel, DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var period = await PeriodStartAsync(tenantId, rooftopId, nowUtc, ct);
        return await db.Set<MessageUsage>().AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.RooftopId == rooftopId && u.Channel == channel && u.PeriodStart == period)
            .Select(u => (int?)u.Units).SingleOrDefaultAsync(ct) ?? 0;
    }

    /// <summary>
    /// Adds <paramref name="units"/> (at least 1) to this period's usage at <paramref name="rooftopId"/> (null: tenant level) on
    /// <paramref name="channel"/>, in the caller's open transaction on <paramref name="db"/> (bound to <paramref name="tenantId"/>), and
    /// raises the alert of each threshold this add crossed (see <see cref="UsageMeter"/>). The caller saves (the outbox event is a tracked
    /// row) and commits.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on <paramref name="db"/>, or it is bound to another tenant.</exception>
    public async Task<UsageCrossing> AddAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, ProviderChannel channel, int units, DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(units, 1);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context is not bound to the tenant asked for.");
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Metering usage needs the caller's open transaction (the one that settles the send).");

        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var period = await PeriodStartAsync(tenantId, rooftopId, now, ct);
        // Unreadable terms (M2): the units are still added, with no thresholds (so None).
        var terms = await TryTermsAsync(db, tenantId, rooftopId, channel, now, ct);
        int? t80 = terms is null || terms.Unlimited ? null : Threshold80(terms.Units);
        int? t100 = terms is null || terms.Unlimited ? null : terms.Units;

        var row = await UpsertAsync(db, transaction, tenantId, rooftopId, channel, period, units, t80, t100, now, ct);
        var crossed80 = Crossed(t80, row.Before, row.After, row.Alerted80Before, row.Alerted80After);
        var crossed100 = Crossed(t100, row.Before, row.After, row.Alerted100Before, row.Alerted100After);
        if (crossed80)
            await AlertAsync(db, row.Id, tenantId, rooftopId, channel, 80, period, row.After, ct);
        if (crossed100)
            await AlertAsync(db, row.Id, tenantId, rooftopId, channel, 100, period, row.After, ct);
        return crossed100 ? UsageCrossing.Crossed100 : crossed80 ? UsageCrossing.Crossed80 : UsageCrossing.None;
    }

    /// <summary>
    /// Whether this add stamped the threshold: the same condition as the statement's <c>CASE</c>, read from its OUTPUT. The add reached
    /// <paramref name="threshold"/>, and the threshold was armed before it: never stamped, or stamped but the units before this add were
    /// below it under the current allowance (re-armed by a raise, user decision 2). The row lock serialises adds, so for one arming exactly
    /// one add sees <paramref name="before"/> below and <paramref name="after"/> at or past the threshold. A timestamp comparison would not
    /// do: a re-stamp in the same millisecond keeps the value.
    /// </summary>
    private static bool Crossed(int? threshold, int before, int after, DateTime? stampBefore, DateTime? stampAfter) =>
        threshold is { } t && after >= t && stampAfter is not null && (stampBefore is null || before < t);

    private sealed record Upserted(Guid Id, int Before, int After, DateTime? Alerted80Before, DateTime? Alerted80After, DateTime? Alerted100Before, DateTime? Alerted100After);

    private static async Task<Upserted> UpsertAsync(
        PlatformDbContext db, IDbContextTransaction transaction, Guid tenantId, Guid? rooftopId, ProviderChannel channel, DateOnly period, int units,
        int? t80, int? t100, DateTime now, CancellationToken ct)
    {
        // Two texts rather than "(RooftopId = @r OR both null)", so the range lock is a seek on UX_MessageUsage_Period.
        var rooftopMatch = rooftopId is null ? "RooftopId IS NULL" : "RooftopId = @rooftop";
        var update = $"""
            UPDATE crm.MessageUsage WITH (UPDLOCK, HOLDLOCK)
            SET Units = Units + @units,
                Alerted80At = CASE WHEN @t80 IS NOT NULL AND Units + @units >= @t80 AND (Alerted80At IS NULL OR Units < @t80) THEN @now ELSE Alerted80At END,
                Alerted100At = CASE WHEN @t100 IS NOT NULL AND Units + @units >= @t100 AND (Alerted100At IS NULL OR Units < @t100) THEN @now ELSE Alerted100At END,
                UpdatedAt = @now, UpdatedBy = @user
            OUTPUT inserted.Id, deleted.Units, inserted.Units, deleted.Alerted80At, inserted.Alerted80At, deleted.Alerted100At, inserted.Alerted100At INTO @out
            WHERE TenantId = @tenant AND {rooftopMatch} AND Channel = @channel AND PeriodStart = @period;
            """;
        var sql = $"""
            SET NOCOUNT ON;
            DECLARE @out TABLE (Id uniqueidentifier, Before int, After int, A80Before datetime2(3), A80After datetime2(3), A100Before datetime2(3), A100After datetime2(3));
            {update}
            IF NOT EXISTS (SELECT 1 FROM @out)
            BEGIN
                BEGIN TRY
                    INSERT crm.MessageUsage (Id, TenantId, RooftopId, Channel, PeriodStart, Units, Alerted80At, Alerted100At, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                    OUTPUT inserted.Id, 0, inserted.Units, NULL, inserted.Alerted80At, NULL, inserted.Alerted100At INTO @out
                    VALUES (@id, @tenant, @rooftop, @channel, @period, @units,
                        CASE WHEN @t80 IS NOT NULL AND @units >= @t80 THEN @now END,
                        CASE WHEN @t100 IS NOT NULL AND @units >= @t100 THEN @now END,
                        @now, @now, @user, @user);
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
                    {update}
                END CATCH
            END
            SELECT Id, Before, After, A80Before, A80After, A100Before, A100After FROM @out;
            """;

        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = sql;
        Add(command, "@units", SqlDbType.Int, units);
        Add(command, "@t80", SqlDbType.Int, t80);
        Add(command, "@t100", SqlDbType.Int, t100);
        Add(command, "@now", SqlDbType.DateTime2, now);
        Add(command, "@user", SqlDbType.UniqueIdentifier, db.Tenant.UserId);
        Add(command, "@tenant", SqlDbType.UniqueIdentifier, tenantId);
        Add(command, "@rooftop", SqlDbType.UniqueIdentifier, rooftopId);
        Add(command, "@channel", SqlDbType.NVarChar, channel.ToString());
        Add(command, "@period", SqlDbType.Date, period.ToDateTime(TimeOnly.MinValue));
        Add(command, "@id", SqlDbType.UniqueIdentifier, Guid.NewGuid());
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("Metering usage returned no row.");
        return new Upserted(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), Nullable(reader, 3), Nullable(reader, 4), Nullable(reader, 5), Nullable(reader, 6));
    }

    private static DateTime? Nullable(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    private static void Add(DbCommand command, string name, SqlDbType type, object? value)
    {
        var parameter = new SqlParameter(name, type) { Value = value ?? DBNull.Value };
        if (type == SqlDbType.NVarChar)
            parameter.Size = 32;
        if (type == SqlDbType.DateTime2)
            parameter.Scale = 3;
        command.Parameters.Add(parameter);
    }

    private async Task AlertAsync(
        PlatformDbContext db, Guid usageId, Guid tenantId, Guid? rooftopId, ProviderChannel channel, int threshold, DateOnly period, int units,
        CancellationToken ct)
    {
        db.Outbox.Enqueue(CrmEvents.UsageThreshold, new UsageThresholdEvent(rooftopId, channel.ToString(), threshold), rooftopId);
        await db.AuditActionAsync(nameof(MessageUsage), usageId, ThresholdAuditAction,
            JsonSerializer.Serialize(new { rooftopId, channel = channel.ToString(), threshold, periodStart = period.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, Json), ct);
        LogThreshold(logger, tenantId, rooftopId, channel, threshold, period.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture), units);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId} rooftop {RooftopId} has no usable time zone setting; usage is metered in the UTC month.")]
    private static partial void LogNoZone(ILogger logger, Guid tenantId, Guid? rooftopId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId} rooftop {RooftopId}: the {Channel} allowance entitlements cannot be read ({ErrorType}); usage is counted, the allowance is not applied.")]
    private static partial void LogUnreadableTerms(ILogger logger, Guid tenantId, Guid? rooftopId, ProviderChannel channel, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId} rooftop {RooftopId}: {Channel} usage reached {Threshold}% of the allowance for period {Period} ({Units} units).")]
    private static partial void LogThreshold(ILogger logger, Guid tenantId, Guid? rooftopId, ProviderChannel channel, int threshold, string period, int units);
}

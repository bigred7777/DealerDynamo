using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// Final fix wave (F6): a webhook route key the provider already has but whose promotion failed for a reason other than SQL 50044 (a deadlock, a
/// timeout, a lost connection). The step that rotated it (<c>SmsBrand/messaging-service</c> or <c>EmailGroup/subdomain</c>) records
/// <see cref="PendingCode"/> as its LastError (a Done step keeps Done) and the staged key in its ConfigJson: its route row id, the SHA-256 of the
/// key (hex, as the route table keys it; never the key) and when it was staged. The reconciler, or the operator's next re-run before it stages a
/// new key, reads the provider's URL back and, when it carries the staged key, promotes it and clears the marker (<see cref="FinishAsync"/>).
/// </summary>
public static class WebhookPromotion
{
    /// <summary>The step's LastError while a staged key waits to be promoted.</summary>
    public const string PendingCode = "webhook-promote-pending";

    /// <summary>The LastError when the provider no longer carries the staged key (the old key stays active).</summary>
    public const string NotCarriedCode = "webhook-update-failed";

    /// <summary>The LastError when the staged key aged past the grace before it could be promoted.</summary>
    public const string ExpiredCode = "webhook-promote-failed";

    private const string IdMember = "pendingRouteId";
    private const string HashMember = "pendingRouteKeyHash";
    private const string StagedAtMember = "pendingRouteStagedAt";

    /// <summary>A staged key waiting for promotion: its route row, the hex SHA-256 of the key, and when it was staged (UTC).</summary>
    public sealed record Marker(Guid RouteId, string KeyHash, DateTime StagedAtUtc);

    /// <summary>What <see cref="FinishAsync"/> did.</summary>
    public enum Outcome
    {
        /// <summary>No marker on the step: nothing to do.</summary>
        NoMarker,

        /// <summary>The provider carries the staged key: promoted, marker cleared.</summary>
        Promoted,

        /// <summary>The provider carries another URL: marker cleared, nothing promoted.</summary>
        NotCarried,

        /// <summary>The staged key is too old to promote: marker cleared.</summary>
        Expired,

        /// <summary>The provider could not be read: the marker stays for the next try.</summary>
        Unreachable,
    }

    /// <summary>The hex SHA-256 of a route key (the route table's lookup value).</summary>
    public static string HashText(string routeKey) => Convert.ToHexString(ProviderWebhookRouteService.Hash(routeKey));

    /// <summary><paramref name="configJson"/> with the marker set; other members kept.</summary>
    public static string With(string? configJson, Guid routeId, string routeKey, DateTime stagedAtUtc)
    {
        var root = Parse(configJson);
        root[IdMember] = routeId.ToString("D");
        root[HashMember] = HashText(routeKey);
        root[StagedAtMember] = DateTime.SpecifyKind(stagedAtUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
        return root.ToJsonString();
    }

    /// <summary><paramref name="configJson"/> without the marker; other members kept. Null stays null.</summary>
    public static string? Without(string? configJson)
    {
        if (configJson is null)
            return null;
        var root = Parse(configJson);
        root.Remove(IdMember);
        root.Remove(HashMember);
        root.Remove(StagedAtMember);
        return root.ToJsonString();
    }

    /// <summary>The marker in <paramref name="configJson"/>, or null when there is none (or it is malformed).</summary>
    public static Marker? Read(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return null;
        try
        {
            using var document = JsonDocument.Parse(configJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty(IdMember, out var id) || id.ValueKind != JsonValueKind.String || !Guid.TryParse(id.GetString(), out var routeId)
                || !root.TryGetProperty(HashMember, out var hash) || hash.ValueKind != JsonValueKind.String || hash.GetString() is not { Length: 64 } keyHash
                || !root.TryGetProperty(StagedAtMember, out var at) || at.ValueKind != JsonValueKind.String
                || !DateTime.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var stagedAt))
                return null;
            return new Marker(routeId, keyHash, DateTime.SpecifyKind(stagedAt, DateTimeKind.Utc));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="url"/> carries the staged key (one of its path segments hashes to the marker's hash).</summary>
    public static bool Carries(string? url, Marker marker)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => ProviderWebhookRouteService.IsWellFormed(segment) && string.Equals(HashText(segment), marker.KeyHash, StringComparison.Ordinal));
    }

    /// <summary>
    /// Finishes a pending promotion of the step's staged key: reads the provider's URL (<paramref name="readUrl"/>: whether the provider answered,
    /// and the URL it holds); when it carries the staged key the key is promoted; the marker is cleared in the same transaction (the caller's, or
    /// one of its own). A key staged longer ago than <paramref name="grace"/> less 5 minutes is not promoted (it could not be: SQL 50044, which
    /// would doom the caller's transaction). Patch after re-review (I1): a staged key that is already active (its promotion committed though
    /// reported failed) counts as promoted; the promotion itself runs in a transaction of its own and a 50044 refusal clears the marker with
    /// <see cref="ExpiredCode"/>. The LastError becomes null (promoted), <see cref="NotCarriedCode"/> or <see cref="ExpiredCode"/>, but
    /// only while it is still <see cref="PendingCode"/>: any other error a later write recorded is kept.
    /// </summary>
    public static async Task<Outcome> FinishAsync(
        PlatformDbContext db, OnboardingService onboarding, ProviderWebhookRouteService routes, Guid tenantId, OnboardingTrack track, Guid? rooftopId,
        string step, Guid connectionId, ProviderKind provider, Func<CancellationToken, Task<(bool Reached, string? Url)>> readUrl, TimeSpan grace,
        DateTime nowUtc, string actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var row = await db.Set<MessagingOnboarding>().AsNoTracking()
            .SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step, ct);
        if (row is null)
            return Outcome.NoMarker;
        var marker = Read(row.ConfigJson);
        if (marker is null && row.LastError != PendingCode)
            return Outcome.NoMarker;

        Outcome outcome;
        string? code;
        if (marker is null)
            (outcome, code) = (Outcome.NotCarried, NotCarriedCode);
        // Patch after re-review (I1): a promotion whose commit was reported failed may have committed: the staged key is already the active
        // one. That is a finished promotion (promoting it again would be SQL 50044).
        else if (await ProviderWebhookRouteService.ActiveRouteIdAsync(db, connectionId, ct) == marker.RouteId)
            (outcome, code) = (Outcome.Promoted, null);
        else if (nowUtc - marker.StagedAtUtc >= grace - TimeSpan.FromMinutes(5))
            (outcome, code) = (Outcome.Expired, ExpiredCode);
        else
        {
            var (reached, url) = await readUrl(ct);
            if (!reached)
                return Outcome.Unreachable;
            if (!Carries(url, marker))
                (outcome, code) = (Outcome.NotCarried, NotCarriedCode);
            else if (await TryPromoteAsync(db, routes, tenantId, connectionId, provider, marker.RouteId, grace, ct))
                (outcome, code) = (Outcome.Promoted, null);
            else
                (outcome, code) = (Outcome.Expired, ExpiredCode);
        }

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await onboarding.SetStepConfigAsync(db, tenantId, track, rooftopId, step, Without, error => error == PendingCode ? code : error, actor, ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return outcome;
    }

    /// <summary>
    /// Patch after re-review (I1): promotes the staged key in a transaction of its own, so a refusal (SQL 50044, thrown under XACT_ABORT) can never
    /// doom a transaction the caller holds: on a sibling context when <paramref name="db"/> has one open (the reconciler's scheduler
    /// transaction), else in a short transaction on <paramref name="db"/> (an operator action, which holds none). False when refused (50044).
    /// A context built on an explicit connection with a transaction open cannot open a sibling: the promotion then joins that transaction
    /// (the active-key and age checks before it rule 50044 out under the provisioning lock).
    /// </summary>
    private static async Task<bool> TryPromoteAsync(
        PlatformDbContext db, ProviderWebhookRouteService routes, Guid tenantId, Guid connectionId, ProviderKind provider, Guid routeId, TimeSpan grace,
        CancellationToken ct)
    {
        PlatformDbContext? sibling = null;
        if (db.Database.CurrentTransaction is not null)
        {
            try
            {
                sibling = db.CreateSibling();
            }
            catch (InvalidOperationException)
            {
                await routes.PromoteAsync(db, tenantId, connectionId, provider, routeId, ct, grace);
                return true;
            }
        }

        var target = sibling ?? db;
        try
        {
            await using var own = await target.Database.BeginTransactionAsync(ct);
            await routes.PromoteAsync(target, tenantId, connectionId, provider, routeId, ct, grace);
            await own.CommitAsync(ct);
            return true;
        }
        catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == 50044)
        {
            return false;
        }
        finally
        {
            if (sibling is not null)
                await sibling.DisposeAsync();
        }
    }

    /// <summary>
    /// Records a pending promotion in one transaction of its own: the step <paramref name="status"/> (a Done step's caller passes Done) with
    /// <see cref="PendingCode"/>, the marker in its ConfigJson, the tenant's reconciler scheduled, and the caller's audit row (<paramref name="audit"/>,
    /// with the step row's id). The step as stored, or null when the write was refused.
    /// </summary>
    public static async Task<MessagingOnboarding?> RecordPendingAsync(
        PlatformDbContext db, OnboardingService onboarding, Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step, OnboardingStepStatus status,
        string? providerRef, (Guid Id, string Key) staged, DateTime nowUtc, string actor, Func<Guid, Task> audit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(audit);
        db.ChangeTracker.Clear();
        Guid rowId;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (await onboarding.SetAsync(db, tenantId, track, rooftopId, step, status, providerRef, PendingCode, actor, ct) is not OnboardingWriteResult.Ok ok)
                return null;
            rowId = ok.RowId;
            await onboarding.SetStepConfigAsync(db, tenantId, track, rooftopId, step, json => With(json, staged.Id, staged.Key, nowUtc), error => error, actor, ct);
            await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, nowUtc, ct);
            await audit(rowId);
            await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        return await db.Set<MessagingOnboarding>().AsNoTracking().SingleAsync(o => o.Id == rowId, ct);
    }

    private static JsonObject Parse(string? configJson)
    {
        try
        {
            return string.IsNullOrWhiteSpace(configJson) ? new JsonObject() : JsonNode.Parse(configJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }
}

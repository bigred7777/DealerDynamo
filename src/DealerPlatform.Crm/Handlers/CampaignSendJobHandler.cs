using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.CampaignSendJob"/> (refId = <c>crm.Campaign</c> id, Plan 3 Task 16): sends a campaign in batches. Runs inside
/// <c>SchedulerHost</c>'s transaction (which saves and commits), through <see cref="LeadTransaction.RunAsync{T}"/> (which joins it). A
/// deadlock (1205) rolls the run back and SchedulerHost releases the job without counting the attempt, so it runs again at once, while
/// the job has been due for at most <c>SchedulerOptions.MaxTransientAge</c>; after that the failure counts (backoff, given up at the 10th).
/// Nothing is sent twice either way: every send commits with its <see cref="CampaignSend"/> row. Stateless.
/// <list type="number">
/// <item><b>Guard (exactly once, ruling 1).</b> The campaign row is read with UPDLOCK, held to commit, so two runs (a lease expiry) take
/// turns and the second sees what the first committed. Nothing happens unless the campaign is <c>Scheduled</c> or <c>Sending</c> (a
/// cancelled one stops here). A <c>Scheduled</c> campaign run before <c>ScheduledAt</c> (database vs app clock) reschedules the job at it.</item>
/// <item><b>Email guards (fix round 1).</b> An email campaign whose rooftop has no effective <see cref="PostalAddressKey"/> (CAN-SPAM), or
/// whose host cannot issue unsubscribe links (no signing key or base URL), is cancelled with an id-only log, before anything is sent.
/// Scheduling refuses both already; this covers a setting removed afterwards.</item>
/// <item><b>Snapshot</b> (first run): the segment (the saved one, else the inline definition) is compiled by <see cref="SegmentCompiler"/>
/// and every matching customer inside the campaign's stored <see cref="AudienceScope"/> (U8) becomes a <see cref="CampaignAudience"/> row; the definition used is kept on the campaign and
/// its status becomes <c>Sending</c>. A segment that is gone or no longer valid cancels the campaign (logged).</item>
/// <item><b>Gate</b> (Plan 4 Task 6; user decision Q1): once per run with recipients to attempt, before pacing, <see cref="IMessagingProviderResolver"/>
/// for the campaign's rooftop and channel (the only rooftop gated: every message of the campaign is sent from it, so a campaign is blocked or
/// open as a whole). Blocked (<c>tenant-inactive</c>, <c>channel-not-entitled</c>, <c>channel-disabled</c>, <c>no-connection</c>,
/// <c>channel-not-live</c>, or any other gate reason) → the campaign <b>pauses</b>: no <see cref="CampaignSend"/> row is written, nobody is
/// skipped or failed, it stays <c>Sending</c> and the job runs again in <see cref="CampaignSendOptions.GateRecheckDelay"/> (15 min). The first blocked run stamps
/// <see cref="Campaign.GateBlockedSince"/> and logs the pause once (Warning, ids and the reason slug); a run that finds the gate open clears it,
/// logs the resume once and carries on where the campaign stopped (normal batch size and pacing). Only once the block has lasted
/// <see cref="CampaignSendOptions.GateMaxWait"/> (24 h) without a break are the recipients skipped: every remaining one <c>Skipped(reason)</c>
/// in that run, without pacing and with <c>AttemptedAt</c> null, and the campaign ends <c>Sent</c> (<see cref="SkipRemainingAsync"/>; one
/// Warning). A run that finds the gate open after 24 h sends normally. <c>GateBlockedSince</c> (and <see cref="Campaign.GateBlockedReason"/>,
/// the latest blocked run's reason) is cleared when the campaign ends <c>Sent</c> or <c>Cancelled</c>.
/// <b>The <c>tenant-inactive</c> exception</b> (Plan 5 Task 3 fix round 1; the status read with <see cref="TenantAvailability.StatusAsync"/>
/// on the job's context): while the dealer is <b>Suspended</b> the pause has no time limit (<see cref="CampaignSendOptions.GateMaxWait"/>
/// does not apply; it rechecks every <see cref="CampaignSendOptions.GateRecheckDelay"/> and resumes on reactivation, however long that takes).
/// A campaign that comes out of a <c>tenant-inactive</c> pause into another block starts that block's 24-hour clock afresh. A <b>Closed</b>
/// dealer (final) has every remaining recipient <c>Skipped(tenant-inactive)</c> at once, with no wait, and the campaign ends <c>Sent</c> as after
/// the cutoff. Cancelling a paused campaign works as for any <c>Sending</c> one (the guard stops a run already claimed). Each queued
/// message passes the gate again at its claim; a Marketing message the gate fails there gives its recipient back to the campaign (fix round 1,
/// I1: <see cref="CampaignRelease"/>), so it is sent when the gate reopens.
/// Then (Plan 4 Task 7, unchanged by Q1) the rooftop's allowance (<see cref="AllowanceGate"/>, purpose Marketing): at or over it → every recipient of the batch
/// <c>Skipped(allowance-exceeded)</c>. A skip is final: those recipients are never retried (not in a later period, nor after a contract
/// change). The campaign is not cancelled; it carries on to completion, so every later batch is skipped the same way while the allowance
/// stays used up, and the campaign ends <c>Sent</c>. A message queued under the allowance is checked again at its claim.</item>
/// <item><b>Batch.</b> Up to the run's batch size (see Pacing) of pending recipients (no <see cref="CampaignSend"/> row, <c>NotBefore</c> null or
/// passed), by customer id, and for at most <see cref="CampaignSendOptions.BatchTimeBudget"/> (always one recipient at least; the rest
/// wait for the next run). The channel is the template's: email to the customer's primary address, SMS to their primary phone when it is
/// labelled Mobile. None → <c>Skipped(no-contact)</c>. An address or number this campaign already sent to (customers sharing it, M8) →
/// <c>Skipped(duplicate-contact)</c>, across batches (<see cref="CampaignSend.ContactHash"/>). Otherwise <see cref="MessageService.QueueAsync"/> with purpose
/// <c>Marketing</c> (consent, written SMS opt-in, quiet hours across the phone's zones and the rooftop's; the SMS STOP footer) and
/// <c>CountsAsResponse = false</c>; MessageService gives an email its <see cref="EmailFooter"/> (unsubscribe link, the rooftop's
/// <see cref="PostalAddressKey"/> setting) and the RFC 8058 headers. Queued → <c>Sent</c> with the message id, written in the same transaction as the queued message, so a
/// rerun after a crash never sends twice (unique per campaign and customer). Denied → <c>Skipped(reason)</c>. Other refusals →
/// <c>Failed(reason)</c>. Deferred by quiet hours → not a send: the recipient stays pending with <c>NotBefore</c> (ruling 2), so it is not
/// picked again before then.</item>
/// <item><b>Next.</b> Paused by the gate → the job in <see cref="CampaignSendOptions.GateRecheckDelay"/> (above). Nobody pending → <c>Sent</c>. Someone pending and eligible now → the job again in <see cref="NextBatchDelay"/> (email) or
/// <see cref="CampaignSendOptions.SmsNextBatchDelay"/> (SMS). Otherwise (all deferred) → the job at the earliest <c>NotBefore</c> (for SMS, at
/// least a minute later).</item>
/// <item><b>Pacing (Plan 4 Task 14).</b> The channel is the campaign's (its template's), so a campaign is all SMS or all email. An email run
/// attempts up to <see cref="CampaignSendOptions.BatchSize"/>. An SMS run attempts up to min(<see cref="CampaignSendOptions.BatchSize"/>, the
/// campaign rooftop's brand throughput per minute (<see cref="BrandThroughput"/>, default 60), the rooftop's <c>sms.campaignRatePerMinute</c>
/// when set), then (fix round 1, I1) cuts it to the lowest <i>remaining</i> per-minute budget among the brand units involved (the campaign
/// rooftop's and the recipients' stores', ruling 1): the throughput belongs to the unit, so all SMS campaigns of a unit share it, serialised by a
/// per-unit application lock (<see cref="PacedBudgetAsync"/>). A budget of 0 writes nothing and comes back in a minute; pacing never skips or
/// fails a recipient. Every recipient attempted counts, skips included (pacing counts attempts). Claims and the exactly-once rules are unchanged:
/// only the size and the cadence differ. Pacing applies at queue time: a dispatch backlog (Workers down, a claim retry) can release several
/// minutes' batches together, and Twilio then queues above the campaign's throughput (bounded by <c>ValidityPeriod</c>).</item>
/// </list>
/// Logs ids, counts and reason slugs only.
/// </summary>
public sealed partial class CampaignSendJobHandler(
    MessageService messages, IMessagingProviderResolver providers, AllowanceGate allowance, UnsubscribeTokens tokens, ITenantSettingsCache settings, TimeProvider time,
    CampaignSendOptions options, ILogger<CampaignSendJobHandler> logger)
    : IScheduledJobHandler
{
    /// <summary>The default most recipients per run (<see cref="CampaignSendOptions.BatchSize"/> is what a run uses).</summary>
    public const int BatchSize = CampaignSendOptions.DefaultBatchSize;

    /// <summary>The Plan 3 cadence, kept for email campaigns. SMS campaigns use <see cref="CampaignSendOptions.SmsNextBatchDelay"/> (Plan 4 Task 14).</summary>
    public static readonly TimeSpan NextBatchDelay = TimeSpan.FromSeconds(1);

    /// <summary>The setting (rooftop row, then tenant) holding the postal address printed in marketing email footers (CAN-SPAM).</summary>
    public const string PostalAddressKey = EmailFooter.PostalAddressKey;

    /// <summary>The skip reason for a recipient without a usable contact point for the campaign's channel.</summary>
    public const string NoContactReason = "no-contact";

    /// <summary>The skip reason for a recipient whose address or number this campaign already sent to (another customer shares it; M8).</summary>
    public const string DuplicateContactReason = "duplicate-contact";

    /// <summary>
    /// <see cref="CampaignSend.ContactHash"/>: hex SHA-256 of the campaign id, the channel and the normalised point (keyed by the campaign,
    /// so hashes do not link one campaign's recipients to another's).
    /// </summary>
    public static string ContactHash(Guid campaignId, ContactChannel channel, string normalizedPoint) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{campaignId:N}|{channel}|{normalizedPoint}")));

    public string Kind => CrmEvents.CampaignSendJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        await LeadTransaction.RunAsync(db, async token =>
        {
            await RunAsync(job.RefId, db, token);
            return true;
        }, ct);
    }

    private async Task RunAsync(Guid campaignId, PlatformDbContext db, CancellationToken ct)
    {
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The campaign job needs a tenant context.");
        var campaign = await db.Set<Campaign>()
            .FromSql($"SELECT * FROM crm.Campaign WITH (UPDLOCK, ROWLOCK) WHERE Id = {campaignId}")
            .SingleOrDefaultAsync(ct);
        if (campaign is not { Status: CampaignStatus.Scheduled or CampaignStatus.Sending })
        {
            LogNothingToDo(logger, campaignId);
            return;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var jobs = new SqlJobScheduler(db);
        if (campaign.Status == CampaignStatus.Scheduled && campaign.ScheduledAt is { } at && now < at)
        {
            await jobs.ScheduleAsync(Kind, campaign.Id, at, ct);
            LogNotDue(logger, campaign.Id);
            return;
        }

        var channel = campaign.MessageTemplateId is { } templateId
            ? await db.Set<MessageTemplate>().AsNoTracking().Where(t => t.Id == templateId).Select(t => (ContactChannel?)t.Channel).SingleOrDefaultAsync(ct)
            : null;
        string? postalAddress = null;
        var unusable = channel is not (ContactChannel.Sms or ContactChannel.Email) ? "template-unusable" : null;
        if (unusable is null && channel == ContactChannel.Email)
        {
            // Fix round 1 (I1, M1): checked at schedule time, and again here in case the setting or the key went away since. Without
            // them a marketing email would break CAN-SPAM or the job would throw on every run: stop instead.
            postalAddress = (await settings.GetAsync(tenantId, ct)).Setting(PostalAddressKey, campaign.RooftopId);
            if (!tokens.CanIssueLinks)
                unusable = EmailFooter.UnsubscribeKeyMissing;
            else if (string.IsNullOrWhiteSpace(postalAddress))
                unusable = EmailFooter.PostalAddressMissing;
        }

        if (unusable is not null)
        {
            campaign.Status = CampaignStatus.Cancelled;
            campaign.GateBlockedSince = null;
            campaign.GateBlockedReason = null;
            LogUnusable(logger, campaign.Id, unusable);
            return;
        }

        if (campaign.Status == CampaignStatus.Scheduled && !await SnapshotAsync(db, campaign, ct))
            return;

        // Plan 4 Task 14: an SMS run attempts at most min(BatchSize, the sending rooftop's brand throughput, the dealer's rate) recipients.
        var sms = channel == ContactChannel.Sms;
        BrandThroughput.Map? throughput = null;
        var size = options.BatchSize;
        if (sms)
        {
            throughput = await BrandThroughput.LoadAsync(db, logger, ct);
            size = Math.Min(size, throughput.For([campaign.RooftopId]));
            if (await DealerRateAsync(tenantId, campaign, ct) is { } dealerRate)
                size = Math.Min(size, dealerRate);
        }

        var sends = db.Set<CampaignSend>();
        var batch = await db.Set<CampaignAudience>()
            .Where(a => a.CampaignId == campaign.Id && (a.NotBefore == null || a.NotBefore <= now)
                && !sends.Any(s => s.CampaignId == a.CampaignId && s.CustomerId == a.CustomerId))
            .OrderBy(a => a.CustomerId)
            .Take(size)
            .ToListAsync(ct);

        // User decision Q1: the sending gate, once per run for the campaign's rooftop, before pacing (a paused run takes no pacing lock).
        if (batch.Count > 0)
        {
            var gate = await GateAsync(db, campaign, channel!.Value, ct);
            if (gate is ProviderResolution.Blocked blocked)
            {
                // Plan 5 Task 3 fix round 1: tenant-inactive pauses with no time limit while the dealer is Suspended; a Closed dealer (final)
                // has its remaining recipients skipped at once. Coming out of a tenant-inactive pause into another block starts a fresh clock.
                var tenantInactive = blocked.Reason == SendGateReasons.TenantInactive;
                if (tenantInactive && await TenantAvailability.StatusAsync(db, ct) == TenantStatus.Closed)
                {
                    // Final review C6: no GateBlockedReason here (it is set only while GateBlockedSince is, as its doc says).
                    await SkipRemainingAsync(db, campaign, channel.Value, blocked.Reason, campaign.GateBlockedSince ?? now, now, jobs, ct, tenantClosed: true);
                    return;
                }

                if (!tenantInactive && campaign.GateBlockedReason == SendGateReasons.TenantInactive)
                    campaign.GateBlockedSince = null;
                var first = campaign.GateBlockedSince is null;
                var since = campaign.GateBlockedSince ??= now;
                campaign.GateBlockedReason = blocked.Reason;
                if (tenantInactive || now - since < options.GateMaxWait)
                {
                    // Paused: nothing written for anyone (no skip, no NotBefore); the campaign stays Sending and checks again later.
                    var recheck = now + options.GateRecheckDelay;
                    await jobs.ScheduleAsync(Kind, campaign.Id, recheck, ct);
                    if (first)
                        LogGatePaused(logger, campaign.Id, blocked.Reason, recheck);
                    else
                        LogGateStillPaused(logger, campaign.Id, blocked.Reason, recheck);
                    return;
                }

                // Blocked for GateMaxWait without a break (fix round 1, I2): every remaining recipient skipped with the gate's reason in this
                // run, without pacing (nothing is sent, so no pacing lock and no AttemptedAt), and the campaign ends.
                await SkipRemainingAsync(db, campaign, channel.Value, blocked.Reason, since, now, jobs, ct);
                return;
            }
            else if (campaign.GateBlockedSince is { } pausedSince)
            {
                campaign.GateBlockedSince = null;
                campaign.GateBlockedReason = null;
                LogGateResumed(logger, campaign.Id, pausedSince);
            }
        }

        if (sms && batch.Count > 0)
        {
            // Fix round 1 (I1): the throughput belongs to the brand unit (spec 7.1), so every SMS campaign of a unit shares one budget per minute.
            var allowed = await PacedBudgetAsync(db, tenantId, campaign, batch, throughput!, now, ct);
            if (allowed < batch.Count)
            {
                // The ones cut stay pending, untouched (no skip, no NotBefore): they go in a later run.
                batch = batch.Take(allowed).ToList();
                LogPaced(logger, campaign.Id, allowed);
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (batch.Count > 0)
            await SendBatchAsync(db, campaign, channel!.Value, batch, now, counts, ct);
        await db.SaveChangesAsync(ct);

        var pending = db.Set<CampaignAudience>()
            .Where(a => a.CampaignId == campaign.Id && !sends.Any(s => s.CampaignId == a.CampaignId && s.CustomerId == a.CustomerId));
        if (!await pending.AnyAsync(ct))
        {
            campaign.Status = CampaignStatus.Sent;
            campaign.GateBlockedSince = null;
            campaign.GateBlockedReason = null;
            LogCompleted(logger, campaign.Id, batch.Count);
            return;
        }

        // SMS: never sooner than a minute (ruling 3), so one run's attempts are the rate per minute. Email keeps the Plan 3 cadence.
        var delay = sms ? CampaignSendOptions.SmsNextBatchDelay : NextBatchDelay;
        var next = await pending.AnyAsync(a => a.NotBefore == null || a.NotBefore <= now, ct)
            ? now + delay
            : await pending.MinAsync(a => a.NotBefore, ct) ?? now + delay;
        if (sms && next < now + delay)
            next = now + delay;
        await jobs.ScheduleAsync(Kind, campaign.Id, next, ct);
        LogBatch(logger, campaign.Id, batch.Count, string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}")), next);
    }

    /// <summary>The pacing lock wait: past it the run sends nothing this minute (budget 0) rather than risk the scheduler lease.</summary>
    public static readonly TimeSpan PacingLockTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Plan 4 Task 14 fix round 1 (I1): how many of <paramref name="batch"/> may be attempted now, across every SMS campaign of the tenant.
    /// <list type="number">
    /// <item>The brand units involved: the campaign rooftop's, plus those of the recipients' stores (ruling 1, conservative).</item>
    /// <item>For each, in ordinal order of <see cref="BrandThroughput.Map.UnitKey"/> (no deadlock between runs), <c>sp_getapplock</c> on
    /// <c>sms-pace:{tenantId:N}:{unitKey}</c>, exclusive, owned by the transaction (as the onboarding reconciler's locks), so it is held until
    /// this run's rows commit and the next run of any campaign of the unit counts them. Not granted within <see cref="PacingLockTimeout"/>: 0.</item>
    /// <item>Each unit's remaining budget: its throughput minus the <see cref="CampaignSend"/> rows (any status: pacing counts attempts) written in
    /// the last 60 s (<see cref="CampaignSend.AttemptedAt"/>, the job's clock) by SMS campaigns whose rooftop resolves to that unit
    /// (index <c>IX_CampaignSend_Pacing</c>).</item>
    /// <item>The result is the lowest remaining budget, at least 0.</item>
    /// </list>
    /// </summary>
    private async Task<int> PacedBudgetAsync(
        PlatformDbContext db, Guid tenantId, Campaign campaign, List<CampaignAudience> batch, BrandThroughput.Map throughput, DateTime now,
        CancellationToken ct)
    {
        var ids = batch.Select(a => a.CustomerId).ToList();
        var stores = await db.Set<Customer>().AsNoTracking().Where(c => ids.Contains(c.Id) && c.PrimaryRooftopId != null)
            .Select(c => c.PrimaryRooftopId!.Value).Distinct().ToListAsync(ct);
        var units = stores.Append(campaign.RooftopId).Select(throughput.UnitOf).Distinct()
            .OrderBy(BrandThroughput.Map.UnitKey, StringComparer.Ordinal).ToList();

        foreach (var unit in units)
        {
            var resource = $"sms-pace:{tenantId:N}:{BrandThroughput.Map.UnitKey(unit)}";
            var granted = (await db.Database.SqlQueryRaw<int>(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @timeout; SELECT @r AS Value",
                new Microsoft.Data.SqlClient.SqlParameter("@resource", System.Data.SqlDbType.NVarChar, 255) { Value = resource },
                new Microsoft.Data.SqlClient.SqlParameter("@timeout", System.Data.SqlDbType.Int) { Value = (int)PacingLockTimeout.TotalMilliseconds })
                .ToListAsync(ct)).Single() >= 0;
            if (!granted)
            {
                LogPacingLockBusy(logger, campaign.Id);
                return 0;
            }
        }

        var since = now - CampaignSendOptions.SmsNextBatchDelay;
        var recent = await (
                from s in db.Set<CampaignSend>().AsNoTracking()
                where s.TenantId == tenantId && s.Channel == ContactChannel.Sms && s.AttemptedAt != null && s.AttemptedAt > since
                join c in db.Set<Campaign>().IgnoreQueryFilters() on new { s.TenantId, s.CampaignId } equals new { c.TenantId, CampaignId = c.Id }
                group s by c.RooftopId into g
                select new { RooftopId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var used = recent.GroupBy(r => throughput.UnitOf(r.RooftopId)).ToDictionary(g => g.Key ?? Guid.Empty, g => g.Sum(r => r.Count));
        return units.Min(u => Math.Max(0, throughput.OfUnit(u) - used.GetValueOrDefault(u ?? Guid.Empty)));
    }

    /// <summary>
    /// The rooftop's effective <c>sms.campaignRatePerMinute</c> (Dealer, rooftop scope; spec 7.9: it may only throttle down). Null when unset, or
    /// when the stored value is not a whole number of at least 1 (then it is ignored with a Warning, ids only): it is only ever used to lower the
    /// batch, so ignoring it can never raise the rate above the brand's throughput.
    /// </summary>
    private async Task<int?> DealerRateAsync(Guid tenantId, Campaign campaign, CancellationToken ct)
    {
        var raw = (await settings.GetAsync(tenantId, ct)).Setting(DealerPlatform.Settings.SettingKeys.SmsCampaignRatePerMinute, campaign.RooftopId);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rate) && rate >= 1)
            return rate;
        LogDealerRateIgnored(logger, campaign.Id);
        return null;
    }

    /// <summary>First run: snapshot the audience and move to Sending. False (campaign cancelled) when the segment is gone or invalid.</summary>
    private async Task<bool> SnapshotAsync(PlatformDbContext db, Campaign campaign, CancellationToken ct)
    {
        var definition = campaign.SegmentId is { } segmentId
            ? await db.Set<Segment>().AsNoTracking().Where(s => s.Id == segmentId).Select(s => s.DefinitionJson).SingleOrDefaultAsync(ct)
            : campaign.SegmentDefinitionJson;
        System.Linq.Expressions.Expression<Func<Customer, bool>> predicate;
        try
        {
            predicate = new SegmentCompiler(db).Compile(definition ?? "");
        }
        catch (SegmentDefinitionException)
        {
            campaign.Status = CampaignStatus.Cancelled;
            campaign.GateBlockedSince = null;
            campaign.GateBlockedReason = null;
            LogUnusable(logger, campaign.Id, "segment-invalid");
            return false;
        }

        // U8: only the scheduling user's stores (stored at schedule time; none stored = nobody).
        var customers = await db.Set<Customer>().AsNoTracking().Where(predicate).Where(AudienceScope.Of(campaign).Predicate())
            .Select(c => c.Id).ToListAsync(ct);
        var existing = (await db.Set<CampaignAudience>().AsNoTracking().Where(a => a.CampaignId == campaign.Id).Select(a => a.CustomerId).ToListAsync(ct)).ToHashSet();
        foreach (var customerId in customers.Where(id => !existing.Contains(id)))
            db.Add(new CampaignAudience { TenantId = campaign.TenantId, CampaignId = campaign.Id, CustomerId = customerId });
        campaign.SegmentDefinitionJson = definition;
        campaign.Status = CampaignStatus.Sending;
        await db.SaveChangesAsync(ct);
        LogSnapshotted(logger, campaign.Id, customers.Count);
        return true;
    }

    /// <summary>
    /// Plan 4 Task 6: the sending gate for the campaign's rooftop and channel (<see cref="IMessagingProviderResolver"/>). A misconfigured host
    /// is logged (ids and names) and rethrown: the run rolls back and the scheduler retries it.
    /// </summary>
    private async Task<ProviderResolution> GateAsync(PlatformDbContext db, Campaign campaign, ContactChannel channel, CancellationToken ct)
    {
        try
        {
            return await providers.ResolveAsync(db, campaign.TenantId, campaign.RooftopId, channel, ct);
        }
        catch (MessagingProviderConfigurationException e)
        {
            // Fix round 1 (M3): logged with ids and names only; the run rolls back and the scheduler retries it.
            LogMisconfigured(logger, campaign.Id, e.Provider, e.Setting ?? "(adapter)");
            throw;
        }
    }

    /// <summary>The most fallback skip rows written per save (<see cref="SkipRemainingAsync"/>).</summary>
    public const int FallbackChunkSize = 1000;

    /// <summary>
    /// User decision Q1, fix round 1 (I2): the gate has been closed for <see cref="CampaignSendOptions.GateMaxWait"/> without a break. Every
    /// remaining recipient (deferred ones included) is recorded <c>Skipped</c> with the gate's reason and <c>AttemptedAt</c> null (not an
    /// attempt: pacing does not count it), in chunks of <see cref="FallbackChunkSize"/>, without the pacing locks, and the campaign ends
    /// <c>Sent</c> in this run. A very large audience that outlasts <see cref="CampaignSendOptions.BatchTimeBudget"/> (always one chunk at
    /// least) finishes in the next run, <see cref="NextBatchDelay"/> later. One Warning for the whole fallback: logged by the run that writes its
    /// first rows (no fallback row of this reason yet).
    /// </summary>
    private async Task SkipRemainingAsync(
        PlatformDbContext db, Campaign campaign, ContactChannel channel, string reason, DateTime since, DateTime now, SqlJobScheduler jobs,
        CancellationToken ct, bool tenantClosed = false)
    {
        var sends = db.Set<CampaignSend>();
        var pending = db.Set<CampaignAudience>()
            .Where(a => a.CampaignId == campaign.Id && !sends.Any(s => s.CampaignId == a.CampaignId && s.CustomerId == a.CustomerId));
        var first = !await sends.AnyAsync(s => s.CampaignId == campaign.Id && s.Status == CampaignSendStatus.Skipped && s.Error == reason
            && s.AttemptedAt == null, ct);
        var started = time.GetTimestamp();
        var skipped = 0;
        while (true)
        {
            var chunk = await pending.OrderBy(a => a.CustomerId).Select(a => a.CustomerId).Take(FallbackChunkSize).ToListAsync(ct);
            if (chunk.Count == 0)
                break;
            var rows = chunk.Select(customerId => new CampaignSend
            {
                TenantId = campaign.TenantId, CampaignId = campaign.Id, CustomerId = customerId, Channel = channel, Status = CampaignSendStatus.Skipped,
                Error = reason, AttemptedAt = null,
            }).ToList();
            db.AddRange(rows);
            await db.SaveChangesAsync(ct);
            foreach (var row in rows)
                db.Entry(row).State = EntityState.Detached;
            skipped += rows.Count;
            if (time.GetElapsedTime(started) >= options.BatchTimeBudget)
                break;
        }

        if (first && tenantClosed)
            LogTenantClosed(logger, campaign.Id, skipped);
        else if (first)
            LogGateWaitOver(logger, campaign.Id, reason, since, skipped);
        if (!await pending.AnyAsync(ct))
        {
            campaign.Status = CampaignStatus.Sent;
            campaign.GateBlockedSince = null;
            campaign.GateBlockedReason = null;
            LogCompleted(logger, campaign.Id, skipped);
            return;
        }

        var next = now + NextBatchDelay;
        await jobs.ScheduleAsync(Kind, campaign.Id, next, ct);
        LogBatch(logger, campaign.Id, skipped, $"skipped:{reason}={skipped}", next);
    }

    private async Task SendBatchAsync(
        PlatformDbContext db, Campaign campaign, ContactChannel channel, List<CampaignAudience> batch, DateTime now, Dictionary<string, int> counts,
        CancellationToken ct)
    {
        // The gate is open here (a closed gate pauses the run, or after GateMaxWait skips the rest: user decision Q1). Then (Plan 4 Task 7)
        // the allowance: at or over it, every recipient of the batch is Skipped(allowance-exceeded) and the campaign carries on (unchanged by Q1).
        var skipReason = await allowance.CheckAsync(db, campaign.TenantId, campaign.RooftopId,
            channel == ContactChannel.Sms ? ProviderChannel.Sms : ProviderChannel.Email, MessagePurpose.Marketing, isSystem: false, now, ct);
        if (skipReason is not null)
        {
            foreach (var recipient in batch)
                Record(db, campaign, recipient, channel, CampaignSendStatus.Skipped, skipReason, null, now, counts);
            return;
        }

        var started = time.GetTimestamp();
        var ids = batch.Select(a => a.CustomerId).ToList();
        Dictionary<Guid, (Guid Id, string Point)> points;
        if (channel == ContactChannel.Email)
        {
            points = (await db.Set<CustomerEmail>().AsNoTracking().Where(e => ids.Contains(e.CustomerId) && e.IsPrimary)
                    .Select(e => new { e.CustomerId, e.Id, e.Address }).ToListAsync(ct))
                .GroupBy(e => e.CustomerId).ToDictionary(g => g.Key, g => (g.First().Id, g.First().Address));
        }
        else
        {
            points = (await db.Set<CustomerPhone>().AsNoTracking().Where(p => ids.Contains(p.CustomerId) && p.IsPrimary && p.Label == ContactLabel.Mobile)
                    .Select(p => new { p.CustomerId, p.Id, p.Number }).ToListAsync(ct))
                .GroupBy(p => p.CustomerId).ToDictionary(g => g.Key, g => (g.First().Id, g.First().Number));
        }

        // M8: one send per address or number per campaign, across batches: the hashes already sent (this batch's only) and those sent
        // earlier in this batch. The unique index UX_CampaignSend_Campaign_Contact backs it up.
        var hashes = points.Values.Select(p => ContactHash(campaign.Id, channel, p.Point)).Distinct().ToList();
        var sentContacts = (await db.Set<CampaignSend>().AsNoTracking()
                .Where(s => s.CampaignId == campaign.Id && s.ContactHash != null && hashes.Contains(s.ContactHash))
                .Select(s => s.ContactHash!).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        var rooftops = new HashSet<Guid> { campaign.RooftopId };
        var processed = 0;
        foreach (var recipient in batch)
        {
            // Fix round 1 (I2): the time budget; the rest stay pending for the next run (NextBatchDelay, or a minute for SMS).
            if (processed++ > 0 && time.GetElapsedTime(started) >= options.BatchTimeBudget)
            {
                Count(counts, "budget-stop");
                break;
            }

            if (!points.TryGetValue(recipient.CustomerId, out var point))
            {
                Record(db, campaign, recipient, channel, CampaignSendStatus.Skipped, NoContactReason, null, now, counts);
                continue;
            }

            var contact = ContactHash(campaign.Id, channel, point.Point);
            if (sentContacts.Contains(contact))
            {
                Record(db, campaign, recipient, channel, CampaignSendStatus.Skipped, DuplicateContactReason, null, now, counts);
                continue;
            }

            // MessageService adds the email footer and the unsubscribe headers to every Marketing email (final review I3).
            var input = new SendMessageInput(recipient.CustomerId, campaign.RooftopId, channel, point.Point, campaign.MessageTemplateId, null, null,
                CountsAsResponse: false);
            var result = await messages.QueueAsync(db, input, MessagePurpose.Marketing, rooftops, ct);
            switch (result)
            {
                case { Outcome: QueueOutcome.Queued }:
                    Record(db, campaign, recipient, channel, CampaignSendStatus.Sent, null, result.MessageId, now, counts, contact);
                    sentContacts.Add(contact);
                    break;
                case { Outcome: QueueOutcome.Deferred, NotBeforeUtc: { } notBefore }:
                    recipient.NotBefore = notBefore;
                    Count(counts, "deferred");
                    break;
                case { Outcome: QueueOutcome.Denied }:
                    Record(db, campaign, recipient, channel, CampaignSendStatus.Skipped, result.Reason ?? "denied", null, now, counts);
                    break;
                case { Outcome: QueueOutcome.NotFound }:
                    Record(db, campaign, recipient, channel, CampaignSendStatus.Skipped, "customer-gone", null, now, counts);
                    break;
                default:
                    Record(db, campaign, recipient, channel, CampaignSendStatus.Failed, FailureReason(result), null, now, counts);
                    break;
            }
        }
    }

    private static void Record(
        PlatformDbContext db, Campaign campaign, CampaignAudience recipient, ContactChannel channel, CampaignSendStatus status, string? reason,
        Guid? messageId, DateTime now, Dictionary<string, int> counts, string? contactHash = null)
    {
        db.Add(new CampaignSend
        {
            TenantId = campaign.TenantId, CampaignId = campaign.Id, CustomerId = recipient.CustomerId, Channel = channel, Status = status,
            ContactHash = contactHash,
            Error = reason is { Length: > 500 } ? reason[..500] : reason, MessageId = messageId, SentAt = status == CampaignSendStatus.Sent ? now : null,
            AttemptedAt = now,
        });
        Count(counts, status == CampaignSendStatus.Sent ? "sent" : $"{status.ToString().ToLowerInvariant()}:{reason}");
    }

    private static void Count(Dictionary<string, int> counts, string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

    /// <summary>A slug for a refusal other than consent: the outcome, with invalid field names (never their messages or values).</summary>
    private static string FailureReason(QueueResult result) => result.Outcome switch
    {
        QueueOutcome.NoSenderAddress => "no-sender-address",
        QueueOutcome.Invalid => "invalid (" + string.Join(", ", result.Errors?.Keys.Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>()) + ")",
        QueueOutcome.Deferred => MessageService.QuietHoursReason,
        QueueOutcome.FooterUnavailable => result.Reason ?? "footer-unavailable",
        _ => result.Outcome.ToString().ToLowerInvariant(),
    };

    [LoggerMessage(Level = LogLevel.Error, Message = "Campaign {CampaignId}: provider {Provider} is misconfigured on this host (missing {Missing}); the batch is retried.")]
    private static partial void LogMisconfigured(ILogger logger, Guid campaignId, DealerPlatform.Data.Integration.ProviderKind provider, string missing);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {CampaignId}: the rooftop's sms.campaignRatePerMinute is not a whole number of at least 1; ignored.")]
    private static partial void LogDealerRateIgnored(ILogger logger, Guid campaignId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId}: brand unit budget allows {Allowed} recipients this minute; the rest wait.")]
    private static partial void LogPaced(ILogger logger, Guid campaignId, int allowed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {CampaignId}: the SMS pacing lock was busy; nothing sent this run.")]
    private static partial void LogPacingLockBusy(ILogger logger, Guid campaignId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Campaign job for {CampaignId}: nothing to send.")]
    private static partial void LogNothingToDo(ILogger logger, Guid campaignId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Campaign {CampaignId}: not due yet; rescheduled at its scheduled time.")]
    private static partial void LogNotDue(ILogger logger, Guid campaignId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {CampaignId} cancelled: {Reason}.")]
    private static partial void LogUnusable(ILogger logger, Guid campaignId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId}: audience of {Count} snapshotted; sending.")]
    private static partial void LogSnapshotted(ILogger logger, Guid campaignId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId}: batch of {Count} ({Outcomes}); next run at {NextAt:O}.")]
    private static partial void LogBatch(ILogger logger, Guid campaignId, int count, string outcomes, DateTime nextAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {CampaignId} paused: the sending gate is closed ({Reason}); nobody is skipped, next check at {NextAt:O}.")]
    private static partial void LogGatePaused(ILogger logger, Guid campaignId, string reason, DateTime nextAt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Campaign {CampaignId}: the sending gate is still closed ({Reason}); next check at {NextAt:O}.")]
    private static partial void LogGateStillPaused(ILogger logger, Guid campaignId, string reason, DateTime nextAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {CampaignId}: the sending gate has been closed ({Reason}) since {Since:O}, past the maximum wait; the remaining recipients are skipped ({Count} in this run).")]
    private static partial void LogGateWaitOver(ILogger logger, Guid campaignId, string reason, DateTime since, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {CampaignId}: the dealer's account is Closed (tenant-inactive); the remaining recipients are skipped ({Count} in this run).")]
    private static partial void LogTenantClosed(ILogger logger, Guid campaignId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId} resumed: the sending gate is open again (closed since {Since:O}).")]
    private static partial void LogGateResumed(ILogger logger, Guid campaignId, DateTime since);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId} sent (last batch of {Count}).")]
    private static partial void LogCompleted(ILogger logger, Guid campaignId, int count);
}

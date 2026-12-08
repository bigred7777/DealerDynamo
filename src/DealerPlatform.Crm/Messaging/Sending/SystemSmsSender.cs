using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Usage;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// One committed claim of a system text (Plan 4 Task 2): the <c>crm.SystemSmsRequest</c> row is Sending with
/// <see cref="SystemSmsRequest.SendAttempt"/> = <see cref="Attempt"/>. Personal data: <see cref="ToString"/> prints the id and attempt only.
/// </summary>
public sealed record SystemSmsClaim(Guid RequestId, int Attempt, string Kind, string From, string To, string Body, DateTime LeaseUntil)
{
    /// <summary>Opens a new context for the claim's tenant to record the outcome in.</summary>
    internal Func<PlatformDbContext> OpenContext { get; init; } = () => throw new InvalidOperationException("The claim has no context to record its outcome in.");

    /// <summary>The provider connection the claim's gate resolved (Plan 4 Task 6); <see cref="ProviderConnectionContext.None"/> for the Logging provider.</summary>
    public ProviderConnectionContext Connection { get; init; } = ProviderConnectionContext.None;

    /// <summary>The SMS provider for <see cref="Connection"/>.</summary>
    internal ISmsProvider? Sms { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("RequestId = ").Append(RequestId).Append(", Attempt = ").Append(Attempt);
        return true;
    }
}

/// <summary>
/// The two-phase send of the STOP confirmation and the HELP reply (Plan 4 Task 2, spec 7.1: "the scheduler path, the consumer path and
/// system texts all use this flow"), on a <c>crm.SystemSmsRequest</c> row. These texts bypass consent and quiet hours by design (TCPA
/// allows the one confirmation, CTIA requires HELP to be answered) and never become a <c>crm.Message</c>, so they have no timeline. Logs the
/// request id, kind, attempt, outcome kinds, code slugs and exception types only. Stateless (singleton).
/// <list type="number">
/// <item><b>Claim</b> (one transaction of its own on a sibling context, committed before the provider call): the row read with UPDLOCK
/// (a confirmation's row is inserted here on its first claim, keyed <c>optout:{consentId}</c>, so one OptOut gets at most one
/// confirmation); only an unclaimed row is claimed (a row already Sending, Sent or Failed is skipped: a redelivery never resends). Then
/// <c>SendAttempt</c> + 1, <c>SendingStartedAt</c>, <c>SendLeaseUntil</c>, the sender number and the body hash, and the reaper's
/// <see cref="CrmEvents.MessageReapJob"/> at the lease end.</item>
/// <item><b>Provider call</b> with no transaction open and <see cref="CancellationToken.None"/>, classified by <see cref="ProviderCall"/>
/// exactly as for messages. Unknown → nothing recorded, the row stays Sending for the reaper.</item>
/// <item><b>Outcome</b> (<see cref="RecordOutcomeAsync"/>, a second transaction of its own): only for the current attempt of a row still
/// Sending. Accepted → <see cref="MarkSentAsync"/>: <c>SentAt</c>, <c>OutboundProviderMessageId</c>, and the usage metered (Plan 4 Task 7: system texts
/// count against the allowance but are never blocked by it); Transient → unclaimed again and the exception rethrown (the consumer host
/// redelivers and the next claim takes the next attempt), unless the attempt has reached <see cref="SendOptions.MaxAttempts"/> (then
/// Failed, <see cref="MessageSender.AttemptsExhaustedReason"/>); Permanent/Expired/OptedOut → <c>FailedAt</c> + <c>FailureReason</c>; an
/// OptedOut HELP reply also records the provider opt-out (a confirmation's recipient already opted out).</item>
/// </list>
/// The reaper (<see cref="SendReaperJobHandler"/>) settles a row left Sending: Found → Sent (through <see cref="MarkSentAsync"/>, so metered); otherwise, after the grace, Failed
/// with <see cref="MessageSender.UnknownOutcomeReason"/>. A system text is never resent after an unknown outcome.
/// </summary>
public partial class SystemSmsSender(
    IMessagingProviderResolver providers, RevocationService revocations, UsageMeter usage, SendOptions options, TimeProvider time,
    ILogger<SystemSmsSender> logger)
{
    /// <summary>The <see cref="SystemSmsRequest.ProviderMessageId"/> (inbound key) prefix of an opt-out confirmation's row (then the consent id).</summary>
    public const string ConfirmationKeyPrefix = "optout:";

    /// <summary>
    /// Plan 4 Task 9 (spec 7.4): the <c>FailureReason</c> of an opt-out confirmation not sent because the connection's provider answers STOP
    /// itself (<see cref="ProviderConnectionContext.ProviderHandlesStopReply"/>). The opt-out itself is recorded regardless.
    /// </summary>
    public const string ProviderHandlesStopReplyReason = "provider-handles-stop-reply";

    /// <summary>
    /// Sends the system text <paramref name="request"/> asks for: claims it on a sibling of <paramref name="db"/> (nothing is written
    /// through <paramref name="db"/>, whose transaction may be open: the consumer host's), then <see cref="SendClaimedAsync"/>.
    /// <see cref="SendOutcome.Skipped"/> when nothing was claimed (already handled, in flight, no recipient, or blocked by the sending gate:
    /// Plan 4 Task 6, which fails the row with the gate's reason, <c>no-connection</c> when there is no sender number).
    /// </summary>
    public async Task<SendOutcome> SendAsync(PlatformDbContext db, SystemSmsRequestedEvent request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(request);
        var openContext = db.CreateSiblingFactory();
        SystemSmsClaim? claim;
        await using (var claimDb = openContext())
            claim = await ClaimAsync(claimDb, request, ct);
        return claim is null ? SendOutcome.Skipped : await SendClaimedAsync(claim, ct);
    }

    /// <summary>Claims the text in a transaction of its own on <paramref name="db"/> (none open) and commits; null when nothing was claimed.</summary>
    public async Task<SystemSmsClaim?> ClaimAsync(PlatformDbContext db, SystemSmsRequestedEvent request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(request);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A system text needs a tenant context.");
        RequireNoTransaction(db);
        var openContext = db.CreateSiblingFactory();
        return await LeadTransaction.RunAsync<SystemSmsClaim?>(db, async token =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            SystemSmsRequest? row = null;
            switch (request.Kind)
            {
                case SystemSmsKinds.OptOutConfirmation when request.ConsentId is { } consentId:
                    var to = await db.Set<ContactConsent>().AsNoTracking()
                        .Where(c => c.Id == consentId && c.Channel == ContactChannel.Sms && c.Status == ConsentStatus.OptOut)
                        .Select(c => c.ContactPoint).SingleOrDefaultAsync(token);
                    if (to is null)
                        break;
                    var key = ConfirmationKeyPrefix + consentId.ToString("D");
                    row = await LockByKeyAsync(db, key, token);
                    if (row is null)
                    {
                        await InsertConfirmationAsync(db, tenantId, request.RooftopId, to, key, now, token);
                        row = await LockByKeyAsync(db, key, token);
                    }

                    break;
                case SystemSmsKinds.Help when request.SystemSmsRequestId is { } rowId:
                    row = await LockAsync(db, rowId, token);
                    break;
            }

            if (row is null || row.Kind != request.Kind)
            {
                LogUnknownKind(logger, request.RequestId);
                return null;
            }

            if (row.SentAt is not null || row.FailedAt is not null)
            {
                LogAlreadySettled(logger, request.RequestId, row.Id);
                return null;
            }

            if (row.SendingStartedAt is not null)
            {
                // A claim whose outcome was never recorded: unknown, the reaper's business. Never sent again from here.
                LogInFlight(logger, request.RequestId, row.Id, row.SendAttempt);
                return null;
            }

            // Plan 4 Task 6: the sending gate (minus the dealer switch) and the connection. A closed gate fails the request (never the allowance: Task 7).
            string from;
            ProviderResolution.Ready ready;
            // Fix round 1 (I1): system-text mode, so the dealer's switch never blocks a STOP confirmation or a HELP reply (spec 7.9).
            ProviderResolution resolution;
            try
            {
                resolution = await providers.ResolveAsync(db, tenantId, request.RooftopId, ContactChannel.Sms, systemText: true, token);
            }
            catch (MessagingProviderConfigurationException e)
            {
                LogMisconfigured(logger, request.RequestId, e.Provider, e.Setting ?? "(adapter)");
                throw;
            }

            switch (resolution)
            {
                case ProviderResolution.Ready r:
                    ready = r;
                    from = r.FromAddress;
                    break;
                case ProviderResolution.Blocked blocked:
                    row.FailedAt = now;
                    row.FailureReason = blocked.Reason;
                    row.SendLeaseUntil = null;
                    LogBlocked(logger, request.RequestId, blocked.Reason);
                    return null;
                default:
                    throw new InvalidOperationException("Unknown provider resolution.");
            }

            // Plan 4 Task 9 (spec 7.4, carrier opt-out fallback): the provider already confirmed the STOP, so the CRM sends no second text.
            if (row.Kind == SystemSmsKinds.OptOutConfirmation && ready.Connection.ProviderHandlesStopReply)
            {
                row.FailedAt = now;
                row.FailureReason = ProviderHandlesStopReplyReason;
                row.SendLeaseUntil = null;
                LogSuppressed(logger, request.RequestId, row.Id);
                return null;
            }

            var text = await TextAsync(db, row.Kind, request.RooftopId, from, token);

            row.SendAttempt++;
            row.SendingStartedAt = now;
            row.SendLeaseUntil = now + options.LeaseDuration;
            row.FromAddress = from;
            row.ConnectionId = ready.Connection.ConnectionId == Guid.Empty ? null : ready.Connection.ConnectionId;
            row.BodyHash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.MessageReapJob, row.Id, row.SendLeaseUntil.Value, token);
            LogClaimed(logger, row.Kind, request.RequestId, row.Id, row.SendAttempt);
            return new SystemSmsClaim(row.Id, row.SendAttempt, row.Kind, from, row.To, text, row.SendLeaseUntil.Value)
            {
                OpenContext = openContext, Connection = ready.Connection, Sms = ready.Sms,
            };
        }, ct);
    }

    /// <summary>
    /// Calls the provider for <paramref name="claim"/> (no transaction open, without <paramref name="ct"/>), then records the outcome on a new
    /// context. Already cancelled → recorded as Transient (unclaimed again) and the cancellation thrown. A recorded Transient failure is
    /// rethrown. Unknown → <see cref="SendOutcome.Unknown"/>, nothing recorded.
    /// </summary>
    public async Task<SendOutcome> SendClaimedAsync(SystemSmsClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (ct.IsCancellationRequested)
        {
            await RecordAsync(claim, null, new ProviderSendException(ProviderFailureKind.Transient, MessageSender.CancelledBeforeSendCode));
            ct.ThrowIfCancellationRequested();
        }

        // Final fix wave (F4): never called with less than the call's timeout (plus a margin) left on the lease (see MessageSender).
        if (MessageSender.LeaseTooShort(claim.LeaseUntil, time.GetUtcNow().UtcDateTime))
        {
            LogLeaseTooShort(logger, claim.RequestId, claim.Attempt);
            var expired = new ProviderSendException(ProviderFailureKind.Transient, MessageSender.LeaseExpiredBeforeSendCode);
            var recorded = await RecordAsync(claim, null, expired);
            if (recorded == SendOutcome.Requeued)
                throw expired;
            return recorded;
        }

        var sms = claim.Sms ?? throw new InvalidOperationException("The claim carries no SMS provider.");
        var call = await ProviderCall.InvokeAsync(() => sms.SendAsync(claim.Connection, new OutboundSms(claim.RequestId, claim.From, claim.To, claim.Body), CancellationToken.None));
        if (call.IsUnknown)
        {
            LogOutcomeUnknown(logger, claim.RequestId, claim.Attempt, call.UnknownCause!.GetType().Name);
            return SendOutcome.Unknown;
        }

        var outcome = await RecordAsync(claim, call.Result, call.Failure);
        if (outcome == SendOutcome.Requeued)
            call.Thrown!.Throw();
        if (outcome == SendOutcome.Sent)
            LogSent(logger, claim.Kind, claim.RequestId, claim.Attempt);
        return outcome;
    }

    private async Task<SendOutcome> RecordAsync(SystemSmsClaim claim, ProviderSendResult? result, ProviderSendException? failure)
    {
        await using var db = claim.OpenContext();
        return await RecordOutcomeAsync(db, claim.RequestId, claim.Attempt, result, failure, CancellationToken.None);
    }

    /// <summary>
    /// Records the outcome of attempt <paramref name="attempt"/> of row <paramref name="requestId"/> in a transaction of its own on
    /// <paramref name="db"/> (none open): exactly one of <paramref name="result"/> and <paramref name="failure"/> (never Unknown). Applied
    /// only while the row is Sending with that attempt, else <see cref="SendOutcome.Skipped"/>. Virtual so tests can make the commit fail.
    /// </summary>
    public virtual async Task<SendOutcome> RecordOutcomeAsync(
        PlatformDbContext db, Guid requestId, int attempt, ProviderSendResult? result, ProviderSendException? failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if ((result is null) == (failure is null))
            throw new ArgumentException("Give exactly one of result and failure.");
        if (failure?.Kind == ProviderFailureKind.Unknown)
            throw new ArgumentException("An unknown outcome is not recorded: the system text stays Sending for the reaper.", nameof(failure));
        _ = db.Tenant.TenantId ?? throw new InvalidOperationException("Recording a system text outcome needs a tenant context.");
        RequireNoTransaction(db);
        return await LeadTransaction.RunAsync(db, async token =>
        {
            var row = await LockAsync(db, requestId, token);
            if (row is null || !IsSending(row) || row.SendAttempt != attempt)
            {
                LogStaleOutcome(logger, requestId, attempt);
                return SendOutcome.Skipped;
            }

            var now = time.GetUtcNow().UtcDateTime;
            await new SqlJobScheduler(db).CancelAsync(CrmEvents.MessageReapJob, requestId, token);
            if (result is not null)
            {
                await MarkSentAsync(db, row, result.ProviderMessageId, now, result.Segments, token);
                // Plan 4 Task 9: a status callback that came before this outcome.
                await ApplyPendingAsync(db, row, token);
                return SendOutcome.Sent;
            }

            // Fix round 1 (M1): a status callback already proved acceptance: Sent (metered once), whatever the call reported.
            if (row.PendingProviderMessageId is { Length: > 0 } proven)
            {
                LogProvenDespiteFailure(logger, requestId, attempt, failure!.Kind, failure.Code);
                await MarkSentAsync(db, row, proven, now, null, token);
                await ApplyPendingAsync(db, row, token);
                return SendOutcome.Sent;
            }

            if (failure!.Kind == ProviderFailureKind.Transient && attempt >= options.MaxAttempts && !MessageSender.IsPreSendCode(failure.Code))
            {
                LogProviderRefused(logger, requestId, attempt, failure.Kind, failure.Code);
                Fail(row, MessageSender.AttemptsExhaustedReason, now);
                return SendOutcome.Failed;
            }

            if (failure.Kind == ProviderFailureKind.Transient)
            {
                row.SendingStartedAt = null;
                row.SendLeaseUntil = null;
                row.PendingProviderStatus = null;
                row.PendingProviderErrorCode = null;
                row.PendingProviderMessageId = null;
                LogRequeued(logger, requestId, attempt, failure.Code);
                return SendOutcome.Requeued;
            }

            var reason = failure.Kind switch
            {
                ProviderFailureKind.OptedOut => $"{MessageSender.ProviderOptOutSource} ({failure.Code})",
                ProviderFailureKind.Expired => MessageSender.ExpiredReason,
                _ => failure.Code,
            };
            LogProviderRefused(logger, requestId, attempt, failure.Kind, failure.Code);
            Fail(row, reason, now);
            if (failure.Kind == ProviderFailureKind.OptedOut && row.Kind == SystemSmsKinds.Help)
            {
                var match = await CustomerMatcher.MatchContactPointAsync(db, ContactChannel.Sms, row.To, token);
                await revocations.ProviderOptOutAsync(db, match.CustomerId, ContactChannel.Sms, row.To, MessageSender.ProviderOptOutSource,
                    $"{failure.Code};system-sms:{row.Id}", token);
            }

            return SendOutcome.Failed;
        }, ct);
    }

    /// <summary>Whether the row is claimed with no recorded outcome (Sending).</summary>
    internal static bool IsSending(SystemSmsRequest row) => row.SendingStartedAt is not null && row.SentAt is null && row.FailedAt is null;

    /// <summary>
    /// The one Sending → Sent transition of a system text, in the caller's open transaction (the caller saves): provider id (cut to 200),
    /// <c>SentAt</c> = <paramref name="sentAtUtc"/>, lease cleared, and (Plan 4 Task 7) the usage metered at the row's rooftop, in the period of
    /// <paramref name="sentAtUtc"/>:
    /// <paramref name="segments"/> (the provider's count), or else the segments of the text, rebuilt as the claim built it. Never blocked
    /// by the allowance (global constraint), but counted.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on <paramref name="db"/>, or the row is not Sending.</exception>
    internal async Task MarkSentAsync(
        PlatformDbContext db, SystemSmsRequest row, string providerMessageId, DateTime sentAtUtc, int? segments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentException.ThrowIfNullOrEmpty(providerMessageId);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Settling a system text as Sent needs the caller's open transaction.");
        if (!IsSending(row))
            throw new InvalidOperationException($"Only a Sending system text can be settled as Sent (row {row.Id}).");
        row.OutboundProviderMessageId = providerMessageId.Length > 200 ? providerMessageId[..200] : providerMessageId;
        row.SentAt = sentAtUtc;
        row.SendLeaseUntil = null;
        var units = segments is > 0 ? segments.Value : SmsSegments.Count(await TextAsync(db, row.Kind, row.RooftopId, row.FromAddress ?? "", ct));
        await usage.AddAsync(db, row.TenantId, row.RooftopId, ProviderChannel.Sms, units, sentAtUtc, ct);
    }

    /// <summary>
    /// Plan 4 Task 9: applies a status the provider reported for a Sent system text, in the caller's open transaction. System texts have no
    /// delivery status: Delivered changes nothing; Failed stores the provider's error code (<see cref="SystemSmsRequest.ProviderFailureCode"/>)
    /// and, for a HELP reply refused with Twilio's opt-out code, records the provider opt-out as the send path does. Returns whether anything changed.
    /// </summary>
    internal async Task<bool> ApplyProviderStatusAsync(PlatformDbContext db, SystemSmsRequest row, DeliveryStatus status, string? errorCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(row);
        if (status != DeliveryStatus.Failed || row.SentAt is null || row.ProviderFailureCode is not null)
            return false;
        row.ProviderFailureCode = MessageSender.CutCode(errorCode) ?? "failed";
        LogFailedAfterSent(logger, row.Id, row.ProviderFailureCode);
        if (errorCode == Twilio.TwilioSmsProvider.OptedOutCode && row.Kind == SystemSmsKinds.Help)
        {
            var match = await CustomerMatcher.MatchContactPointAsync(db, ContactChannel.Sms, row.To, ct);
            await revocations.ProviderOptOutAsync(db, match.CustomerId, ContactChannel.Sms, row.To, MessageSender.ProviderOptOutSource,
                $"{errorCode};system-sms:{row.Id}", ct);
        }

        return true;
    }

    /// <summary>Plan 4 Task 9: applies and clears the row's pending provider status once it is Sent (only for the same provider id).</summary>
    internal async Task ApplyPendingAsync(PlatformDbContext db, SystemSmsRequest row, CancellationToken ct)
    {
        if (row.PendingProviderStatus is not { } pending)
            return;
        var code = row.PendingProviderErrorCode;
        var pendingId = row.PendingProviderMessageId;
        row.PendingProviderStatus = null;
        row.PendingProviderErrorCode = null;
        row.PendingProviderMessageId = null;
        if (pendingId is not null && !string.Equals(pendingId, row.OutboundProviderMessageId, StringComparison.Ordinal))
            return;
        await ApplyProviderStatusAsync(db, row, pending, code, ct);
    }

    /// <summary>The text of a system SMS of <paramref name="kind"/> from <paramref name="from"/> at <paramref name="rooftopId"/> (names the rooftop).</summary>
    private static async Task<string> TextAsync(PlatformDbContext db, string kind, Guid? rooftopId, string from, CancellationToken ct)
    {
        var name = rooftopId is { } id
            ? await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == id).Select(r => r.Name).SingleOrDefaultAsync(ct)
            : null;
        return kind == SystemSmsKinds.Help ? SystemSmsHandler.HelpText(name, from) : SystemSmsHandler.ConfirmationText(name);
    }

    /// <summary>Gives a Sending row up: <c>FailedAt</c>, <c>FailureReason</c> (cut to 100), lease cleared. Logs the request id only.</summary>
    internal void Fail(SystemSmsRequest row, string reason, DateTime now)
    {
        row.FailedAt = now;
        row.FailureReason = reason.Length > 100 ? reason[..100] : reason;
        row.SendLeaseUntil = null;
        LogFailed(logger, row.Id, row.FailureReason);
    }

    internal static Task<SystemSmsRequest?> LockAsync(PlatformDbContext db, Guid id, CancellationToken ct) =>
        db.Set<SystemSmsRequest>().FromSql($"SELECT * FROM crm.SystemSmsRequest WITH (UPDLOCK, ROWLOCK) WHERE Id = {id}").SingleOrDefaultAsync(ct);

    private static Task<SystemSmsRequest?> LockByKeyAsync(PlatformDbContext db, string key, CancellationToken ct) =>
        db.Set<SystemSmsRequest>().FromSql($"SELECT * FROM crm.SystemSmsRequest WITH (UPDLOCK, ROWLOCK) WHERE ProviderMessageId = {key}")
            .SingleOrDefaultAsync(ct);

    /// <summary>Inserts a confirmation's row unless one exists for its key (unique index; a concurrent insert is absorbed).</summary>
    private static Task InsertConfirmationAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, string to, string key, DateTime now, CancellationToken ct)
    {
        var actor = db.Tenant.UserId;
        return db.Database.ExecuteSqlAsync($"""
            BEGIN TRY
                INSERT crm.SystemSmsRequest (Id, TenantId, RooftopId, [To], Kind, ProviderMessageId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({Guid.NewGuid()}, {tenantId}, {rooftopId}, {to}, {SystemSmsKinds.OptOutConfirmation}, {key}, {now}, {now}, {actor}, {actor});
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
            END CATCH
            """, ct);
    }

    private static void RequireNoTransaction(PlatformDbContext db)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException(
                "A system text's claim and outcome commit in transactions of their own: use a context with no transaction open (CreateSibling).");
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "System SMS {RequestId} cannot be sent: provider {Provider} is misconfigured on this host (missing {Missing}); left for a retry.")]
    private static partial void LogMisconfigured(ILogger logger, Guid requestId, DealerPlatform.Data.Integration.ProviderKind provider, string missing);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS row {RowId} attempt {Attempt}: the call reported {Kind} ({Code}), but a status callback already proved acceptance; settled as Sent.")]
    private static partial void LogProvenDespiteFailure(ILogger logger, Guid rowId, int attempt, ProviderFailureKind kind, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "System SMS {RequestId} (row {RowId}): the opt-out confirmation is not sent, the provider answers STOP itself.")]
    private static partial void LogSuppressed(ILogger logger, Guid requestId, Guid rowId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS row {RowId} was reported failed by the provider after it was accepted ({Code}).")]
    private static partial void LogFailedAfterSent(ILogger logger, Guid rowId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS {RequestId} was not sent: {Reason}.")]
    private static partial void LogBlocked(ILogger logger, Guid requestId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "System SMS {RequestId} (row {RowId}) was already sent or given up; nothing to do.")]
    private static partial void LogAlreadySettled(ILogger logger, Guid requestId, Guid rowId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS {RequestId} (row {RowId}) attempt {Attempt} is still Sending with an unknown outcome; not sent again (the reaper settles it).")]
    private static partial void LogInFlight(ILogger logger, Guid requestId, Guid rowId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS {RequestId} has an unknown kind or its row is gone; not sent.")]
    private static partial void LogUnknownKind(ILogger logger, Guid requestId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Claimed system SMS ({Kind}) {RequestId} (row {RowId}) for send attempt {Attempt}.")]
    private static partial void LogClaimed(ILogger logger, string kind, Guid requestId, Guid rowId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "System SMS ({Kind}) row {RowId} sent (attempt {Attempt}).")]
    private static partial void LogSent(ILogger logger, string kind, Guid rowId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS row {RowId} attempt {Attempt}: the provider call ended with {ExceptionType}; the outcome is unknown and the row stays Sending.")]
    private static partial void LogOutcomeUnknown(ILogger logger, Guid rowId, int attempt, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Outcome of system SMS row {RowId} attempt {Attempt} ignored: the row is no longer Sending with that attempt.")]
    private static partial void LogStaleOutcome(ILogger logger, Guid rowId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS row {RowId} attempt {Attempt} hit a transient provider failure ({Code}); unclaimed for a retry.")]
    private static partial void LogRequeued(ILogger logger, Guid rowId, int attempt, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS row {RowId} attempt {Attempt} refused by the provider: {Kind} ({Code}).")]
    private static partial void LogProviderRefused(ILogger logger, Guid rowId, int attempt, ProviderFailureKind kind, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS row {RowId} attempt {Attempt}: too little of the claim's lease is left to call the provider; unclaimed again.")]
    private static partial void LogLeaseTooShort(ILogger logger, Guid rowId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS row {RowId} was not sent: {Reason}.")]
    private static partial void LogFailed(ILogger logger, Guid rowId, string reason);
}

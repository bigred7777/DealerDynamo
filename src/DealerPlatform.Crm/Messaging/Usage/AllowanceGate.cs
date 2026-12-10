using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Settings;

namespace DealerPlatform.Crm.Messaging.Usage;

/// <summary>
/// The allowance check of a send (Plan 4 Task 7, spec 7.6, U-P4-2), made at claim after the sending gate opened
/// (<see cref="Sending.MessageSender"/>) and once per campaign batch (<see cref="Handlers.CampaignSendJobHandler"/>). Reads the
/// allowance terms (<see cref="EntitlementService.AllowanceAsync"/>) and this period's usage (<see cref="UsageMeter.UnitsAsync"/>) on the
/// caller's context. Blocks (<see cref="ExceededReason"/>) when usage ≥ allowance and:
/// <list type="bullet">
/// <item>the purpose is <c>Automated</c> or <c>Marketing</c> (null, as everywhere in the send path, counts as Automated); or</item>
/// <item>the purpose is <c>Transactional</c> or <c>Conversational</c> and the entitlement <c>allowance.blockEssential</c> is true.</item>
/// </list>
/// Never for a system text (<c>isSystem</c>: STOP/HELP confirmations; global constraint), never on a dealer-owned channel (Plan 5 Task 7; final review B2: by the single
/// rule <see cref="ProviderConnectionService.IsDealerOwnedAsync"/>, a non-disabled dealer-owned connection, else the entitlement while the channel has
/// no connection; usage is still metered and alerts), never with an unlimited allowance (0 with the
/// channel included), and never when the allowance entitlements cannot be read (fails open, with a Warning). The check is not a reservation: sends claimed concurrently just under the allowance may each go out, so usage can
/// overshoot by at most the units of the sends in flight at the boundary. Stateless (a singleton).
/// </summary>
public sealed class AllowanceGate(UsageMeter usage)
{
    /// <summary>The failure (message) and skip (campaign recipient) reason of a send blocked by the allowance.</summary>
    public const string ExceededReason = "allowance-exceeded";

    /// <summary>The blocking reason (<see cref="ExceededReason"/>), or null when the send may go ahead.</summary>
    public async Task<string?> CheckAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, ProviderChannel channel, MessagePurpose? purpose, bool isSystem, DateTime nowUtc,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (isSystem)
            return null;
        // Plan 5 Task 7: a dealer-owned channel (the dealer pays its own provider) is never blocked by the allowance; UsageMeter still meters
        // and still alerts at 80% and 100%.
        if (await ProviderConnectionService.IsDealerOwnedAsync(db, tenantId, channel, nowUtc, ct))
            return null;
        // Fix round 1 (M2): unreadable terms (a malformed stored value) do not block: logged by the meter, the send goes ahead.
        var terms = await usage.TryTermsAsync(db, tenantId, rooftopId, channel, nowUtc, ct);
        if (terms is null || terms.Unlimited)
            return null;
        var essential = (purpose ?? MessagePurpose.Automated) is MessagePurpose.Transactional or MessagePurpose.Conversational;
        if (essential && !terms.BlockEssential)
            return null;
        return await usage.UnitsAsync(db, tenantId, rooftopId, channel, nowUtc, ct) >= terms.Units ? ExceededReason : null;
    }
}

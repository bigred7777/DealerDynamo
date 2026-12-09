namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// What <see cref="IMessagingProviderResolver"/> decided for one send (Plan 4 Task 6, spec 7.2/7.7): <see cref="Ready"/> with the provider to
/// call, the connection to call it on and the sender address, or <see cref="Blocked"/> with the first gate check that failed
/// (<see cref="SendGateReasons"/>).
/// </summary>
public abstract record ProviderResolution
{
    private ProviderResolution() { }

    /// <summary>
    /// The send may go ahead: <see cref="Sms"/> (SMS) or <see cref="Email"/> (email) is the provider for <see cref="Connection"/>
    /// (<see cref="ProviderConnectionContext.None"/> for the host's Logging provider), and <see cref="FromAddress"/> is what the rooftop sends
    /// from (its business number or address, not a customer's). <see cref="ToString"/> prints the connection only.
    /// </summary>
    public sealed record Ready(ISmsProvider? Sms, IEmailProvider? Email, ProviderConnectionContext Connection, string FromAddress) : ProviderResolution
    {
        protected override bool PrintMembers(System.Text.StringBuilder builder)
        {
            builder.Append("Connection = ").Append(Connection);
            return true;
        }
    }

    /// <summary>The send may not go ahead: <see cref="Reason"/> is one of <see cref="SendGateReasons"/>.</summary>
    public sealed record Blocked(string Reason) : ProviderResolution;
}

/// <summary>The reasons a send is blocked by the gate (Plan 4 Task 6, Plan 5 Task 3), checked in this order; the first failing one is reported.</summary>
public static class SendGateReasons
{
    /// <summary>
    /// Plan 5 Task 3: the dealer's account is Suspended or Closed (<see cref="Tenancy.TenantAvailability.IsActive"/>: only Trial and Active
    /// send). Checked first, read uncached; not applied to system texts (STOP confirmations, HELP replies).
    /// </summary>
    public const string TenantInactive = "tenant-inactive";

    /// <summary>The contract does not include the channel now (<c>sms.included</c> / <c>email.included</c>).</summary>
    public const string ChannelNotEntitled = "channel-not-entitled";

    /// <summary>The dealer switched the channel off (<c>sms.enabled</c> / <c>email.enabled</c>).</summary>
    public const string ChannelDisabled = "channel-disabled";

    /// <summary>No active provider connection (or no active sender on it) for the rooftop and channel.</summary>
    public const string NoConnection = "no-connection";

    /// <summary>The channel's onboarding tracks are not all Done (<see cref="Onboarding.IChannelLiveStatus"/>).</summary>
    public const string ChannelNotLive = "channel-not-live";

    /// <summary>
    /// Plan 4 Task 13 fix round 1 (M7): email is live for the rooftop but it has no email sender on the connection (a rooftop added after the
    /// <c>subdomain</c> step; re-run <c>subdomain</c>: final fix wave F1b).
    /// </summary>
    public const string EmailSenderNotProvisioned = "email-sender-not-provisioned";

    /// <summary>
    /// Final fix wave (T7): the rooftop's own connection for the channel is AuthFailed (and none of its own is Active). Its sending never falls
    /// back to the dealer group's connection (another brand); fix the rooftop's credentials, or disable its connection to use the group's.
    /// </summary>
    public const string ConnectionAuthFailed = "connection-auth-failed";
}

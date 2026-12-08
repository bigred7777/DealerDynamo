namespace DealerPlatform.Data.Integration;

/// <summary>
/// Which provider a connection talks to (Plan 4, spec 7.2/7.3). <see cref="Logging"/> is the host's configured test provider
/// (<c>ProviderConnectionContext.None</c>); it never has an <see cref="ProviderConnection"/> row. Created in the CRM by Task 2 and moved here
/// in Task 5, so the <see cref="ProviderConnection"/> entity can store it (DealerPlatform.Data cannot reference DealerPlatform.Crm).
/// Stored as its name (nvarchar(32)), so new members may be added at the end.
/// </summary>
public enum ProviderKind { Logging, Twilio, SendGrid }

/// <summary>The channel a connection or sender serves (spec 7.3).</summary>
public enum ProviderChannel { Sms, Email }

/// <summary>Who owns the provider account (spec 7.3): the platform's subaccount / subuser, or the dealer's own (reserved for BYO, unused in v1).</summary>
public enum ConnectionOwnership { Platform, Dealer }

/// <summary>
/// A connection's state (spec 7.3): created <see cref="Draft"/>; <see cref="Active"/> once an operator activates it (needs a secret; at most one
/// active connection per tenant-or-rooftop and channel); <see cref="Disabled"/> by an operator; <see cref="AuthFailed"/> when the provider
/// refused its credentials (set by the senders, later tasks).
/// </summary>
public enum ProviderConnectionStatus { Draft, Active, Disabled, AuthFailed }

/// <summary>A sender address's state (spec 7.3): <see cref="Pending"/> until provisioned or verified, then <see cref="Active"/>, or <see cref="Disabled"/>.</summary>
public enum ProviderSenderStatus { Pending, Active, Disabled }

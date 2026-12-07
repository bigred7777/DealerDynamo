namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>Which provider a connection talks to (Plan 4, spec 7.2). A minimal form for Task 2; Task 6 builds the connections.</summary>
public enum ProviderKind { Logging, Twilio, SendGrid }

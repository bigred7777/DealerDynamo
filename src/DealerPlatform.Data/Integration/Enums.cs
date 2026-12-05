namespace DealerPlatform.Data.Integration;

public enum IntegrationKind { LeadProvider, Oem, CreditBureau, LenderNetwork, Telephony, Sms, Email, VinDecoder, MarketPricing }
public enum ConnectionStatus { Active, Disabled, Error }
public enum RunStatus { Running, Succeeded, PartiallySucceeded, Failed }
public enum LogLevel { Info, Warning, Error }
public enum InboundAddressKind { Email, Sms, Webhook }

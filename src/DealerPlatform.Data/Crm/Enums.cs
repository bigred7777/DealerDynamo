namespace DealerPlatform.Data.Crm;

public enum CustomerType { Individual, Business }
public enum LifecycleStage { Prospect, Customer, Lost }
public enum ContactChannel { Call, Sms, Email }
public enum ConsentStatus { OptIn, OptOut }

/// <summary>
/// How a consent was obtained (ruling R31). Always set server-side by the code path that records it, never accepted from a caller:
/// a web form checkbox is <c>Written</c>, staff recording what a customer said (phone-up lead, consent endpoint) is <c>Verbal</c>,
/// an inbound SMS keyword opt-in is <c>InboundInitiated</c>.
/// </summary>
public enum ConsentBasis { Written, Verbal, InboundInitiated }

/// <summary>
/// Who captured a consent (Plan 4 Task 8, U-P4-7, spec 7.7). Always set server-side by the recording code path, never by a caller:
/// <c>Dealer</c> for the dealer's own capture (staff, its website forms, inbound START and every opt-out), <c>ThirdPartyLead</c> for consent
/// that arrived with a third-party lead (ADF intake). <c>Automated</c> and <c>Marketing</c> SMS need <c>Dealer</c> consent, unless the narrow
/// operator override (<c>sms.allowThirdPartyLeadConsent</c>, spec 7.9) holds in full. Stored as its name.
/// </summary>
public enum ConsentCapturedBy { Dealer, ThirdPartyLead }
public enum LeadSourceCategory { Internet, Phone, WalkIn, Referral, Event, Service, Marketing }
public enum LeadType { Sales, Service, Parts, Finance }
public enum LeadStatus { New, Working, Converted, Duplicate, Bad, Lost }
public enum OpportunityStage { New, Contacted, AppointmentSet, Showed, Demo, WriteUp, Sold, Lost }
public enum UpType { Fresh, BeBack, Appointment }
public enum AppointmentType { Sales, Service, Delivery }
public enum AppointmentStatus { Scheduled, Confirmed, Showed, NoShow, Cancelled }
public enum ActivityKind { Call, Email, Sms, Note, Visit, TaskCompleted }
public enum Direction { Inbound, Outbound }
public enum TaskStatus { Open, Completed, Cancelled }

// Not named by the brief; added where the spec lists a fixed value set.
public enum ContactLabel { Home, Work, Mobile, Other }
public enum VehicleRelationship { Owner, Driver, Previous }
public enum UpQueueStatus { Available, WithCustomer, Away }
public enum TaskType { Call, Email, Sms, Visit, Other }
public enum TaskPriority { Low, Normal, High }
public enum EnrollmentStatus { Active, Paused, Stopped, Completed }
/// <summary>
/// <see cref="Sending"/> (Plan 4 Task 1): an outbound message claimed for one provider call (committed before the call, so a crash or a
/// failed commit afterwards never resends it); the outcome then moves it to Sent, Failed or back to Queued. Stored as a string (no CHECK).
/// </summary>
public enum DeliveryStatus { Queued, Sent, Delivered, Failed, Received, Sending }

/// <summary>
/// Why an outbound message is sent (Plan 3 Task 11, ruling R32); decides the consent and quiet-hours rules (<c>ConsentPolicy</c>).
/// <c>Transactional</c> and <c>Conversational</c> accept any SMS opt-in; <c>Automated</c> (cadence auto-steps, Task 13) and
/// <c>Marketing</c> need a written SMS opt-in with evidence, and quiet hours apply to their email too.
/// </summary>
public enum MessagePurpose { Transactional, Conversational, Automated, Marketing }
public enum CampaignType { EquityMining, LeaseEnd, ServiceToSales, Birthday, Other }
public enum CampaignStatus { Draft, Scheduled, Sending, Sent, Cancelled }

/// <summary>A campaign recipient's outcome (Task 16): queued for sending, skipped (no contact point, no consent; reason recorded) or failed.</summary>
public enum CampaignSendStatus { Sent, Skipped, Failed }
public enum SurveyKind { PostSale, PostService }

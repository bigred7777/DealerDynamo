namespace DealerPlatform.Data.Service;

public enum RoStatus { Open, WorkInProgress, WaitingParts, Ready, Closed, Void }
public enum TransportType { Waiter, DropOff, Loaner, Shuttle }
public enum InspectionRating { Green, Yellow, Red }
public enum PayPlan { FlatRate, Hourly }
public enum PayTypeCategory { Customer, Warranty, Internal, ServiceContract }

// Not named by the brief; added where the spec lists a status without values.
public enum AppointmentStatus { Scheduled, Confirmed, CheckedIn, Completed, NoShow, Cancelled }
public enum ROLineStatus { Open, InProgress, Completed, Cancelled }
public enum ClaimStatus { Draft, Submitted, Approved, Denied, Paid }
public enum LoanerStatus { Available, OnLoan, OutOfService }
public enum ReminderStatus { Pending, Sent, Completed, Dismissed }
public enum VehicleRecallStatus { Open, Remedied }

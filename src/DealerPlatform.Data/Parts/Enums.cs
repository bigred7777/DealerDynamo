namespace DealerPlatform.Data.Parts;

public enum PartTransactionKind { Receive, Sale, RoIssue, Return, Adjustment, TransferIn, TransferOut }

// Not named by the brief; added where the spec lists a status or kind without values.
public enum StockingStatus { Stocked, NonStocked, SpecialOrderOnly, Obsolete }
public enum PartsTicketKind { Counter, Wholesale }
public enum PartsTicketStatus { Open, Invoiced, Voided }
public enum PurchaseOrderKind { Stock, Special }
public enum PurchaseOrderStatus { Draft, Ordered, PartiallyReceived, Received, Cancelled }
public enum ReceivingStatus { Open, Posted }
public enum SpecialOrderStatus { Requested, Ordered, Received, Notified, Delivered, Cancelled }
public enum PhysicalInventoryKind { Cycle, Annual }
public enum PhysicalInventoryStatus { Open, Counting, Closed }

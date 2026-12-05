namespace DealerPlatform.Data.Conversion;

public enum ImportBatchKind { GlOpeningBalances, OpenReceivables, OpenPayables, Inventory, PartsOnHand, Customers, Vehicles, ServiceHistory }
public enum ImportBatchStatus { Uploaded, Validated, Failed, Applied }

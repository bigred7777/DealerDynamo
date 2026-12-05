namespace DealerPlatform.Data.Sales;

public enum DealType { Retail, Lease, Cash, Wholesale, Fleet }

/// <summary>Funded and delivered are milestone dates on the deal, not statuses (spot delivery precedes funding).</summary>
public enum DealStatus { Quote, Pending, Contracted, Booked, Unwound }

public enum BuyerRole { Buyer, CoBuyer, Guarantor }

// Not named by the brief; added where the spec lists a fixed value set.
public enum CommissionRole { Salesperson, SalesManager, FiManager }
public enum DocumentSignStatus { NotSent, Sent, Signed, Declined, Voided }
public enum TaxJurisdictionLevel { State, County, City, District }

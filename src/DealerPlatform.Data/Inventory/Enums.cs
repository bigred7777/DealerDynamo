namespace DealerPlatform.Data.Inventory;

public enum VehicleCondition { New, Used, Cpo, Demo, Loaner }

/// <summary>Transferred closes the unit at the sending rooftop; Voided closes a unit created in error or by an unwound trade.</summary>
public enum StockStatus { InTransit, InStock, Recon, Available, OnHold, Sold, Delivered, Wholesaled, Transferred, Voided }

public enum AcquisitionType { Factory, Trade, Auction, Purchase, LeaseReturn }
public enum CostType { Invoice, Holdback, Freight, Recon, Pack, Advertising, Other }
public enum PriceType { Internet, Retail, Wholesale, Msrp, Floor }

// Not named by the brief; added where the spec lists a fixed value set.
public enum ReconStatus { Pending, InProgress, Completed, Cancelled }
public enum MediaKind { Photo, Video, Spin360 }
public enum FeedDestination { CarsCom, AutoTrader, CarGurus, Facebook, Oem, Other }
public enum FeedRunStatus { Running, Succeeded, PartiallySucceeded, Failed }

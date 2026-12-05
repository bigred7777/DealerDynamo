namespace DealerPlatform.Data.Platform;

public enum TenantStatus { Trial, Active, Suspended, Closed }
public enum DepartmentType { NewSales, UsedSales, FinanceInsurance, Service, Parts, BodyShop, Office }
public enum UserStatus { Invited, Active, Disabled }
public enum ModuleKey { Crm, Websites, Dms }
public enum SequenceKind { Stock, Deal, RepairOrder, PartsInvoice, Check, JournalEntry }
public enum SequenceScope { Rooftop, AccountingCompany }

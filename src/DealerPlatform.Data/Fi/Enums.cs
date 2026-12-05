namespace DealerPlatform.Data.Fi;

public enum LenderType { Bank, Captive, CreditUnion, Bhph }
public enum ComplianceCheckType { Ofac, RedFlags, IdentityVerification, AdverseAction }
public enum ComplianceResult { Pass, Review, Fail }
public enum SubmissionStatus { Submitted, Approved, Countered, Declined, ContractInTransit, Funded }

// Not named by the brief; added where the spec lists a fixed value set.
public enum ProductType { ServiceContract, Gap, Maintenance, TireAndWheel, Other }

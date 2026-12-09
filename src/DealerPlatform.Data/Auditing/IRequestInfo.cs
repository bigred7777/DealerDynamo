namespace DealerPlatform.Data.Auditing;

/// <summary>Facts about the current request that the audit trail records. Null outside HTTP.</summary>
public interface IRequestInfo
{
    string? IpAddress { get; }

    /// <summary>The impersonating operator's account id, while an operator impersonates a tenant (Plan 5 Task 6); otherwise null.</summary>
    string? OperatorSubject => null;

    /// <summary>
    /// The impersonation session the request runs under (Plan 5 Task 6: a scoped write), or null. While set, every audit row the request
    /// writes is attributed to the operator: <see cref="AuditSettings.ImpersonationTier"/>, <see cref="ImpersonationReason"/>,
    /// <see cref="OperatorSubject"/> and this id, whatever <c>AuditActor</c> the writer set.
    /// </summary>
    Guid? ImpersonationSessionId => null;

    /// <summary>The session's reason (free text staff typed: audited, never logged), set with <see cref="ImpersonationSessionId"/>.</summary>
    string? ImpersonationReason => null;
}
